const {chromium}=require("playwright");
const {fakeInput,speak}=require("./voice_input.cjs");
const assert=require("node:assert/strict");
const [base,out,body]=process.argv.slice(2);
require("fs").mkdirSync(out,{recursive:true});
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,
   args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 try{
  for(const width of [390,1440,320,1040])for(const colorScheme of ["light","dark"]){
   const mobile=width<768;
   const p=await browser.newPage({viewport:{width,height:mobile?844:900},hasTouch:mobile,colorScheme});
   p.setDefaultTimeout(20000);
   const errors=[],events=[];
   await fakeInput(p);
   p.on("pageerror",e=>errors.push(e.message));
   p.on("websocket",ws=>{if(ws.url().includes("/voice/"))ws.on("framesent",f=>{
     const m=JSON.parse(f.payload);if(m.type!=="audio")events.push(m.type);
   });});
   await p.route("**/*",async route=>{
     const u=new URL(route.request().url());
     if(u.origin!==base)return route.abort();
     if(u.pathname.endsWith("/voice/audit")){
       const rows=await (await route.fetch()).json();
       const sample=rows.find(r=>r.reason==="pending_recipient");
       assert(sample);
       return route.fulfill({json:[sample,{...sample,toolName:"voice_prepare_message_extended_operation_test",
          traceId:"f".repeat(32),durationMs:123456},...rows.filter(r=>r!==sample)]});
     }
     return route.continue();
   });
   await p.goto(base);
   await p.waitForSelector("#connection[data-state=online]");
   if(colorScheme==="light" && [390,1440].includes(width)){
     // Keep the original project selected when opening another browser page.
     await speak(p);
     const field=p.locator("#group-chat-input");
     for(let count=1;count<=2;count++){
       for(let i=0;i<160 && events.filter(e=>e==="commit").length<count;i++)await p.waitForTimeout(100);
       await p.locator(".voice-state").filter({hasText:"请补充收件人"}).waitFor();
       await p.waitForTimeout(800);
       assert.equal(await field.inputValue(),"");
       await p.evaluate(()=>window.framesLeft=9);
     }
     for(let i=0;i<150&&!events.includes("composed");i++)await p.waitForTimeout(100);
     assert.equal(await field.inputValue(),"@CTO助理 "+body,events.join("/"));
     await p.waitForTimeout(400);
     assert(await field.evaluate(el=>el===document.activeElement));
     assert.equal(events.filter(e=>e==="composed").length,1);
     assert(!events.includes("navigated"));
     await p.screenshot({path:out+"/"+width+"-draft.png"});
     await p.keyboard.press("Escape");
     console.log("PASS",width,"draft focused",events.join("/"));
   }
   if(width===320 && colorScheme==="light"){
     await speak(p);
     await p.locator(".voice-current").filter({hasText:"请核对正文后手动发送"}).waitFor();
     assert.equal(await p.locator("#group-chat-input").inputValue(),"@CTO助理 先复查，不要发布");
     assert(events.includes("composed"));
     await p.screenshot({path:out+"/320-manual.png"});
     await p.keyboard.press("Escape");
     console.log("PASS recovered draft manual review hint");
   }
   if(width===1040 && colorScheme==="dark"){
     const field=p.locator("#group-chat-input");
     await speak(p);
     for(let i=0;i<120&&!events.includes("commit");i++)await p.waitForTimeout(100);
     assert(events.includes("commit"));
     await p.waitForTimeout(400);
     await field.fill("保留手写");
     await p.waitForTimeout(1800);
     assert.equal(await field.inputValue(),"保留手写");
     assert(!events.includes("composed"));
     console.log("PASS manual edit cancels delayed draft");
   }
   if(mobile){
     await p.locator(".mobile-navigation button").filter({hasText:"设置"}).click();
     await p.locator(".settings-index button").filter({hasText:"语音助手"}).click();
   }else{
     await p.click("#open-settings");
     await p.click("#settings-category-voice");
   }
   await p.locator(".voice-settings").getByText("操作记录",{exact:true}).click();
   const root=p.locator(".voice-history");
   await root.locator("summary").nth(1).click();
   await p.waitForTimeout(350);
   await p.screenshot({path:out+"/"+width+"-"+colorScheme+".png"});
   const rects=await root.evaluate(el=>{
     const box=s=>el.querySelector(s).getBoundingClientRect();
     const a=box("strong"),b=box("button"),c=box("button:last-child");
     return [a.left,a.right,b.left,c.right,a.y,b.y,el.scrollWidth-el.clientWidth];
   });
   console.log(width,colorScheme,rects);
   const [l,r,x,right,y,by,overflow]=rects;
   assert(l>0 && r<x && right<width && Math.abs(y-by)<15 && overflow<=1);
   assert.equal(await root.locator(".voice-outcome").first().textContent(),"待补收件人");
   assert.deepEqual(errors,[]);
   await p.close();
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});