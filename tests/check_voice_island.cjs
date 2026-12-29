// Run with an isolated production build. No host, real microphone or external API.
const {chromium}=require("playwright"), assert=require("node:assert/strict");
const fs=require("node:fs"),path=require("node:path"),http=require("node:http");
const {fakeInput,feedback}=require("./voice_input.cjs");
const dist=path.resolve(process.argv[2]),out=path.resolve(process.argv[3]);
fs.mkdirSync(out,{recursive:true});
const baseline=process.argv[4]==="baseline";
const project="D:\\fixture",topic="a".repeat(32),agent="b".repeat(32),other="c".repeat(32);
const rows=Array.from({length:40},(_,i)=>({id:String(100-i).padStart(32,"0"),topic,source:agent,sender:"小林",kind:"post",
  text:"核对发布计划与回归记录 "+(100-i),createdAt:new Date(1750000000000-i*10000).toISOString(),receipts:[],attachments:[]}));
let alerts=[],version=0;
const streams=new Set();
function refresh(){const data={epoch:"test",from:version,revision:++version,scope:"both",topic};
  for(const res of streams) res.write("data: "+JSON.stringify(data)+"\n\n");}
const server=http.createServer((req,res)=>{
 const p=new URL(req.url,"http://localhost").pathname;
 const json=value=>{res.writeHead(200,{"Content-Type":"application/json","Cache-Control":"no-store"});res.end(JSON.stringify(value));};
 if(p==="/api/page")return json("test");
 if(p==="/api/initialize")return json({initialized:true});
 if(p==="/api/voice/availability")return json({enabled:true,dictationEnabled:true});
 if(p==="/api/events/revision")return json({epoch:"test",revision:version});
 if(p==="/api/events"){streams.add(res);res.on("close",()=>streams.delete(res));
   res.writeHead(200,{"Content-Type":"text/event-stream"});return res.write("data: "+JSON.stringify({epoch:"test",revision:version,from:-1,scope:"both"})+"\n\n");}
 if(p==="/api/state")return json({project,projects:[project],timeline:[],timelineTopic:req.url.includes(other)?other:topic,alerts,topics:[{id:topic,project,name:"研发小组",status:"active",activity:"working"},{id:other,project,name:"产品小组",status:"active"}],
 windows:[{agent:{id:agent,topicId:topic,name:"小林",engine:"codex",project,online:true},workingMs:100,activity:"working",inbox:[],inputReady:true}]});
 if(p.endsWith("/chat"))return json(rows);
 const f=path.resolve(dist,"."+(p==="/"?"/index.html":p));
 if(!f.startsWith(dist+path.sep)||!fs.existsSync(f)||!fs.statSync(f).isFile()){res.writeHead(404);return res.end();}
 const mime={".html":"text/html",".js":"text/javascript",".css":"text/css",".svg":"image/svg+xml"};
 res.writeHead(200,{"Content-Type":mime[path.extname(f)]||"application/octet-stream"});res.end(fs.readFileSync(f));
});
(async()=>{
 await new Promise(done=>server.listen(0,"127.0.0.1",done));
 const base="http://127.0.0.1:"+server.address().port;
 assert.notEqual(server.address().port,5186);
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream","--disable-background-networking","--renderer-process-limit=1"]});
 try{
 const p=await browser.newPage({viewport:{width:1040,height:820},hasTouch:true});
 p.setDefaultTimeout(12000);
 const errors=[];p.on("pageerror",e=>errors.push(e.message));
 await fakeInput(p);
 await p.route("**/*",r=>r.request().url().startsWith(base)?r.continue():r.abort());
 let socket;const sent=[];
 await p.routeWebSocket("**/api/voice/session**",ws=>{socket=ws;ws.onMessage(data=>{const m=JSON.parse(data);if(m.type!=='audio')sent.push(m);});ws.send(JSON.stringify({type:"ready",rate:16000}));});
 const send=msg=>socket.send(JSON.stringify(msg));
 const shot=name=>p.screenshot({timeout:60000,path:path.join(out,name+".png")});
 const measure=()=>p.evaluate(()=>{
   const box=s=>document.querySelector(s)?.getBoundingClientRect();
   return {width:box(".voice-island")?.width,y:box(".chat-header")?.top,scroll:document.querySelector(".chat-thread")?.scrollTop,
     close:box(".voice-end")?.left,top:box(".voice-island")?.top};
 });
 await p.goto(base);
 const cdp=await p.context().newCDPSession(p);
 const theme=async mode=>{await p.emulateMedia({colorScheme:mode});await p.evaluate(value=>document.documentElement.dataset.theme=value,mode);};
 const pause=ms=>p.waitForTimeout(ms),mic=p.locator(".voice-island");
 const until=async fn=>{for(let i=0;i<80;i++){if(fn())return;await pause(80);}throw Error(JSON.stringify(sent.map(x=>x.type)));};
 if(process.argv[4]==="priority"){
   await p.locator(".voice-command").click();
   await mic.filter({hasText:"聆听中"}).waitFor();
   const preview=p.locator(".voice-preview"),toggle=p.locator(".voice-steps");
   const actions=preview.getByRole("button"),body="请核对今天的进度，先不要发布";
   for(const width of [320,390,1040,1440]){
     await p.setViewportSize({width,height:844});
     for(const mode of ["dark","light"]){
       await theme(mode);
       send({type:"turn",preview:body,text:"请补充收件人"});
       await preview.getByText(body,{exact:true}).waitFor();
       await preview.getByText(/说出收件人/).waitFor();
       const check=async(state,n)=>{
         await pause(350);
         assert.equal(await actions.count(),n);
         if(n)assert.deepEqual(await actions.allTextContents(),["填入当前输入框","复制","丢弃"]);
         assert(await preview.evaluate(el=>el.getBoundingClientRect().left>=0&&
           el.getBoundingClientRect().right<=innerWidth&&el.scrollWidth<=el.clientWidth+1&&
           [...el.querySelectorAll("button")].every(btn=>{
             const r=btn.getBoundingClientRect();
             return document.elementFromPoint(r.x+r.width/2,r.y+r.height/2)?.closest("button")===btn;
           })));
         await shot(width+"-"+mode+"-"+state);
       };
       await check("speech",0);
       await toggle.click();
       await check("expanded",3);
       await toggle.click();
       await check("collapsed",0);
       send({type:"forgotten"});
       await preview.getByText("已超时 · 正文已保留").waitFor();
       await check("timeout",3);
       console.log("PASS",width,mode,"speech, expanded, collapsed, timeout");
     }
   }
   let prompted=false;
   p.once("dialog",async dialog=>{prompted=true;await dialog.dismiss();});
   await p.locator(".voice-end").click();
   await until(()=>prompted);
   assert(await preview.isVisible());
   await actions.first().click();
   await p.waitForFunction(value=>document.querySelector("#group-chat-input")?.value===value,body);
   await until(()=>sent.some(m=>m.type==="dismissPreview"&&m.data==="insert"));
   assert(!sent.some(m=>m.type==="submitted"||m.type==="forget"));
   send({type:"turn",text:"已填入输入框",reset:true,history:[{time:1750000000,kind:"查询",result:"保留此前记录"}]});
   await preview.waitFor({state:"hidden"});
   await toggle.click();
   await p.getByText(/保留此前记录/).waitFor();
   send({type:"turn",preview:body,text:"请补充收件人"});
   await preview.getByRole("button",{name:"丢弃"}).click();
   await until(()=>sent.some(m=>m.type==="dismissPreview"&&m.data==="discard"));
   assert(!sent.some(m=>m.type==="submitted"||m.type==="forget"));
   assert.equal(await p.locator("#group-chat-input").inputValue(),body);
   send({type:"turn",text:"已丢弃待补正文",reset:true,history:[{time:1750000000,kind:"查询",result:"保留此前记录"}]});
   await preview.waitFor({state:"hidden"});
   if(!await p.getByText(/保留此前记录/).isVisible())await toggle.click();
   await p.getByText(/保留此前记录/).waitFor();
   await p.getByRole("button",{name:"清除本次记忆"}).click();
   await until(()=>sent.some(m=>m.type==="forget"));
   assert.equal(sent.filter(m=>m.type==="forget").length,1);
   assert.deepEqual(errors,[]);
   console.log("PASS pending hangup protection, manual insert, zero submission");
   return;
 }
 if(process.argv[4]!=="mobile"){
   await p.locator(".voice-command").waitFor();
   await p.evaluate(()=>document.fonts.ready);
   console.log("initial history before settling",await measure());
   // Wait for initial history and its automatic scroll to finish, before taking the first sample.
   await p.waitForFunction(()=>{
     const t=document.querySelector(".chat-thread");
     return t?.scrollTop>0&&t.scrollHeight-t.scrollTop-t.clientHeight<=1;
   });
   await p.waitForTimeout(500);
   const start=await measure();
   await p.locator(".voice-command").click();
   await p.locator(".voice-state").filter({hasText:"聆听中"}).waitFor();
   const idle=await measure();
   const reply="当前组共有十二位成员，正在核实最新一轮的结果。";
   send({type:"turn",text:reply,history:[{time:1700000000,kind:"查成员",result:"已完成"}]});
   await p.getByText(reply,{exact:true}).waitFor();
   const active=await measure();
   console.log("1040",JSON.stringify({start,idle,active}));
   if(baseline){await shot("before");return;}
   const panel=p.locator(".voice-panel");
   const stable=(a,b)=>{for(const key of ["width","close","y","scroll","top"])if(a[key]!=null)assert(Math.abs(a[key]-b[key])<=1,JSON.stringify({key,a,b}));};
   stable(start,idle);stable(start,active);stable(idle,active);
   await shot("after");
   await p.locator(".chat-thread").evaluate(el=>el.scrollTop=Math.round(el.scrollHeight*.48));
   await pause(350);
   const reading=await measure();console.log("reading",reading);assert(reading.scroll>0&&reading.scroll<start.scroll);
   const verify=async name=>{
     const stat=await p.evaluate(()=>{
       const el=s=>document.querySelector(s),box=s=>el(s)?.getBoundingClientRect();
       const m=box(".voice-island"),p=box(".voice-panel"),n=box(".global-island");
       const end=box(".voice-end");
       const gap=document.elementFromPoint(m.left+m.width/2,m.bottom+3);
       const overlap=[...document.querySelectorAll(".chat-header-title,.chat-header-actions,.topbar-right,.global-island")].filter(node=>{
         const b=node.getBoundingClientRect();return b.width&&b.height&&[m,p].some(r=>r&&b.left<r.right&&b.right>r.left&&b.top<r.bottom&&b.bottom>r.top);
       }).map(node=>node.className);
       return {width:m.width,top:m.top,delta:p.top-m.bottom,dx:p.x+p.width/2-m.x-m.width/2,
         overflow:p.right>innerWidth||p.x<0||p.bottom>innerHeight||el(".voice-panel").scrollWidth>el(".voice-panel").clientWidth+1,
         gapFree:!gap?.closest(".voice-stack"),endHit:!!document.elementFromPoint(end.x+10,end.y+10)?.closest(".voice-end"),
         overlap,notice:n?.bottom,theme:document.documentElement.dataset.theme};
     });
     console.log(name,JSON.stringify(stat));await shot(name);
     assert(stat.width===122&&Math.abs(stat.delta-6)<1&&Math.abs(stat.dx)<1&&!stat.overflow&&stat.gapFree&&stat.endHit&&!stat.overlap.length,name);
   };
   await p.locator(".voice-steps svg").click();
   await p.locator(".voice-plan").waitFor();await verify("history");
   await p.locator(".voice-steps").click();
   await panel.waitFor({state:"detached"});
   stable(reading,await measure());
   await p.locator(".voice-recall").click();
   await p.locator(".voice-plan").waitFor();await p.locator(".voice-steps").click();
   await p.locator(".voice-body").click();await mic.filter({hasText:"已静音"}).waitFor();
   await p.locator(".voice-body").click();await mic.filter({hasText:"聆听中"}).waitFor();
   for(const text of ["当前组一位成员（未保存正文，如需发消息请说明收件人和完整正文）","没有待确认的草稿","已切 目标小组","已切 A"]){
     send({type:"turn",text});await feedback(p,text);
   }
   send({type:"silence",seconds:12});await panel.getByText("12s 后挂断").waitFor();
   for(const width of [1440,1040,768,767,375,320,768]){
     await p.setViewportSize({width,height:820});await pause(320);
     assert.equal(await p.locator(".voice-command").count(),width>=768?1:0);
     for(const mode of ["light","dark"]){
       await theme(mode);send({type:"stage",text:"理解中"});await feedback(p,"理解中");await pause(100);
       const before=await measure();
       const text=mode==="light"?reply:"测试结果 "+("verylongname".repeat(80));
       send({type:"delta",text});await feedback(p,text);await pause(100);
       stable(before,await measure());
       await verify(width+"-"+mode);
       if(mode==="dark")assert(await panel.evaluate(el=>{el.scrollTop=100;return el.scrollTop>0;}));
     }
   }
   for(const factor of [1.25,2]){
     await cdp.send("Emulation.setDeviceMetricsOverride",{width:Math.round(1440/factor),height:Math.round(900/factor),mobile:false,deviceScaleFactor:factor});
     send({type:"stage",text:reply});await feedback(p,reply);await pause(350);await verify("scale-"+factor);
   }
   await cdp.send("Emulation.clearDeviceMetricsOverride");await p.setViewportSize({width:1040,height:820});
   alerts=[{id:"fixture",project,topicId:other,topicName:"产品小组",sender:"小王",title:"测试审批",kind:"approval",createdAt:new Date().toISOString()}];
   refresh();await p.locator(".global-island").waitFor();await pause(600);
   send({type:"turn",preview:"请检查进度",text:"请补充收件人"});await feedback(p,"请补充收件人");
   await verify("coexist-preview");
   await pause(120);const toastClear=await p.evaluate(()=>{
     const toast=document.createElement("div");toast.className="ui-toast";toast.textContent="操作完成";
     document.body.append(toast);
     const gap=toast.getBoundingClientRect().top-document.querySelector(".voice-stack").getBoundingClientRect().bottom;
     toast.remove();return gap;
   });
   console.log("toast gap",toastClear);assert(toastClear>=5, "toast gap "+toastClear);
   alerts=[];refresh();
   await p.locator(".global-island").waitFor({state:"hidden"});
   send({type:"turn",text:"准备选人"});await feedback(p,"准备选人");
   await p.evaluate(()=>window.framesLeft=16);
   await until(()=>sent.some(m=>m.type==="listen"));
   send({type:"partial",seq:1,text:"测试口述"});await p.locator(".voice-caption").waitFor();
   await until(()=>sent.some(m=>m.type==="commit"));
   send({type:"compose",edit:{body:"请检查回执",choices:[agent,other].map((id,i)=>({id,name:"小林",project,topic:"测试"+i,topicId:topic}))}});
   const option=p.locator(".voice-options button").first();
   await option.waitFor();await option.focus();const pos=await option.boundingBox();
   assert.equal(await p.locator(".voice-caption").count(),0);
   await p.evaluate(()=>window.framesLeft=32);
   await until(()=>sent.filter(m=>m.type==="listen").length===2);
   send({type:"partial",seq:2,text:"我正在补充细节".repeat(50)});await p.locator(".voice-caption").waitFor();
   assert(await option.evaluate(e=>document.activeElement===e));assert.deepEqual(await option.boundingBox(),pos);
   await verify("choices-partial");
   send({type:"end",outcome:"cancelled"});await p.locator(".voice-notice").waitFor();
   assert.equal(await mic.count(),0);await shot("ended");await panel.waitFor({state:"detached"});
   await p.locator(".voice-command").click();
   await mic.filter({hasText:"聆听中"}).waitFor();
   await p.evaluate(()=>{window.open=()=>null;});
   send({type:"navigate",view:"link",topicId:topic,requestId:"link",item:{link:base+"/test",post:"fixture",name:"说明"}});
   await p.locator(".voice-link").waitFor();await p.locator(".voice-end").click();
   await mic.waitFor({state:"detached"});await p.locator(".voice-link").waitFor();await shot("link-only");
   await p.locator(".topbar-nav").getByText("产品小组",{exact:true}).click();
   await p.locator(".voice-stack").waitFor({state:"detached"});
   await p.locator(".topbar-nav").getByText("研发小组",{exact:true}).click();
 }
 for(const width of [320,375]){
   await p.setViewportSize({width,height:720});await pause(300);
   await p.locator(".voice-toggle[data-mode=mic]").waitFor();
   const b=await p.locator(".voice-toggle[data-mode=mic]").boundingBox();
   const touch=(type,dy=0)=>cdp.send("Input.dispatchTouchEvent",{type,touchPoints:type==="touchEnd"?[]:[{x:b.x+12,y:b.y+12+dy}]});
   await touch("touchStart");await p.locator(".voice-inline-status").filter({hasText:"听写中"}).waitFor();
   await shot(width+"-hold");await touch("touchMove",-90);await pause(100);await touch("touchEnd");
   await p.locator(".voice-inline-status").waitFor({state:"hidden"});assert.equal(await mic.count(),0);
   assert.equal(await p.locator("#group-chat-input").inputValue(),"");assert(await p.evaluate(()=>window.tracks.every(t=>t.readyState==="ended")));
   const commits=()=>sent.filter(m=>m.type==="commit").length;
   const count=commits();
   await touch("touchStart");await p.locator(".voice-inline-status").filter({hasText:"听写中"}).waitFor();
   await p.evaluate(()=>window.framesLeft=12);
   send({type:"partial",text:"语音测试"});await p.locator(".dictation-preview").waitFor();
   await pause(520);await touch("touchEnd");
   await until(()=>commits()===count+1);
   send({type:"transcript",text:"语音测试，不发送"});
   const field=p.locator("#group-chat-input");
   await p.waitForFunction(()=>document.querySelector("#group-chat-input").value==="语音测试，不发送");
   await shot(width+"-insert");
   await p.locator(".chat-followup-bar button").filter({hasText:"撤销"}).click();
   await p.waitForFunction(()=>document.querySelector("#group-chat-input").value==="");
   await field.blur();console.log("PASS",width,"cancel, release, insert and undo");
   assert(await p.evaluate(()=>window.tracks.every(t=>t.readyState==="ended")));
 }
 console.log("PASS",process.argv[4]==="mobile"?"mobile hold":"voice island / mobile hold");
 assert.deepEqual(errors,[]);
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;}).finally(()=>{server.close();server.closeAllConnections();});
