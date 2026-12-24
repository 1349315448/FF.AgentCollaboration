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
        Object.assign(view,{terminal:"dsh-fixture",activity:"working",inputReady:true,effectiveTerminalMode:"platform",
          nativeInbox:true,platformStatus:{phase:"tool",toolCount:12,used:2400,size:20000}});
        view.agent.online=true;
        view.agent.sessionModel="deepseek-v4-flash";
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
        const policy=page.getByLabel("DSH 会话策略").first();
        await policy.waitFor();
        const quick=meter.locator("..");
        const checkLayout=async()=> {
          const bounds=await quick.evaluate(bar=>[bar,...bar.querySelectorAll(".dsh-quick select"),bar.querySelector(".dsh-meter")].map(node=>{
            const {x,y,width,height}=node.getBoundingClientRect();return {x,y,width,height};
          }));
          const [row,a,b,m]=bounds;
          console.log("layout",width,bounds);
          assert(a.y===b.y && a.x+a.width<=b.x && b.width>=80 && row.height<=64);
          if(row.width>=700) {
            const model=await quick.locator(".platform-config-trigger--model").boundingBox();
            assert(model && b.x+b.width<=m.x && m.x+m.width<=model.x && row.height<44);
          }
        };
        await checkLayout();
        await quick.screenshot({path:path.join(out,width+"-bar.png")});
        await policy.selectOption("keep");
        await page.waitForFunction(()=>document.querySelector(".dsh-quick select")?.value==="keep");
        await policy.selectOption("auto");
        await page.waitForFunction(()=>document.querySelector(".dsh-quick select")?.value==="auto");
        await page.getByLabel("DSH 步数提醒").first().selectOption("economy");
        await page.waitForFunction(()=>document.querySelectorAll(".dsh-quick select")[1]?.value==="economy");
        await meter.filter({hasText:"命中 71.4%"}).click();
        const report=page.locator(".dsh-report[open]");
        await report.getByText("本会话今日").waitFor();
        assert(await report.locator(".dsh-scroll").evaluate(el=>el.scrollWidth<=el.clientWidth+1));
        assert.equal(await report.locator(".dsh-bars div").count(),6);
        await report.getByText(/工具调用 2 次/).waitFor();
        await report.locator("select").selectOption("custom");
        await report.locator('input[type="number"]').fill("2");
        await report.getByRole("button",{name:"保存"}).click();
        await report.getByText(/已保存/).waitFor();
        await meter.locator(".dsh-alert").waitFor();
        await page.screenshot({path:path.join(out,width+"-report.png")});
        await report.getByText("关闭",{exact:true}).click();
        await page.route("**/api/windows/*/dsh-usage",async r=>{
          const response=await r.fetch(),data=await response.json();
          data.session.known=false; data.session.partial=true;
          data.turn.hits=90;data.turn.input=100;
          await r.fulfill({response,json:data});
        });
        await meter.click();
        await meter.filter({hasText:"本轮 90.0%"}).waitFor({state:"attached"});
        assert.match(await meter.getAttribute("title"),/本会话缺少/);
        await report.getByText(/明细不完整/).first().waitFor();
        await report.getByText("关闭",{exact:true}).click();
        const bar=meter.locator("..");
        await bar.locator(".platform-interrupt-btn").waitFor();
        const usage=bar.locator(".platform-status-usage");
        assert.equal(await usage.textContent(),"12.0%");
        for(const rate of ["90.0%","100.0%"]){
          const geometry=await bar.evaluate((el,rate)=>{
            el.style.width="263px";
            el.style.maxWidth="263px";
            const btn=el.querySelector(".dsh-meter");
            btn.lastChild.nodeValue="本轮 "+rate;
            const stop=el.querySelector(".platform-interrupt-btn").getBoundingClientRect();
            const meter=btn.getBoundingClientRect(), rect=el.getBoundingClientRect();
            return {width:rect.width,overflow:el.scrollWidth-el.clientWidth,
              visible:meter.right<=rect.right && stop.right<=meter.left && stop.width>0 && !!btn.querySelector(".dsh-alert")};
          },rate);
          assert(await usage.isHidden());
          assert(await bar.evaluate(el=>[...el.querySelectorAll(".dsh-quick select")].length===2 &&
            [...el.querySelectorAll(".dsh-quick select")].every(n=>n.clientWidth>0 && n.getBoundingClientRect().right<=el.getBoundingClientRect().right)));
          console.log(rate,geometry);
          assert(geometry.width<=264 && geometry.visible && geometry.overflow<=1);
        }
        await checkLayout();
        await bar.screenshot({path:path.join(out,width+"-narrow.png")});
        await bar.evaluate(el=>{el.style.width="";el.style.maxWidth="";});
        if(width===1440){
          await usage.waitFor();
          assert(await usage.evaluate(el=>el.getBoundingClientRect().left>=el.parentElement.getBoundingClientRect().left));
        }
        assert.deepEqual(errors,[]);
        console.log("PASS Edge",width);
      }finally{await page.screenshot({path:path.join(out,width+"-status.png")});}
      await page.close();
    }
  }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
