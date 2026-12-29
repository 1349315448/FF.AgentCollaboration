const {chromium}=require("playwright");
const {fakeInput,speak}=require("./voice_input.cjs");
const assert=require("node:assert/strict");
const [base,out,...sizes]=process.argv.slice(2);
require("fs").mkdirSync(out,{recursive:true});
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 try{
  for(const size of sizes){
   const [w,colorScheme]=size.split("-"),width=+w;
   const p=await browser.newPage({viewport:{width,height:width===390?844:900},hasTouch:width===390,colorScheme});
   const errors=[],events=[],times=[];
   await fakeInput(p);
   p.on("pageerror",e=>errors.push(e.message));
   let start=0;
   p.on("websocket",ws=>{if(ws.url().includes("/voice/"))ws.on("framereceived",f=>{
     const msg=JSON.parse(f.payload);console.log(msg.type,msg.text||msg.message||"",msg.seq);
   });});
   p.on("console",m=>{if(m.type()==="error")console.log(m.text().slice(0,140));});
   p.on("websocket",ws=>{if(ws.url().includes("/voice/"))ws.on("framesent",f=>{
     const m=JSON.parse(f.payload);
     if(m.type==="commit"||m.type==="undo")start=Date.now();
     if(m.type==="composed")times.push(Date.now()-start);
     if(m.type!=="audio")events.push(m.type);
   });});
   await p.route("**/*",r=>new URL(r.request().url()).origin===base?r.continue():r.abort());
   await p.goto(base);
   await p.waitForSelector("#connection[data-state=online]");
   const field=p.locator("#group-chat-input"),state=p.locator(".voice-panel .voice-current");
   const say=async()=>{await p.waitForTimeout(850);await p.evaluate(()=>window.framesLeft=9);};
   async function check(n,text){
     for(let k=0;k<145 && times.length<n;k++)await p.waitForTimeout(100);
     console.log(size,n,events.join("/"),await state.textContent({timeout:1500}).catch(()=>"-"),await field.inputValue());
     if(times.length!==n)console.log(errors);
     assert.equal(times.length,n);
     assert.equal((await field.inputValue()).trim(),text);
     assert(await field.evaluate(el=>el===document.activeElement));
     const box=await p.locator(".voice-island").boundingBox(),input=await field.boundingBox();
     assert(box.x>=-1&&box.x+box.width<=width+1&&box.y+box.height<input.y);
   }
   const draft="@CTO助理 之前的优化能解决这两个问题吗",add=" 先复查，不要发布";
   await speak(p);
   await check(1,"@CTO助理");
   await say();await check(2,draft);
   await say();await check(3,draft+add);
   await p.screenshot({path:out+"/"+size+".png"});
   if(["390-light","1440-dark"].includes(size)){
     await say();await state.filter({hasText:"当前离线"}).waitFor({timeout:12000});
     await say();await check(4,draft);
     await p.waitForTimeout(250);
     await p.locator(".voice-steps").click();
     await p.screenshot({path:out+"/"+size+"-history.png"});
     await p.locator(".voice-plan button",{hasText:"撤销"}).click();
     await check(5,draft+add);
     await say();await check(6,draft+add+" 只做测试，别上线");
     await p.waitForTimeout(250);
     await p.locator(".voice-steps").click();
     await p.getByText("清除本次记忆",{exact:true}).click();
     await state.filter({hasText:"已清除"}).waitFor({timeout:8000});
     assert((await field.inputValue()).endsWith("只做测试，别上线"));
   }
   console.log("PASS",size,"commit to composed (ms)",JSON.stringify(times));
   assert.deepEqual(errors,[]);
   await p.keyboard.press("Escape");await p.waitForTimeout(300);await p.close();
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
