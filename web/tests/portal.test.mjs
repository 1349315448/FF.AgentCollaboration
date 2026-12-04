import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { createContext, runInContext } from "node:vm";
import ts from "typescript";

const assets = new URL("../../src/FF.AgentCollaboration.Signaling/PortalAssets/", import.meta.url);
const workerSource = readFileSync(new URL("worker.js", assets), "utf8");
const clientSource = readFileSync(new URL("client.js", assets), "utf8");
const pageSource = readFileSync(new URL("../src/services/workbenchPage.ts", import.meta.url), "utf8");
const pageModule = ts.transpileModule(pageSource, { compilerOptions: { module: ts.ModuleKind.CommonJS } }).outputText;
const origin = "https://signal.example.test";

function loadGate(id, onRequest, saved = null) {
  const listeners = new Map();
  const window = new EventTarget();
  const button = {};
  const nodes = new Map();
  const node = { addEventListener() {}, querySelector: () => button, value: "" };
  const location = { hash: "", pathname: "/portal", search: "?source=qr" };
  const replaced = [];
  const context = createContext({
    document: { getElementById(id) {
      if (!nodes.has(id)) nodes.set(id, { ...node });
      return nodes.get(id);
    } },
    window,
    navigator: { serviceWorker: { addEventListener: (type, receive) => listeners.set(type, receive) } },
    crypto, TextEncoder, TextDecoder, btoa, atob,
    location, history: { replaceState: (_, __, url) => { location.hash = ""; replaced.push(url); } },
    localStorage: { getItem: () => saved },
    matchMedia: () => ({ matches: false }), fixtureRoute: onRequest
  });
  runInContext(clientSource, context);
  if (onRequest) runInContext("active = { route: fixtureRoute }", context);
  return {
    id, url: origin + "/portal", context, tab: runInContext("tab", context), replaced, nodes,
    setHash(hash) { location.hash = hash; window.dispatchEvent(new Event("hashchange")); },
    postMessage(data, ports) { listeners.get("message")({ data, ports }); }
  };
}

function loadPageEvents() {
  const window = Object.assign(new EventTarget(), {
    location: { pathname: "/portal/app", hostname: "signal.example.test" }, parent: {},
    close() { this.closed = true; },
    setTimeout(callback, delay) { timers.set(++timerId, { callback, delay }); return timerId; },
    clearTimeout(id) { timers.delete(id); }
  });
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
  runInContext(pageModule, createContext({ exports, window, EventTarget, Event, CustomEvent, EventSource: Source,
    fetch: async path => { requests.push(path); return { ok: true, json: async () => "original-view" }; },
    document: { getElementById: () => connection, documentElement: {},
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

function loadWorker(clients) {
  const handlers = new Map();
  const upstream = [];
  // Real MessagePorts with an independent JS realm for each worker start.
  runInContext(workerSource, createContext({
    self: {
      location: { origin },
      clients: { get: async id => clients.find(client => client.id === id), matchAll: async () => clients },
      addEventListener: (type, handle) => handlers.set(type, handle)
    },
    fetch: async request => { upstream.push(request.url); return new Response(null, { status: 404 }); },
    URL, Response, Headers, MessageChannel, ReadableStream, clearTimeout, setTimeout
  }));
  return {
    upstream,
    register(parent) { handlers.get("message")({ data: { type: "portal-tab", tab: parent.tab }, source: parent, ports: [] }); },
    request(path, { clientId = "", resultingClientId = "", navigate = false, ...init } = {}) {
      const request = new Request(origin + path, init);
      if (navigate) Object.defineProperty(request, "mode", { value: "navigate" });
      let response;
      handlers.get("fetch")({ request, clientId, resultingClientId, respondWith: value => { response = value; } });
      return response;
    }
  };
}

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
  assert.equal(gate.nodes.get("result").textContent, "正在连接工作台…");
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
    runInContext(pageModule, createContext({ window, exports, EventTarget }));
    return [exports.fullControlWorkbench, exports.remoteWorkbench];
  }
  assert.deepEqual(capabilities("127.0.0.1", "/"), [true, false]);
  assert.deepEqual(capabilities("signal.example.test", "/portal/app", true), [true, true]);
  assert.deepEqual(capabilities("signal.example.test", "/portal/app"), [false, false]);
  assert.deepEqual(capabilities("192.168.1.3", "/"), [false, false]);
});

test("a closed EventSource reconnects once with the original view after its worker stops", async () => {
  const page = loadPageEvents();
  let starts = 0, refreshes = 0;
  page.window.addEventListener("ff:state-changed", () => refreshes++);
  await page.exports.openWorkbenchPage(() => starts++);
  const original = page.sources[0];
  original.message("state");
  original.error(0);
  assert.equal(page.timers.size, 0, "a CONNECTING stream retries natively");
  original.error(2);
  original.error(2);
  assert.equal(page.connection.dataset.state, "offline");
  page.reconnect();
  assert.deepEqual(page.requests, ["/api/page"]);
  assert.deepEqual(page.sources.map(source => source.url), [original.url, original.url]);
  assert.equal(original.url, "/api/events?page=original-view");
  original.message("replaced");
  page.sources[1].message("state");
  assert.equal(page.exports.pageRetired, false);
  assert.equal(starts, 1);
  assert.equal(refreshes, 1);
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
