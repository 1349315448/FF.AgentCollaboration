const {chromium}=require("playwright");
const assert=require("node:assert/strict");
const fs=require("node:fs"),path=require("node:path");
const [base,topic,mode]=process.argv.slice(2);
const out=process.env.BATCH_SHOTS;

(async()=>{
  const browser=await chromium.launch({channel:"msedge",headless:true,args:["--disable-gpu"]});
  try {
    const desktop=mode==="all"||mode==="grants";
    const page=await browser.newPage({viewport:desktop?{width:1440,height:900}:{width:390,height:844}});
    page.setDefaultTimeout(60000);
    const replies=[],errors=[];
    page.on("pageerror",e=>errors.push(e.message));
    page.on("request",req=>{
      if(req.url().endsWith("/decide")) replies.push({url:req.url(),body:req.postDataJSON()});
    });
    const theme=mode==="all"||mode==="mixed"?"light":"dark";
    await page.addInitScript(({topic,theme})=>{
      localStorage.setItem("ff.workbench.theme",theme);
      localStorage.setItem("lx.agent.workbench.layout."+topic,JSON.stringify({workspaceMode:"chat"}));
    },{topic,theme});
    await page.goto(base,{waitUntil:"domcontentloaded"});
    const groups=page.locator('.chat-confirmation[aria-label="批量确认"]');
    const query=groups.filter({hasText:"database-tools / query"});
    const drawer=page.locator("#inspector-shell .confirmation-review");
    const click=(scope,name)=>scope.getByRole("button",{name,exact:true}).click();
    const capture=async name=>{
      assert.equal(await page.locator("html").getAttribute("data-theme"),theme);
      assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));
      assert.ok(await page.locator(".confirmation-batch,.confirmation-list").evaluateAll(nodes=>nodes.every(n=>n.scrollWidth<=n.clientWidth+2)));
      if(out) await page.screenshot({path:path.join(out,mode+"-"+theme+"-"+name+".png")});
    };
    const open=async group=>{
      await click(group,"抽屉复核");
      await drawer.waitFor();
      const ratio=await drawer.evaluate(el=>el.getBoundingClientRect().width/innerWidth);
      assert.ok(desktop?ratio>=.20&&ratio<=.91:ratio>.98,"width "+ratio);
      assert.equal(await drawer.getByRole("checkbox").count(),await group.getByRole("checkbox").count());
      await capture("drawer");
    };
    const finished=async()=>page.waitForFunction(()=>!document.querySelector('.chat-confirmation-heading [data-status="pending"],.chat-confirmation-heading [data-status="running"]'));
    if(mode==="all"){
      const ordinary=groups.filter({hasText:"同类验收"});
      await ordinary.waitFor();
      assert.equal(await groups.count(),2);
      await click(ordinary,"清空选择");
      assert.equal(await ordinary.locator("input:checked").count(),0);
      await click(ordinary,"全选当前项");
      assert.equal(await ordinary.locator("input:checked").count(),12);
      await click(ordinary,"确认选中 12 项");
      await page.waitForFunction(()=>[...document.querySelectorAll(".chat-confirmation-heading")]
        .filter(h=>h.textContent.includes("同类验收")&&h.querySelector("[data-status=completed]")).length===12);
      assert.equal(replies.length,12);
      assert.equal(await query.locator("input:checked").count(),16);
      assert.ok(await query.locator(".confirmation-list").evaluate(el=>el.clientHeight<=300&&el.scrollHeight>el.clientHeight));
      await query.scrollIntoViewIfNeeded();
      await capture("inline");
      await open(query);
      await drawer.getByRole("checkbox").last().uncheck();
      assert.equal(await query.locator("input:checked").count(),15);
      await click(drawer,"全选当前项");
      await click(drawer,"确认选中 16 项");
      await drawer.waitFor({state:"hidden"});
      await groups.waitFor({state:"hidden"});
      await finished();
      assert.equal(replies.length,28);
    }else if(mode==="mixed"){
      await query.waitFor();
      assert.equal(await groups.count(),1);
      assert.equal(await query.locator("input:checked").count(),3);
      assert.doesNotMatch(await query.innerText(),/execute_script|preview_script|始终允许/);
      await open(query);
      await drawer.getByRole("checkbox").nth(1).uncheck();
      await drawer.getByRole("checkbox").nth(2).uncheck();
      await click(drawer,"关闭复核");
      await click(query,"确认选中 1 项");
      await query.getByText(/已选 0\/2 项/).waitFor();
      await page.reload({waitUntil:"domcontentloaded"});
      await query.getByText(/已选 0\/2 项/).waitFor();
      const data=JSON.parse(fs.readFileSync(0,"utf8"));
      assert.equal(new URL(base).hostname,"127.0.0.1");
      const late=await fetch(base+"/api/agent/commands/call_plugin_tool",{method:"POST",
        headers:{"Content-Type":"application/json","X-FF-Window-Grant":data.grant},
        body:JSON.stringify({pluginId:"ff-database-tools",server:"database-tools",tool:"query",arguments:data.query})});
      assert.equal(late.status,200);
      await query.getByText("新到达",{exact:true}).waitFor();
      assert.equal(await query.locator("input:checked").count(),0);
      await query.scrollIntoViewIfNeeded();
      await capture("arrival");
      assert.equal(replies.length,1);
    }else if(mode==="grants"){
      const reads=groups.filter({hasText:"已核实只读"}),writes=groups.filter({hasText:"category_create"});
      await reads.waitFor();
      assert.equal(await groups.count(),2);
      assert.doesNotMatch(await writes.innerText(),/始终允许/);
      await capture("inline");
      await open(reads);
      await drawer.getByText("仅允许本次选中 2 项",{exact:true}).waitFor();
      await click(drawer,"允许并始终允许所选只读工具");
      await drawer.waitFor({state:"hidden"});
      await click(writes,"批量拒绝");
      await groups.waitFor({state:"hidden"});
      await finished();
      assert.deepEqual(replies.map(r=>r.body),[{decision:"confirm",remember:true},{decision:"confirm",remember:true},
        {decision:"reject"},{decision:"reject"}]);
    }else{
      const failed=page.locator(".chat-confirmation-heading [data-status=failed]");
      await query.waitFor();
      const before=await failed.count();
      await open(query);
      await click(drawer,"确认选中 3 项");
      await failed.nth(before).waitFor();
      await page.locator(".chat-confirmation-heading [data-status=pending]").first().waitFor();
      await page.locator(".confirmation-error").filter({hasText:"已完成 1 项，第 2 项失败已停止，剩余 1 项仍待确认"}).waitFor();
      await capture("failure");
      assert.equal(replies.length,2);
    }
    assert.equal(new Set(replies.map(r=>r.url)).size,replies.length);
    if(mode!=="grants")for(const r of replies)assert.deepEqual(r.body,{decision:"confirm"});
    assert.deepEqual(errors,[]);
    console.log("PASS Edge",mode,theme,replies.length,"distinct decisions");
  }finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1});
