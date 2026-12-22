const blockSize=32*1024;

export function portalAttachmentRoute(path:string) {
  return /^\/api\/(?:topics\/[a-f0-9]{32}\/chat|windows\/[a-f0-9]{32}\/messages)$/i.test(path);
}

async function* multipart(form:FormData,boundary:string) {
  const encoder=new TextEncoder();
  const quote=(value:string)=>value.replace(/[\r\n"]/g,c=>c==="\r"?"%0D":c==="\n"?"%0A":"%22");
  for (const [name,value] of form) {
    const field=`--${boundary}\r\nContent-Disposition: form-data; name="${quote(name)}"`;
    if (typeof value==="string") {
      yield encoder.encode(field+"\r\n\r\n"+value+"\r\n");
    } else {
      const type=/^[\w.+-]+\/[\w.+-]+$/.test(value.type) ? value.type : "application/octet-stream";
      yield encoder.encode(field+`; filename="${quote(value.name)}"\r\nContent-Type: ${type}\r\n\r\n`);
      for (let offset=0;offset<value.size;offset+=blockSize)
        yield new Uint8Array(await value.slice(offset,offset+blockSize).arrayBuffer());
      yield encoder.encode("\r\n");
    }
  }
  yield encoder.encode(`--${boundary}--\r\n`);
}

export function uploadPortalForm(path:string,form:FormData,headers:Headers,signal?:AbortSignal):Promise<Response> {
  const boundary="ff-"+Array.from(crypto.getRandomValues(new Uint8Array(16)),b=>b.toString(16).padStart(2,"0")).join("");
  headers.set("Content-Type","multipart/form-data; boundary="+boundary);
  return new Promise((resolve,reject)=>{
    if (signal?.aborted) {reject(signal.reason);return;}
    const {port1,port2}=new MessageChannel();
    const chunks:BlobPart[]=[];
    let response:ResponseInit|undefined;
    let ready:(ok:boolean)=>void=()=>{};
    let timeout:ReturnType<typeof setTimeout>;
    let closed=false;
    function stop() {
      if (closed) return;
      closed=true;
      clearTimeout(timeout);
      signal?.removeEventListener("abort",abort);
      port1.close();
      ready(false);
    }
    function fail(error:unknown) {
      if (closed) return;
      port1.postMessage({type:"cancel"});
      stop();
      reject(error);
    }
    const abort=()=>fail(signal?.reason??new Error("上传已取消"));
    const disconnected=()=>fail(new Error("远程上传中断，附件仍在草稿中"));
    signal?.addEventListener("abort",abort,{once:true});
    timeout=setTimeout(disconnected,600_000);
    port1.onmessage=({data})=>{
      switch(data.type) {
        case "upload-ack": ready(true);break;
        case "response": response={status:data.status,headers:data.headers};break;
        case "data": chunks.push(data.data);break;
        case "end":
          if (!response) {disconnected();break;}
          try {
            resolve(new Response(chunks.length?new Blob(chunks):null,response));
            stop();
          } catch {disconnected();}
          break;
        case "error": disconnected();break;
      }
    };
    window.parent.postMessage({type:"portal-attachment",path,headers:Object.fromEntries(headers)},window.location.origin,[port2]);
    void (async()=>{
      for await (const bytes of multipart(form,boundary)) {
        for (let offset=0;offset<bytes.length;offset+=blockSize) {
          if (closed) return;
          const accepted=new Promise<boolean>(resolveAck=>{ready=resolveAck;});
          port1.postMessage({type:"upload",data:bytes.slice(offset,offset+blockSize)});
          if (!await accepted) return;
        }
      }
      if (!closed) port1.postMessage({type:"upload-end"});
    })().catch(disconnected);
  });
}
