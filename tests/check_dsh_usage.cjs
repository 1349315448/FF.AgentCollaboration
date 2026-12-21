const {chromium}=require("playwright");
const assert=require("node:assert/strict");
const [base,id,out]=process.argv.slice(2);
const path=require("node:path");
(async()=>{
  const browser=await chromium.launch({channel:"msedge",args:["--disable-gpu"]});
  try {
    for(const [width,height] of [[1440,900],[390,844]]){
      const page=await browser.newPage({viewport:{width,height},hasTouch:width<600});
      page.setDefaultTimeout(30000);
      const errors=[];
      page.on("pageerror",e=>errors.push(e.message));
      await page.route(url=>url.pathname==="/api/state",async r=>{
        const response=await r.fetch(),state=await response.json();
        const view=state.windows.find(v=>v.agent.id===id);
        Object.assign(view,{terminal:"dsh-fixture",activity:"idle",inputReady:true,effectiveTerminalMode:"platform",
          nativeInbox:true,platformStatus:{toolCount:0,used:2400,size:20000}});
        view.agent.online=true;
        await r.fulfill({response,json:state});
      });
      await page.route("**/api/quota/**",r=>r.fulfill({json:{supported:false}}));
      await page.route("**/api/windows/*/platform-transcript*",r=>r.fulfill({status:200,json:[]}));
      await page.goto(base,{waitUntil:"domcontentloaded"});
      await page.locator("#connection[data-state=online]").waitFor();
      if(width<600) {
        await page.locator(".mobile-navigation").getByRole("button",{name:"成员与终端"}).click();
        const member=page.locator('[data-mobile-agent="'+id+'"] .mobile-agent-open');
        if(await member.isVisible()) await member.click();
      }
      else await page.locator('[data-mode="tiles"]').first().click();
      const meter=page.locator(".dsh-meter:visible").first();
      try {
        await meter.waitFor();
        await meter.filter({hasText:"命中 71.4%"}).click();
        const report=page.locator(".dsh-report[open]");
        await report.getByText("本会话今日").waitFor();
        assert(await report.locator(".dsh-scroll").evaluate(el=>el.scrollWidth<=el.clientWidth+1));
        assert.equal(await report.locator(".dsh-bars div").count(),6);
        await page.screenshot({path:path.join(out,width+"-report.png")});
        await report.getByText("关闭",{exact:true}).click();
        await page.route("**/api/windows/*/dsh-usage",async r=>{
          const response=await r.fetch(),data=await response.json();
          data.session.known=false; data.session.partial=true;
          data.turn.hits=90;data.turn.input=100;
          await r.fulfill({response,json:data});
        });
        await meter.click();
        await page.getByText("本轮 90.0%",{exact:true}).first().waitFor({state:"attached"});
        assert.match(await meter.getAttribute("title"),/本会话缺少/);
        await report.getByText(/明细不完整/).first().waitFor();
        await report.getByText("关闭",{exact:true}).click();
        assert.deepEqual(errors,[]);
        console.log("PASS Edge",width);
      }finally{await page.screenshot({path:path.join(out,width+"-status.png")});}
      await page.close();
    }
  }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
