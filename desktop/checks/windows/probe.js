(async () => {
  const r = window.probeResult = {};
  const check = async (key,fn) => {
    try { r[key] = await fn(); } catch (e) { r[key] = String(e); }
  };
  const post = async (path,body) => {
    const res = await fetch("/api/"+path,{method:"POST",headers:body instanceof FormData ? {} :
      {"Content-Type":"application/json"},body:body instanceof FormData ? body : JSON.stringify(body)});
    if(!res.ok) throw Error(path+" HTTP "+res.status);
    return res.json();
  };
  await check("csp",async()=>{
    const policy=(await fetch("/")).headers.get("content-security-policy");
    const s=document.createElement("script");
    s.textContent="window.inlineRan=true";
    document.head.append(s);
    return policy?.includes("default-src 'self'") && !window.inlineRan;
  });
  const events=new EventSource("/api/events?scoped=1");
  let first, topic;
  const received=new Promise(resolve=>{
    events.onmessage=e=>{
      const data=JSON.parse(e.data);
      if(first===undefined) first=data.revision;
      else if(data.revision>first) resolve(true);
    };
  });
  await check("upload",async()=>{
    for(let i=0;i<30 && first===undefined;i++)await new Promise(ok=>setTimeout(ok,100));
    topic=(await post("topics",{name:"M0",project:window.probeProject})).id;
    const form=new FormData();
    form.append("message",JSON.stringify({text:"M0",targets:[]}));
    form.append("files",new File(["M0中文"],"检查.txt",{type:"text/plain"}));
    const route="topics/"+topic+"/chat";
    const {id}=await post(route,form);
    const item=(await (await fetch("/api/"+route)).json()).find(p=>p.id===id);
    const file=item.attachments[0];
    return (await (await fetch("/api/"+route+"/"+id+"/attachments/"+file.key)).text())==="M0中文";
  });
  r.sse=await Promise.race([received,new Promise(ok=>setTimeout(()=>ok(false),3000))]);
  events.close();
  await check("xterm",async()=>{
    if(!window.Terminal) await new Promise((resolve,reject)=>{
      const s=document.createElement("script");s.onload=resolve;s.onerror=reject;s.src="/vendor/xterm.js";document.head.append(s);
    });
    const box=document.createElement("div");
    document.body.append(box);
    const term=new Terminal({cols:40,rows:6});
    term.open(box);
    await new Promise(ok=>term.write("\x1b[32mFF测试\x1b[0m",ok));
    let input="";
    term.onData(s=>{input+=s;r.ime=input.includes("中文");});
    const paste=new DataTransfer();
    paste.setData("text/plain","M0-paste");
    term.textarea.dispatchEvent(new ClipboardEvent("paste",{clipboardData:paste,bubbles:true,cancelable:true}));
    r.clipboard=input.includes("M0-paste") && typeof navigator.clipboard?.writeText==="function";
    term.focus();
    return term.buffer.active.getLine(0).translateToString(true)==="FF测试";
  });
  window.probeReady=true;
})();
