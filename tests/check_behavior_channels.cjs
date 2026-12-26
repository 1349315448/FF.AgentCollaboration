// Use a disposable loopback host with at least one synthetic group.
const {chromium}=require("playwright"),path=require("node:path"),assert=require("node:assert/strict");
const [base,out]=process.argv.slice(2);
assert.equal(new URL(base).hostname,"127.0.0.1");
assert.notEqual(new URL(base).port,"5186");
(async()=>{
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,args:["--renderer-process-limit=1","--disable-background-networking"]});
  try{
    const page=await browser.newPage({viewport:{width:1440,height:900},hasTouch:true,serviceWorkers:"block"});
    page.setDefaultTimeout(9000);
    const errors=[],writes=[];
    let previews=0;
    page.on("pageerror",e=>errors.push(e.message));
    await page.addInitScript(()=>{
      window.EventSource=class extends window.EventSource{
        constructor(url,options){
          super(url,options);
          if(new URL(url,location.href).pathname==="/api/events")
            window.fixtureLock=()=>this.dispatchEvent(new MessageEvent("message",{data:"locked"}));
        }
      };
    });
    await page.route("**/*",route=>{
      const req=route.request(),url=new URL(req.url());
      if(url.origin!==base)return route.abort();
      const chat=url.pathname.match(/^\/api\/topics\/([^/]+)\/chat$/);
      if(chat){
        if(req.method()!=="GET"){writes.push(req.method());return route.abort();}
        return route.fulfill({json:[{id:"c".repeat(32),topic:chat[1],source:"workbench-user",sender:"用户",
          kind:"post",text:"合成文件",createdAt:new Date().toISOString(),receipts:[],attachments:[{key:"0",name:"试验.md"}]}]});
      }
      if(url.pathname.endsWith("/attachments/0")){
        previews++;
        return route.fulfill({json:{kind:"text",path:"试验.md",content:"已读合成附件"}});
      }
      return route.continue();
    });
    await page.goto(base);
    const input=page.locator("#group-chat-input");
    await input.fill("不要发送");
    const inspector=page.locator("#inspector-shell");
    const wide=inspector.getByRole("button",{name:"宽屏展开"});
    const close=inspector.getByRole("button",{name:"关闭右侧抽屉"});
    async function checkHeader(toggle){
      await toggle.waitFor();
      const bounds=await inspector.evaluate(shell=>{
        const header=shell.querySelector(".inspector-header").getBoundingClientRect();
        const content=shell.querySelector("#inspector-content").getBoundingClientRect();
        return {width:shell.clientWidth,height:header.height,overlap:header.bottom-content.top,
          overflow:document.documentElement.scrollWidth-innerWidth,drawer:shell.scrollWidth-shell.clientWidth};
      });
      assert.ok(bounds.overlap<=0 && bounds.overflow<=0 && bounds.drawer<=0,JSON.stringify(bounds));
      for(const button of [toggle,close]){
        const hits=await button.evaluate(b=>{
          const rect=b.getBoundingClientRect();
          const header=b.closest(".inspector-header").getBoundingClientRect();
          return rect.height>0 && rect.width>0 && rect.top>=header.top && rect.bottom<=header.bottom &&
            [.25,.5,.75].every(dy=>b.contains(document.elementFromPoint(rect.x+rect.width/2,rect.y+rect.height*dy)));
        });
        assert.ok(hits,await button.getAttribute("aria-label")+" 遮挡");
      }
      return bounds;
    }
    // Start at the original narrow default. Restoring from wide persists a different ratio.
    for(const width of [1040,1440,390])for(const theme of ["light","dark"]){
      await page.setViewportSize({width,height:width===390?844:900});
      await page.emulateMedia({colorScheme:theme});
      await page.locator('html[data-theme="'+theme+'"]').waitFor({state:"attached"});
      const press=button=>width===390?button.tap():button.click();
      const open=page.locator('[data-voice-view="collab"]:visible').first();
      await open.click();
      const dialog=page.locator("#group-collaboration-dialog:modal");
      await dialog.waitFor();
      await page.keyboard.press("Escape");
      await dialog.waitFor({state:"hidden"});
      const name=width+"-"+theme;
      const attachment=page.locator(".chat-attachments").getByText("试验.md",{exact:true}).first();
      const before=previews;
      await press(attachment);
      await inspector.getByText("已读合成附件",{exact:true}).waitFor();
      const bounds=await checkHeader(wide);
      if(width===1040)assert.ok(bounds.height>36,"exercise a wrapped attachment header");
      if(out)await page.screenshot({path:path.join(out,name+"-preview.png")});
      // Close the unmodified attachment view first, without navigating back or toggling width.
      await press(close);
      await inspector.waitFor({state:"hidden"});
      assert.equal(previews,before+1);
      assert.equal(await input.inputValue(),"不要发送");
      if(theme==="dark"){
        await press(attachment);
        await inspector.getByText("已读合成附件",{exact:true}).waitFor();
        await press(wide);
        const standard=inspector.getByRole("button",{name:"标准宽度"});
        await checkHeader(standard);
        if(out)await page.screenshot({path:path.join(out,name+"-wide.png")});
        await press(standard);
        await checkHeader(wide);
        await press(close);
        await inspector.waitFor({state:"hidden"});
        assert.equal(previews,before+2);
      }
      if(width===390){
        const nav=page.getByRole("navigation",{name:"手机工作区"});
        for(const label of ["小组","群聊"]){
          await press(nav.getByRole("button",{name:label,exact:true}));
          await nav.getByRole("button",{name:label,exact:true,pressed:true}).waitFor();
        }
        await input.waitFor();
      }
      assert.equal(await input.inputValue(),"不要发送");
      assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth-innerWidth),0);
      console.log("PASS",name,bounds,"modal, original close, draft retained",theme==="dark"?"wide toggle":"",width===390?"mobile navigation":"");
    }
    await page.evaluate(()=>window.fixtureLock());
    await page.locator(".privacy-screen").waitFor();
    assert.equal(await input.count(),0);
    assert.deepEqual(writes,[]);
    assert.deepEqual(errors,[]);
    console.log("PASS privacy unmount, no send or page error");
  }finally{await browser.close();}
})().catch(error=>{console.error(error);process.exitCode=1;});
