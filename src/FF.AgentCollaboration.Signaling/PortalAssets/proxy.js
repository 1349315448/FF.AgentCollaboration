async function nextChunk(reader) {
  while (true) {
    const {done,value}=await reader.read();
    if (done) return undefined;
    if (value.length) return value;
  }
}

function needsBoundary(headers) {
  const type=headers["content-type"];
  return !type || /^multipart\/form-data(?:\s*;|$)/i.test(type) && !/;\s*boundary\s*=/i.test(type);
}

function restoreBoundary(headers, prefix) {
  const text=new TextDecoder().decode(prefix);
  const end=text.indexOf("\r\n\r\n");
  const partHeaders=end<0 ? text : text.slice(0,end);
  const boundary=/^--([A-Za-z0-9_-]{1,70})\r\n/.exec(partHeaders)?.[1];
  if (boundary && /\r\nContent-Disposition:[ \t]*form-data\b/i.test(partHeaders))
    headers["content-type"]="multipart/form-data; boundary="+boundary;
}

// Synthetic SW responses bypass the network HTTP cache. Keep only complete hashed
// static GETs for this gate and tab, bounded across all attached workbenches.
const assets=new Map();
let retained=0;
async function proxy(request, parent, tab, path) {
  const get=request.method==="GET";
  const hashed=get && /^\/assets\/[\w.-]+-[\w-]{8,}\.(?:js|css|webp|svg)$/.test(path);
  const vendor=get && /^\/vendor\/[\w./-]+$/.test(path) && !path.includes("..");
  const transfer=(bytes,expected=0)=>{
    if(hashed||vendor||path==="/")parent.postMessage({type:"portal-transfer",tab,bytes,expected},[]);
  };
  const key=hashed && parent.id+":"+tab+":"+path;
  const cached=key && assets.get(key);
  if(cached && request.cache!=="reload" && request.cache!=="no-store" && !request.headers.has("range")){
    transfer(cached.blob.size,cached.blob.size);
    return new Response(cached.blob,{headers:cached.headers});
  }
  let parts,assetHeaders,size=0;
  const canUpload=request.method!=="GET" && request.method!=="HEAD";
  const reader=canUpload ? request.body?.getReader() : null;
  const headers=Object.fromEntries(request.headers);
  const initial=[];
  try {
    // Workers without an exposed body stream can still read the serialized request.
    const first=reader ? await nextChunk(reader) : canUpload ? new Uint8Array(await request.arrayBuffer()) : undefined;
    if (first?.length) initial.push(first);
    if (initial.length && needsBoundary(headers)) {
      // A stream can split the first part's headers between chunks.
      const prefix=new Uint8Array(8192);
      let length=0;
      for (let chunk=first;chunk;) {
        const slice=chunk.subarray(0,prefix.length-length);
        prefix.set(slice,length);
        length+=slice.length;
        if (!reader || length===prefix.length || !prefix.subarray(0,Math.min(length,2)).every(byte=>byte===45) ||
            new TextDecoder().decode(prefix.subarray(0,length)).includes("\r\n\r\n")) break;
        chunk=await nextChunk(reader);
        if (chunk) initial.push(chunk);
      }
      restoreBoundary(headers,prefix.subarray(0,length));
    }
  } catch {
    void reader?.cancel().catch(()=>{});
    return new Response(null,{status:502});
  }
  const {port1, port2} = new MessageChannel();
  let listener;
  let uploadDone;
  let responded = false, stopped = false, streamOpen = true;
  const response = new Promise(resolve => { listener = resolve; });
  let controller;
  const body = new ReadableStream({
    start(stream) { controller = stream; },
    cancel() { streamOpen = false; stop(); }
  });
  const timeout = setTimeout(() => {
    respond(new Response(null,{status:504}));
    stop();
  },initial.length ? 600_000 : 30_000);
  port1.onmessage = ({data}) => {
    if (stopped) return;
    if(data.type === "upload-ack") {
      const acknowledge = uploadDone;
      uploadDone = undefined;
      acknowledge?.(true);
    } else if (data.type === "response" && !responded) {
      clearTimeout(timeout);
      const headers = new Headers(data.headers);
      if(hashed && data.status===200 && !headers.has("Content-Range")){
        headers.set("Cache-Control","private, max-age=31536000, immutable");
        if(request.cache!=="no-store"){parts=[];assetHeaders=headers;}
      }else if(!vendor || data.status!==200 || !headers.has("Cache-Control")){
        headers.set("Cache-Control","no-store");
      }
      if(data.status===200 && data.staticBytes>0)transfer(0,data.staticBytes);
      if(path==="/" && request.mode==="navigate")
        headers.set("Content-Security-Policy", "default-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self' blob:; frame-src 'self'; frame-ancestors 'self'; object-src 'none'; base-uri 'none'");
      const empty = request.method === "HEAD" || [204,205,304].includes(data.status);
      if (empty) finishBody();
      respond(new Response(empty ? null : body, {status:data.status,headers}));
    } else if (data.type === "data") {
      if(streamOpen && responded){
        const n=data.data.byteLength;
        transfer(n);
        size+=n;
        if(size>8*1024*1024)parts=null;
        parts?.push(data.data);
        controller.enqueue(data.data);
      }
    } else if (data.type === "end" || data.type === "error") {
      if (!responded) respond(new Response(null,{status:502}));
      if(parts && data.type==="end" && size && !assets.has(key)){
        while(retained+size>16*1024*1024 || assets.size>=128){
          const first=assets.keys().next().value;
          retained-=assets.get(first).blob.size;
          assets.delete(first);
        }
        assets.set(key,{blob:new Blob(parts),headers:assetHeaders});
        retained+=size;
      }
      finishBody(data.type === "error" ? new Error("远程连接中断") : undefined);
      stop(false);
    }
  };
  function respond(value) {
    responded = true;
    listener(value);
  }
  function finishBody(error) {
    if (!streamOpen) return;
    streamOpen = false;
    if (error) controller.error(error);
    else controller.close();
  }
  function stop(tellParent=true) {
    if (stopped) return;
    stopped = true;
    clearTimeout(timeout);
    request.signal.removeEventListener("abort",abort);
    if (!responded) respond(new Response(null,{status:502}));
    finishBody();
    if(tellParent)port1.postMessage({type:"cancel"});
    uploadDone?.(false);
    void reader?.cancel().catch(()=>{});
    port1.close();
  }
  function abort() { stop(); }
  request.signal.addEventListener("abort",abort,{once:true});
  if(request.signal.aborted) {
    port2.close();
    stop(false);
    return response;
  }
  parent.postMessage({type:"portal-fetch",tab,path,method:request.method,headers,body:initial.length>0},[port2]);
  if(initial.length)void (async()=>{
    for (let value=initial.shift();value && !stopped;value=initial.shift() ?? (reader && await nextChunk(reader))) {
      for(let i=0;i<value.length;i+=32768) {
        const accepted=new Promise(resolve=>{uploadDone=resolve;});
        port1.postMessage({type:"upload",data:value.slice(i,i+32768)});
        if(!await accepted)return;
      }
    }
    if (!stopped) port1.postMessage({type:"upload-end"});
  })().catch(()=>stop());
  return response;
}
