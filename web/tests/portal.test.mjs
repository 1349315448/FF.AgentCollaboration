import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { createContext, runInContext } from "node:vm";
import ts from "typescript";

const assets = new URL("../../src/FF.AgentCollaboration.Signaling/PortalAssets/", import.meta.url);
const workerSource = readFileSync(new URL("worker.js", assets), "utf8");
const clientSource = readFileSync(new URL("client.js", assets), "utf8");
const channel={};
const channelSource=readFileSync(new URL("../src/store/channel.ts", import.meta.url),"utf8");
runInContext(ts.transpileModule(channelSource,{compilerOptions:{module:ts.ModuleKind.CommonJS,target:ts.ScriptTarget.ES2022}}).outputText,
  createContext({exports:channel,reportError:error=>{throw error;}}));
const pageSource = readFileSync(new URL("../src/services/workbenchPage.ts", import.meta.url), "utf8");
const pageModule = ts.transpileModule(pageSource, { compilerOptions: { module: ts.ModuleKind.CommonJS } }).outputText;
const apiSource = readFileSync(new URL("../src/services/api.ts", import.meta.url), "utf8");
const apiModule = ts.transpileModule(apiSource, { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 } }).outputText;
const uploadModule = ts.transpileModule(readFileSync(new URL("../src/services/portalUpload.ts", import.meta.url),"utf8"),
  { compilerOptions:{module:ts.ModuleKind.CommonJS,target:ts.ScriptTarget.ES2022} }).outputText;
const origin = "https://signal.example.test";

function loadGate(id, onRequest, saved = null) {
  const listeners = new Map();
  const window = new EventTarget();
  const button = {};
  const nodes = new Map();
  const node = { addEventListener() {}, querySelector: () => button, value: "" };
  const location = { hash: "", pathname: "/portal", search: "?source=qr", origin };
  const child={};
  const replaced = [];
  const context = createContext({
    document: { getElementById(id) {
      if (!nodes.has(id)) {
        const children=new Map();
        nodes.set(id, ["transfer","loading"].includes(id)?{...node,querySelector(key){
          if(!children.has(key)) children.set(key,{removeAttribute(name){delete this[name];}});
          return children.get(key);
        }}:{...node});
      }
      return nodes.get(id);
    } },
    window,
    navigator: { serviceWorker: { addEventListener: (type, receive) => listeners.set(type, receive) } },
    crypto, URLSearchParams, TextEncoder, TextDecoder, btoa, atob,
    location, history: { replaceState: (_, __, url) => { location.hash = ""; replaced.push(url); } },
    localStorage: { getItem: () => saved },
    matchMedia: () => ({ matches: false }), fixtureRoute: onRequest, child
  });
  runInContext(clientSource, context);
  runInContext("tab = newTab()", context);
  if (onRequest) runInContext("active = { route: fixtureRoute }", context);
  runInContext("iframe = { contentWindow:child }",context);
  return {
    id, url: origin + "/portal", context, tab: runInContext("tab", context), replaced, nodes,
    fromChild(data,ports,source=child,sourceOrigin=origin) {
      window.dispatchEvent(Object.assign(new Event("message"),{data,ports,source,origin:sourceOrigin}));
    },
    setHash(hash) { location.hash = hash; window.dispatchEvent(new Event("hashchange")); },
    postMessage(data, ports) { listeners.get("message")({ data, ports }); }
  };
}

function loadPageEvents(local=false) {
  const window = Object.assign(new EventTarget(), {
    location: { pathname: "/portal/app", hostname: "signal.example.test" }, parent: {},
    close() { this.closed = true; },
    setTimeout(callback, delay) { timers.set(++timerId, { callback, delay }); return timerId; },
    clearTimeout(id) { timers.delete(id); }
  });
  if(local)window.location.pathname="/";
  const requests = [], sources = [], timers = new Map();
  const connection = { dataset: {}, setAttribute() {} };
  let timerId = 0;
  class Source {
    static CLOSED = 2;
    constructor(url) { this.url = url; sources.push(this); }
    close() { this.readyState = Source.CLOSED; }
    error(state) { this.readyState = state; this.onerror(); }
    message(data) { this.onmessage({ data }); }
  }
  const exports = {};
  runInContext(pageModule, createContext({ require:()=>channel, exports, window, EventTarget, Event, CustomEvent, EventSource: Source,
    fetch: async path => { requests.push(path); return { ok: true, json: async () => "original-view" }; },
    document: { addEventListener() {}, getElementById: () => connection, documentElement: {},
      implementation: { createHTMLDocument: () => ({ body: { childElementCount: 0 } }) } }
  }));
  return { exports, window, requests, sources, timers, connection,
    reconnect() {
      assert.equal(timers.size, 1);
      const [id, task] = timers.entries().next().value;
      assert.equal(task.delay, 1000);
      timers.delete(id);
      task.callback();
    }
  };
}

test("portal waits for mounted workbench content before leaving the loading screen", async () => {
  const gate=loadGate("parent");
  let starting=true, child=null, observer;
  const root={get firstElementChild(){return child;}};
  const frame=Object.assign(new EventTarget(),{contentDocument:{
    body:{hasAttribute:()=>starting},getElementById:()=>root,
  }});
  const controller=new AbortController();
  Object.assign(gate.context,{frame,signal:controller.signal,setTimeout,clearTimeout,
    MutationObserver:class {
      constructor(callback){observer=callback;}
      observe(){}
      disconnect(){}
    },
  });
  let ready=false;
  const completion=runInContext("waitForWorkbench(frame,{closed:{signal}},false)",gate.context).then(()=>{ready=true;});
  try {
    frame.dispatchEvent(new Event("load"));
    child={};
    observer();
    await Promise.resolve();
    assert.equal(ready,false);
    starting=false;
    observer();
    await completion;
    assert.equal(ready,true);
  } finally {controller.abort();}
});

test("portal can reconnect while a cancelled connection is still registering its worker", async () => {
  const gate=loadGate("parent");
  const first=new AbortController();
  const next=new AbortController();
  let registrations=0, finishRegistration, startRegistration, lateBindings=0;
  const oldRegistration=new Promise(resolve=>{finishRegistration=resolve;});
  const registering=new Promise(resolve=>{startRegistration=resolve;});
  const serviceWorker=gate.context.navigator.serviceWorker;
  serviceWorker.register=()=>{
    if (++registrations===1) {startRegistration();return oldRegistration;}
    return Promise.resolve({active:{postMessage(_message,[port]) {port.postMessage(true);port.close();}}});
  };
  let attempts=0;
  Object.assign(gate.context,{setTimeout,clearTimeout,MessageChannel,
    fixtureConnect:async()=>({
      credential:"saved",
      tunnel:{closed:++attempts===1 ? first : next,socket:{close(){}}},
    }),
  });
  gate.context.localStorage.setItem=()=>{};
  runInContext("connect = fixtureConnect; iframe = undefined; showWorkbench = () => { gate.hidden=true; }; waitForWorkbench = async () => {};",gate.context);
  const opening=runInContext('open("saved")',gate.context);
  await registering;
  assert.equal(registrations,1);
  first.abort();
  await opening;
  assert.equal(gate.nodes.get("loading").hidden,true);
  assert.equal(gate.nodes.get("gate").hidden,false);
  assert.match(gate.nodes.get("result").textContent,/已断开/);

  await runInContext('open("saved")',gate.context);
  finishRegistration({active:{postMessage() {lateBindings++;}}});
  await Promise.resolve();
  assert.equal(attempts,2);
  assert.equal(lateBindings,0);
  assert.equal(gate.nodes.get("gate").hidden,true);
  assert.equal(gate.nodes.get("loading").hidden,true);
});

test("portal keeps one connection in the same browser and releases the lock on disconnect", async () => {
  const first=loadGate("first"), second=loadGate("second");
  let held=false;
  const locks={async request(name,options,callback) {
    assert.equal(name,"ff-workbench-portal");
    assert.equal(options.ifAvailable,true);
    if (held) return callback(null);
    held=true;
    try { await callback({}); }
    finally { held=false; }
  }};
  first.context.navigator.locks=locks;
  second.context.navigator.locks=locks;
  const release=await runInContext("reserveBrowserConnection()",first.context);
  await assert.rejects(runInContext("reserveBrowserConnection()",second.context),/已有工作台连接/);
  release();
  await new Promise(resolve=>setImmediate(resolve));
  const secondRelease=await runInContext("reserveBrowserConnection()",second.context);
  secondRelease();
});

test("portal resumes a dropped RTC connection through a fresh relay handshake", async () => {
  const gate=loadGate("rtc");
  const attempts=[], sent=[];
  const socket={};
  Object.assign(gate.context,{socket,WebSocket:{OPEN:1},AbortController,
    resume:(...args)=>attempts.push(args),
    relay:{waitFor:async type=>{assert.equal(type,"transport-ready");return {rtc:false};},
      send:async control=>sent.push(control)},
  });
  runInContext(`
    open = resume;
    active = new Tunnel(socket,null,"fixture");
    active.rtcLost = true;
    active.ready = true;
    frameCredential = "bound-fixture";
  `,gate.context);
  socket.onclose();
  assert.deepEqual(attempts,[["bound-fixture",true,undefined,undefined]]);
  await runInContext("Tunnel.prototype.negotiate.call(relay,[],true)",gate.context);
  assert.equal(sent[0].type,"transport");
  assert.equal(sent[0].switch,false);
});

function loadWorker(clients) {
  const handlers = new Map();
  const upstream = [];
  // Real MessagePorts with an independent JS realm for each worker start.
  const scope=createContext({
    self: {
      location: { origin },
      clients: { get: async id => clients.find(client => client.id === id), matchAll: async () => clients },
      addEventListener: (type, handle) => handlers.set(type, handle)
    },
    fetch: async request => { upstream.push(request.url); return new Response(null, { status: 404 }); },
    URL, Blob, Response, Headers, MessageChannel, ReadableStream, TextDecoder, clearTimeout, setTimeout,
    importScripts(path) {
      assert.equal(path,"/portal/proxy.js");
      runInContext(readFileSync(new URL("proxy.js",assets),"utf8"),scope);
    }
  });
  runInContext(workerSource,scope);
  return {
    upstream,
    register(parent) { handlers.get("message")({ data: { type: "portal-tab", tab: parent.tab }, source: parent, ports: [] }); },
    request(path, { clientId = "", resultingClientId = "", navigate = false, hideBodyStream = false, ...init } = {}) {
      const request = new Request(origin + path, init);
      if (navigate) Object.defineProperty(request, "mode", { value: "navigate" });
      if (hideBodyStream) Object.defineProperty(request, "body", { value: null });
      let response;
      handlers.get("fetch")({ request, clientId, resultingClientId, respondWith: value => { response = value; } });
      return response;
    }
  };
}

test("portal forwards multipart bytes when WebKit does not expose the body stream or boundary", async () => {
  const uploads=[];
  const parent=loadGate("parent",(request,port)=>{
    assert.equal(request.body,true);
    const chunks=[];
    port.onmessage=({data})=>{
      if (data.type==="upload") {
        assert.ok(data.data.byteLength<=32768);
        chunks.push(Buffer.from(data.data));
        port.postMessage({type:"upload-ack"});
      } else if (data.type==="upload-end") {
        uploads.push({headers:request.headers,body:Buffer.concat(chunks)});
        port.postMessage({type:"response",status:204});
        port.postMessage({type:"end"});
        port.close();
      }
    };
  });
  const child={id:"child",url:`${origin}/portal/app?tab=${parent.tab}`};
  const worker=loadWorker([parent,child]);
  const boundary="----fixture-body";
  const prefix=Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="files"; filename="a.png"\r\nContent-Type: image/png\r\n\r\n`);
  const encoded=Buffer.concat([prefix,Buffer.alloc(75000,137),Buffer.from(`\r\n--${boundary}--\r\n`)]);
  for (const options of [
    {hideBodyStream:true,body:encoded},
    {body:new ReadableStream({start(stream){
      stream.enqueue(encoded.subarray(0,1));
      stream.enqueue(encoded.subarray(1,35));
      stream.enqueue(encoded.subarray(35));
      stream.close();
    }}),duplex:"half",headers:{"Content-Type":"multipart/form-data"}},
    {body:encoded,headers:{"Content-Type":`multipart/form-data; boundary=${boundary}`}}
  ]) {
    const result=await worker.request("/api/windows/test/messages",{clientId:child.id,method:"POST",...options});
    assert.equal(result.status,204);
  }
  for (const {headers,body} of uploads) {
    assert.equal(headers["content-type"],`multipart/form-data; boundary=${boundary}`);
    assert.deepEqual(body,encoded);
  }
});

test("only transient Portal state and chat reads get a grace period",async()=>{
  function api(remoteWorkbench,reply) {
    const exports={};
    runInContext(apiModule,createContext({exports,FormData,Headers,Response,Blob,
      require:()=>({pageId:"view",remoteWorkbench}),fetch:reply}));
    return exports.request;
  }
  const offline=()=>new Response("<html>offline</html>",{status:503});
  const read=api(true,offline);
  for (const path of ["/state?topic=abc","/topics/abc/chat?refresh=id"])
    await assert.rejects(read(path),{transientRead:true,status:503});
  await assert.rejects(api(true,async()=>{throw new TypeError("network");})("/state"),{transientRead:true});
  await assert.rejects(api(true,()=>new Response("bad json"))("/state"),{transientRead:true});
  for(const method of ["POST","PUT","DELETE"])
    await assert.rejects(read("/topics/abc/chat",{method}),{transientRead:false,message:"操作失败，请检查工作台连接"});
  await assert.rejects(api(false,offline)("/state"),{transientRead:false});
  await assert.rejects(read("/topics/abc/chat/item"),{transientRead:false});
  await assert.rejects(api(true,()=>Response.json({error:"真实错误"},{status:503}))("/state"),
    {transientRead:false,message:"真实错误"});
});

test("legacy remote and PWA small forms buffer before fetch, other local and large forms stay streamed", async () => {
  function basedOn(remoteWorkbench,controller) {
    const options=[];
    const exports={};
    runInContext(apiModule,createContext({exports,FormData,Headers,Response,Blob,navigator:{serviceWorker:{controller}},
      require:()=>({pageId:"view",remoteWorkbench,portalAttachmentRoute:()=>false}),
      fetch:async (_url,init)=>{options.push(init);return new Response(null,{status:204});}
    }));
    return {request:exports.request,options};
  }
  const form=new FormData();
  form.append("text","中文");
  form.append("files",new Blob([new Uint8Array([1,2,3])],{type:"image/png"}),"测试.png");
  const remote=basedOn(true);
  await remote.request("/windows/test/messages",{method:"POST",body:form});
  const sent=remote.options[0];
  assert.equal(sent.headers.get("X-FF-View"),"view");
  assert.match(sent.headers.get("Content-Type"),/^multipart\/form-data; boundary=/);
  assert.ok(sent.body instanceof ArrayBuffer);
  const decoded=await new Response(sent.body,{headers:sent.headers}).formData();
  assert.equal(decoded.get("text"),"中文");
  assert.equal(decoded.get("files").name,"测试.png");
  assert.deepEqual(new Uint8Array(await decoded.get("files").arrayBuffer()),Uint8Array.of(1,2,3));
  const local=basedOn(false);
  await local.request("/windows/test/messages",{method:"POST",body:form});
  assert.equal(local.options[0].body,form);
  const pwa=basedOn(false,{});
  await pwa.request("/windows/test/messages",{method:"POST",body:form});
  const buffered=pwa.options[0];
  assert.deepEqual(new Uint8Array(await (await new Response(buffered.body,{headers:buffered.headers})
    .formData()).get("files").arrayBuffer()),Uint8Array.of(1,2,3));
  class LargeForm extends FormData {
    *[Symbol.iterator]() { yield ["files",{name:"large.bin",size:51*1024*1024}]; }
  }
  const large=new LargeForm();
  await remote.request("/windows/test/messages",{method:"POST",body:large});
  assert.equal(remote.options[1].body,large);
});

test("remote chat and pane attachments use page-read chunks, independent of fetch and the Worker",async()=>{
  const forwarded=[];
  const gate=loadGate("gate",(request,port,socket)=>{
    assert.equal(socket,false);
    const buffers=[];
    port.onmessage=({data})=>{
      if (data.type==="upload") {
        assert.ok(data.data.length<=32768);
        buffers.push(Buffer.from(data.data));
        port.postMessage({type:"upload-ack"});
      } else if (data.type==="upload-end") {
        forwarded.push({request,bytes:Buffer.concat(buffers)});
        port.postMessage({type:"response",status:200});
        port.postMessage({type:"data",data:new TextEncoder().encode('{"id":"submitted"}')});
        port.postMessage({type:"end"});
        port.close();
      }
    };
  });
  const window={location:{origin,search:"?tab=bound&upload=1"},addEventListener(){},removeEventListener(){},parent:{
    postMessage:(data,target,ports)=>gate.fromChild(data,ports,undefined,target),
  }};
  const upload={};
  runInContext(uploadModule,createContext({exports:upload,window,crypto,TextEncoder,MessageChannel,Blob,Response,
    setTimeout,clearTimeout}));
  const api={};
  runInContext(apiModule,createContext({exports:api,window,FormData,Headers,URLSearchParams,
    require:key=>key==="./portalUpload"?upload:{pageId:"current-view",remoteWorkbench:true,beforePrivacyLock(){},onPageRetired(){}},
    fetch:()=>assert.fail("an attachment entered fetch"),
  }));
  const id="abcd".repeat(8);
  const content=Buffer.alloc(75_000,157);
  for (const [path,field,text] of [
    ["/topics/"+id+"/chat","message",'{"text":"群聊附件"}'],
    ["/windows/"+id+"/messages","text","终端图片"],
  ]) {
    const form=new FormData();
    form.append(field,text);
    form.append("files",new Blob([content],{type:"image/png"}),"手机附件.png");
    assert.equal((await api.request(path,{method:"POST",body:form})).id,"submitted");
    const {request,bytes}=forwarded.at(-1);
    assert.equal(request.path,"/api"+path);
    assert.equal(request.headers["x-ff-view"],"current-view");
    assert.equal(request.method,"POST");
    assert.equal(request.body,true);
    const decoded=await new Response(bytes,{headers:request.headers}).formData();
    assert.equal(decoded.get(field),text);
    assert.equal(decoded.get("files").name,"手机附件.png");
    assert.deepEqual(Buffer.from(await decoded.get("files").arrayBuffer()),content);
  }
  assert.equal(forwarded.length,2);
  const {port1,port2}=new MessageChannel();
  const rejected=new Promise(resolve=>{port1.onmessage=event=>{port1.close();resolve(event.data.type);};});
  gate.fromChild({type:"portal-attachment",path:"/api/access/privacy"},[port2]);
  assert.equal(await rejected,"error");
  port2.close();
});

test("the portal finds the original gate after a worker restart, even with another gate open", async () => {
  const forwarded = [];
  const parent = loadGate("parent", (request, port) => {
    forwarded.push(request.path);
    port.postMessage({ type: "response", status: 200 });
    port.postMessage({ type: "data", data: new TextEncoder().encode(request.path) });
    port.postMessage({ type: "end" });
    port.close();
  });
  const other = loadGate("other", () => assert.fail("forwarded to another open gate"));
  const path = `/portal/app?tab=${parent.tab}`;
  const child = { id: "child", url: origin + path };
  const clients = [other, parent, child];
  const worker = loadWorker(clients);
  worker.register(parent);
  assert.equal(await (await worker.request(path, { navigate: true, resultingClientId: child.id })).text(), "/");
  const restarted = loadWorker(clients);
  const [state, asset] = await Promise.all([
    restarted.request("/api/state", { clientId: child.id }),
    restarted.request("/assets/workbench.js", { clientId: child.id })
  ]);
  assert.equal(state.headers.get("cache-control"),"no-store");
  assert.equal(asset.headers.get("cache-control"),"no-store");
  assert.equal(await state.text(), "/api/state");
  assert.equal(await asset.text(), "/assets/workbench.js");
  assert.equal(forwarded[0], "/");
  assert.deepEqual(forwarded.slice(1).sort(), ["/api/state", "/assets/workbench.js"]);
  assert.deepEqual(restarted.upstream, []);
  const orphaned = loadWorker([child]);
  assert.equal((await orphaned.request("/api/state", { clientId: child.id })).status, 401);
  assert.deepEqual(orphaned.upstream, []);
});

test("a restarted portal worker leaves the gate and its public assets to the browser", () => {
  const worker = loadWorker([]);
  assert.equal(worker.request("/portal?source=app", { navigate: true }), undefined);
  for (const asset of ["client.js", "worker.js", "portal.css", "manifest.webmanifest", "platform-mark.svg"]) {
    assert.equal(worker.request("/portal/" + asset, { clientId: "gate" }), undefined, asset);
  }
  assert.deepEqual(worker.upstream, []);
});

test("a saved credential shows the reconnect hint before the tunnel opens", () => {
  const gate = loadGate("saved-gate", undefined, "saved-credential");
  const code = gate.nodes.get("code");
  assert.equal(code.placeholder, "已绑定，可直接重连");
  assert.equal(code.value, "");
  assert.equal(code.required, false);
  assert.equal(gate.nodes.get("forget").hidden, false);
  assert.equal(gate.nodes.get("gate").hidden,true);
  assert.equal(gate.nodes.get("loading").hidden,false);
});

test("empty HTTP responses ignore terminal frames and canceling a stream propagates once", async () => {
  let resolveCancel;
  const canceled = new Promise(resolve => { resolveCancel = resolve; });
  const parent = loadGate("parent", ({ path }, port) => {
    if (path === "/api/empty") {
      port.postMessage({ type: "response", status: 204 });
      port.postMessage({ type: "data", data: new Uint8Array([1]) });
      port.postMessage({ type: "end" });
      port.close();
      return;
    }
    port.onmessage = ({ data }) => {
      assert.equal(data.type, "cancel");
      port.postMessage({ type: "error" });
      port.close();
      resolveCancel();
    };
    port.postMessage({ type: "response", status: 200 });
  });
  const child = { id: "child", url: `${origin}/portal/app?tab=${parent.tab}` };
  const worker = loadWorker([parent, child]);
  const empty = await worker.request("/api/empty", { clientId: child.id });
  assert.equal(empty.status, 204);
  assert.equal(empty.body, null);
  const stream = await worker.request("/api/events", { clientId: child.id });
  await stream.body.cancel();
  await canceled;
});

test("the 32 KiB upload encoder preserves every byte with an 8 KiB argument limit", () => {
  const { context } = loadGate("parent");
  context.bytes = Uint8Array.from({ length: 32 * 1024 }, (_, index) => index % 256);
  const actual = runInContext(`
    const fromCharCode = String.fromCharCode;
    String.fromCharCode = (...values) => {
      if (values.length > 8192) throw new RangeError("argument limit");
      return fromCharCode(...values);
    };
    base64(bytes);
  `, context);
  assert.equal(actual, Buffer.from(context.bytes).toString("base64"));
});

test("full-control UI recognizes loopback and the remote iframe", () => {
  function capabilities(hostname, pathname, iframe = false) {
    const window = { location: { hostname, pathname } };
    window.parent = iframe ? {} : window;
    const exports = {};
    runInContext(pageModule, createContext({ require:()=>channel, window, exports, EventTarget }));
    return [exports.fullControlWorkbench, exports.remoteWorkbench];
  }
  assert.deepEqual(capabilities("127.0.0.1", "/"), [true, false]);
  assert.deepEqual(capabilities("signal.example.test", "/portal/app", true), [true, true]);
  assert.deepEqual(capabilities("signal.example.test", "/portal/app"), [false, false]);
  assert.deepEqual(capabilities("192.168.1.3", "/"), [false, false]);
});

test("local initial lock stays gated; late remote lock or replacement clears cached reads",async()=>{
  const local=loadPageEvents(true);
  let starts=0;
  await local.exports.openWorkbenchPage(()=>starts++);
  local.sources[0].message("locked");
  assert.equal(starts,0);
  local.sources[0].message("state");
  assert.equal(starts,1);
  for(const signal of ["locked","replaced","423"]){
    const page=loadPageEvents();
    const api={},calls=[];
    const window=page.window;
    runInContext(apiModule,createContext({exports:api,window,Headers,FormData,Blob,DOMException,
      require:()=>page.exports,fetch:async(path,options)=>{
        calls.push(options.headers.has("If-None-Match"));
        return calls.length===2 && signal==="423"?new Response(null,{status:423}):
          Response.json({ok:true},{headers:{ETag:'"one"'}});
      }, Response}));
    let locks=0;
    page.exports.onPrivacyLocked(()=>locks++);
    await page.exports.openWorkbenchPage(()=>{});
    await api.request("/state");
    if(signal==="423")await assert.rejects(api.request("/state"),{status:423});
    else page.sources[0].message(signal);
    assert.equal(locks,signal==="replaced"?0:1);
    assert.equal(page.exports.pageRetired,signal==="replaced");
    await api.request("/state");
    assert.equal(calls.at(-1),false,"ETag cleared "+signal);
  }
});

test("a closed EventSource reconnects once with the original view after its worker stops", async () => {
  const page = loadPageEvents();
  let starts = 0, refreshes = 0;
  page.exports.onStateChange(() => refreshes++);
  await page.exports.openWorkbenchPage(() => starts++);
  const original = page.sources[0];
  assert.equal(starts,1,"remote shell starts before the first event");
  original.message("state");
  original.error(0);
  assert.equal(page.timers.size, 0, "a CONNECTING stream retries natively");
  original.error(2);
  original.error(2);
  assert.equal(page.connection.dataset.state, "connecting");
  page.reconnect();
  assert.deepEqual(page.requests, ["/api/page"]);
  assert.deepEqual(page.sources.map(source => source.url), [original.url, original.url]);
  assert.equal(original.url, "/api/events?page=original-view&scoped=1");
  original.message("replaced");
  page.sources[1].message("state");
  assert.equal(page.exports.pageRetired, false);
  assert.equal(starts, 1);
  assert.equal(refreshes, 2, "first frame and reconnect both revalidate");
});

test("hiding or retiring a page stops its EventSource retry", async () => {
  const page = loadPageEvents();
  await page.exports.openWorkbenchPage(() => {});
  page.sources[0].error(2);
  page.window.dispatchEvent(new Event("pagehide"));
  assert.equal(page.timers.size, 0);
  const restored = Object.assign(new Event("pageshow"), { persisted: true });
  page.window.dispatchEvent(restored);
  assert.equal(page.sources.length, 2);
  page.sources[1].message("replaced");
  page.sources[1].error(2);
  page.window.dispatchEvent(restored);
  assert.equal(page.sources.length, 2);
  assert.equal(page.timers.size, 0);
  assert.equal(page.exports.pageRetired, true);
});

test("a pairing hash added on the open portal starts one connection and clears the address", async () => {
  const gate = loadGate("parent");
  const attempted = [];
  let fail;
  gate.context.fixtureConnect = ticket => {
    attempted.push(ticket);
    return new Promise((_, reject) => { fail = reject; });
  };
  runInContext("connect = fixtureConnect", gate.context);
  gate.setHash("#first-pairing-code");
  assert.equal(gate.context.location.hash, "");
  assert.deepEqual(gate.replaced, ["/portal?source=qr"]);
  gate.setHash("#replacement-pairing-code");
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual(attempted, ["first-pairing-code"]);
  fail(new Error("fixture connection failed"));
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual(attempted, ["first-pairing-code", "replacement-pairing-code"]);
  assert.equal(gate.context.location.hash, "");
  fail(new Error("fixture connection failed"));
  await new Promise(resolve => setImmediate(resolve));
  runInContext("active = {}", gate.context);
  gate.setHash("#inactive-tab-only");
  assert.equal(attempted.length, 2);
});

test("portal caches only complete hashed GET assets within the same gate and tab",async()=>{
  const requests=[];
  function gate(id){
    return loadGate(id,(req,port)=>{
      requests.push(req.path);
      port.postMessage({type:"response",status:req.path.includes("bad")?404:200});
      port.postMessage({type:"data",data:new TextEncoder().encode(id)});
      port.postMessage({type:"end"});port.close();
    });
  }
  const a=gate("a"),b=gate("b"),worker=loadWorker([a,b]);
  const asset="/assets/start-8sNkvD5g.js";
  for(const parent of [a,b]){
    worker.register(parent);
    const clientId=parent.id+"-app";
    const root=await worker.request("/portal/app?tab="+parent.tab,{navigate:true,resultingClientId:clientId});
    assert.equal(root.headers.get("cache-control"),"no-store");await root.text();
    for(const path of ["/api/state","/api/start-8sNkvD5g.js","/assets/bad-12345678.js",asset+"?q=1"]){
      const response=await worker.request(path,{clientId});
      assert.equal(response.headers.get("cache-control"),"no-store");await response.text();
    }
    for(let i=0;i<2;i++){
      const response=await worker.request(asset,{clientId});
      assert.match(response.headers.get("cache-control"),/private.*immutable/);
      assert.equal(await response.text(),parent.id);
    }
  }
  assert.equal(requests.filter(x=>x===asset).length,2);
});

test("boot milestones cover cached startup, slow page, SSE, 304 and a redacted 502 timeout",async()=>{
  const {context}=loadGate("boot");
  const timers=new Map(),tunnel={closed:new AbortController()};
  let inspect;
  const body={dataset:{},hasAttribute:()=>true};
  const frame=Object.assign(new EventTarget(),{contentDocument:{body,getElementById:()=>null}});
  Object.assign(context,{frame,tunnel,MutationObserver:class{
    constructor(cb){inspect=cb;} observe(){} disconnect(){}
  },setTimeout(fn,ms){const handle=()=>fn();timers.set(handle,ms);return handle;},clearTimeout(fn){timers.delete(fn);}});
  const result=runInContext("waitForWorkbench(frame,tunnel,false)",context);
  const find=ms=>Array.from(timers).find(([,time])=>time===ms)?.[0];
  let prior=find(30000);
  const cap=find(180000);
  function renewed(expected=true){
    assert.equal(prior!==find(30000),expected);
    prior=find(30000);assert.equal(find(180000),cap);
  }
  const req=(path,method="GET")=>tunnel.onLoadRequest({path,method});
  const page=req("/api/page?secret=never","POST");renewed();
  page({type:"response",status:200});renewed();
  page({type:"data",data:new Uint8Array(36)});renewed();
  const events=req("/api/events?page=never");renewed();
  events({type:"response",status:200});renewed();
  events({type:"data",data:new Uint8Array(4)});renewed();
  events({type:"data",data:new Uint8Array(4)});renewed(false);
  body.dataset.portalStage="state";inspect();renewed();inspect();renewed(false);
  req("/api/state")({type:"response",status:304});renewed();
  body.dataset.portalStage="chat";inspect();renewed();
  req("/api/topics/"+"b".repeat(32)+"/chat?token=never")({type:"response",status:502});renewed(false);
  events({type:"data",data:new Uint8Array(4)});renewed(false);
  prior();
  await assert.rejects(result,e=>/同步群聊.*HTTP 502/.test(e.message) && !/never|bbbb|token/.test(e.message));
  assert.equal(timers.size,0);
});

test("static bytes renew only the 30s stall deadline, not the three minute cap",async()=>{
  const {context}=loadGate("timer");
  const timers=new Map();
  const tunnel={closed:new AbortController(),rtcChannel:{},loseRtc:r=>tunnel.reason=r};
  Object.assign(context,{frame:new EventTarget(),tunnel,
    setTimeout(fn,ms){const handle=()=>fn();timers.set(handle,ms);return handle;},clearTimeout(fn){timers.delete(fn);}});
  const result=runInContext("waitForWorkbench(frame,tunnel,false)",context);
  const find=ms=>Array.from(timers).find(([,time])=>time===ms)?.[0];
  const cap=find(180000),first=find(30000);
  const file=tunnel.onLoadRequest({method:"GET",path:"/assets/app.js"});
  file({type:"response",status:200,staticBytes:500000});
  assert.equal(find(30000),first);
  file({type:"data",data:new Uint8Array(250000)});
  assert.equal(context.document.getElementById("transfer").querySelector("output").textContent,"50%");
  assert.ok(timers.has(cap));
  assert.ok(!timers.has(first));
  assert.equal(timers.size,2);
  cap();
  await assert.rejects(result,/加载超时/);
  assert.equal(tunnel.reason,"dc_load_timeout");
  assert.equal(timers.size,0);
});

test("reused sync counts real state/chat bytes, ignores stale requests and never claims a download",async()=>{
  const {context,nodes}=loadGate("reused");
  const timers=new Map();
  const frame=new EventTarget();
  const tunnel={closed:new AbortController(),canRtc:true};
  Object.assign(context,{frame,tunnel,
    setTimeout(fn,ms){const handle=()=>{timers.delete(handle);fn();};timers.set(handle,ms);return handle;},
    clearTimeout(fn){timers.delete(fn);}});
  const wait=()=>runInContext("waitForWorkbench(frame,tunnel,true)",context);
  const find=ms=>Array.from(timers).find(([,time])=>time===ms)?.[0];
  const request=path=>tunnel.onLoadRequest({method:"GET",path});
  const data={type:"data",data:new Uint8Array(192*1024)};
  const pending=wait(),cap=find(180000),initial=find(30000);
  const text=()=>nodes.get("loading").querySelector(".portal-spinner + span").textContent;
  const percent=()=>nodes.get("transfer").querySelector("output").textContent;
  assert.match(text(),/同步工作台/);
  const subscription=request("/api/events");
  subscription({type:"response",status:200});
  subscription(data);
  const subscribed=find(30000);
  assert.notEqual(subscribed,initial);
  subscription(data);
  assert.equal(find(30000),subscribed,"heartbeats never renew load");
  assert.equal(request("/assets/app.js"),undefined);
  const failed=request("/api/state");
  failed({type:"response",status:503});failed(data);
  assert.equal(find(30000),subscribed);
  const state=request("/api/state?recent=30");
  state({type:"response",status:200});state(data);
  assert.notEqual(find(30000),subscribed);
  const next=find(30000);
  const chat=request("/api/topics/"+"a".repeat(32)+"/chat?limit=30");
  assert.match(text(),/同步群聊/);
  chat({type:"response",status:200});chat(data);
  assert.notEqual(find(30000),next);
  assert.equal(percent(),"");
  assert.equal(find(180000),cap);
  assert.equal(find(8000),undefined);
  const route=nodes.get("switch-route");
  assert.equal(route.textContent,"切换为 WebRTC");
  const switchNow=route.onclick;
  switchNow();switchNow();
  await assert.rejects(pending,/切换连接/);
  assert.equal(route.hidden,true);
  assert.equal(tunnel.restartRelay,false);
  assert.equal(tunnel.restartRequested,true);
  assert.equal(timers.size,0);
  tunnel.canRtc=false;
  const fresh=wait(),timeout=find(30000);
  assert.equal(route.hidden,true);
  assert.equal(route.onclick,null);
  switchNow();
  chat(data);
  assert.equal(find(30000),timeout);
  assert.match(text(),/同步工作台/);
  timeout();
  await assert.rejects(fresh,/加载超时/);
  assert.equal(timers.size,0);
});

test("one Portal resync, scoped revisions, privacy teardown, recovery before final retirement",async()=>{
  const {exports:page,window,sources}=loadPageEvents();
  const calls=[];
  page.onPrivacyLocked(()=>calls.push("screen"));
  page.beforePrivacyLock(()=>calls.push("mic"));
  page.onPrivacyUnlocked(()=>calls.push("unlock"));
  page.onPortalResync(()=>calls.push("resync"));
  page.onRecoverDrafts(doc=>{assert(doc.body);calls.push("drafts");});
  page.onPageRetired(()=>calls.push("retire"));
  const release=page.onStateChange(change=>calls.push(change?.scope??"full"));
  await page.openWorkbenchPage(()=>calls.push("start"));
  const emit=(source,from)=>source.message(JSON.stringify({epoch:"t",revision:from+1,from,scope:"chat",topic:"A"}));
  emit(sources[0],0);
  sources[0].message("locked");
  const reconnect=()=>window.dispatchEvent(new Event("ff:portal-resync"));
  reconnect();
  assert.equal(sources.length,2);
  sources[0].message("replaced");
  assert(!page.pageRetired);
  emit(sources[1],1);
  emit(sources[1],3);
  release();
  emit(sources[1],4);
  sources[1].message("replaced");
  reconnect();
  emit(sources[1],5);
  assert.equal(sources.length,2);
  assert.deepEqual(calls,["start","unlock","full","mic","screen","resync","unlock","chat","unlock","full","unlock","drafts","retire"]);
});
