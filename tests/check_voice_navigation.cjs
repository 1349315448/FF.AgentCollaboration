const {chromium}=require("playwright");
const assert=require("node:assert/strict");
const {fakeInput,speak}=require("./voice_input.cjs");
const [base,id]=process.argv.slice(2);
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,
   args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 try{
   for(const [width,takeover] of [[1440,false],[390,false],[1440,true]]){
     const context=await browser.newContext({viewport:{width,height:844}});
     const p=await context.newPage();
     const acks=[],writes=[],errors=[];
     p.on("pageerror",e=>errors.push(e.message));
     p.on("request",r=>{if(r.method()!=="GET"&&new URL(r.url()).pathname==="/api/project")writes.push(r.method());});
     p.on("websocket",ws=>{
         if(!ws.url().includes("/api/voice/session"))return;
         ws.on("framesent",({payload})=>{const m=JSON.parse(payload);if(m.type==="navigated")acks.push(m);});
       });
     await fakeInput(p);
     await p.goto(base);
     await p.locator(".voice-command").waitFor();
     const title=page=>page.locator("#chat-anchor").getAttribute("title");
     const before=await title(p);
     assert(!before.includes("目标小组"),before);
     const closed=p.waitForEvent("websocket",{predicate:ws=>ws.url().includes("/api/voice/session")})
        .then(ws=>new Promise(resolve=>ws.once("close",resolve)));
     if(takeover){
       let notify,release;
       const requested=new Promise(resolve=>{notify=resolve;});
       const held=new Promise(resolve=>{release=resolve;});
       await p.route("**/api/topics/"+id+"/chat*",async route=>{
         notify();await held;await route.abort();
       });
       await speak(p);
       await Promise.race([requested,p.waitForTimeout(6000).then(()=>{throw Error("missing target chat");})]);
       const next=await context.newPage();
       await next.goto(base);
       await next.locator(".voice-command").waitFor();
       await closed;
       release();
       assert.deepEqual(acks,[]);
       assert(!(await title(next)).includes("目标小组"));
       assert.deepEqual(writes,[]);
       await context.close();
       console.log("PASS takeover during pending chat read, no success ack");
       continue;
     }
     await speak(p);
     await p.locator(".voice-state").filter({hasText:/已切 目标小组/}).waitFor({timeout:9500});
     await p.getByRole("button",{name:"挂断",exact:true}).click();
     await closed;
     console.log("navigation",width,before,await title(p),acks.map(a=>a.ready),errors);
     assert.deepEqual(acks.map(a=>[a.topicId,a.ready]),[[id,true]]);
     assert((await title(p)).endsWith(" / 目标小组"));
     assert.equal((await (await p.request.get(base+'/api/state')).json()).project,before.split(' / ')[0]);
     assert.deepEqual([...writes,...errors],[]);
     await context.close();
   }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
