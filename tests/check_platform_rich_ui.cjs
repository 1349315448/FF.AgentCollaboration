const assert=require("node:assert/strict");
const fs=require("node:fs");
const path=require("node:path");
const {chromium}=require("playwright");
const [base,id,native,directory,database]=process.argv.slice(2);
const project=path.join(path.dirname(path.dirname(database)),"project");
const release=path.join(project,"rich-reply.release");

async function verify(){
  fs.mkdirSync(directory,{recursive:true});
  fs.writeFileSync(path.join(project,"协作 示例.cs"),Array.from({length:80},(_,i)=>`// source line ${i+1}`).join("\n"));
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH||undefined});
  const context=await browser.newContext({viewport:{width:1440,height:900},permissions:["clipboard-read","clipboard-write"]});
  const page=await context.newPage();
  page.setDefaultTimeout(18000);
  const route="/api/windows/"+id;
  const shot=(theme,name)=>page.screenshot({path:path.join(directory,`${theme}-${name}.png`)});
  const pane=page.locator(`[data-window="${id}"]:visible`);
  const original=page.locator(`[data-window="${native}"]:visible`);
  const conversation=pane.getByRole("region",{name:"平台终端对话"});
  const scroll=conversation.locator(".platform-transcript");
  const viewButton=name=>pane.getByRole("button",{name,exact:true});
  const status=pane.locator(".platform-status-bar");
  const composer=pane.locator(".pane-composer textarea");
  const turn=name=>conversation.locator(".platform-turn").filter({hasText:name});
  const idle=()=>status.locator('xpath=self::*[@data-phase="idle"]').waitFor();
  const send=async (text,endpoint="/messages")=>{
    await composer.fill(text);
    const posted=page.waitForResponse(res=>res.url().endsWith(route+endpoint)&&res.request().method()==="POST");
    await composer.press("Enter");
    const response=await posted;
    assert.ok(response.ok(),await response.text());
    await composer.locator('xpath=self::*[not(@readonly)]').waitFor();
  };
  const rightAligned=async ()=>{
    const bounds=await status.evaluate(element=>{
      const right=element.querySelector(".platform-status-meta").getBoundingClientRect();
      const container=element.getBoundingClientRect();
      return {gap:container.right-right.right,width:container.width};
    });
    assert.ok(bounds.gap>=5 && bounds.gap<=14,bounds);
    return bounds.width;
  };
  try{
    await page.goto(base);
    await page.getByRole("button",{name:"多窗口",exact:true}).click();
    await conversation.getByText("以上为历史对话",{exact:true}).waitFor();
    await conversation.getByText("REPLAY_BODY",{exact:true}).waitFor();
    assert.doesNotMatch(await conversation.textContent(),/HIDDEN_HINT|FROM_AGENT|这是工作台绑定的会话/);
    assert.equal(await viewButton("对话").getAttribute("aria-pressed"),"true");
    const history=turn("REPLAY_QUESTION_12").getByRole("button",{expanded:false});
    await history.waitFor();
    assert.equal(await original.getByRole("group",{name:"平台终端视图"}).count(),0);
    await original.locator(".terminal-viewport").waitFor();
    const snapshot=await (await page.request.get(base+"/api/state")).json();
    assert.doesNotMatch(JSON.stringify(snapshot),/REPLAY_BODY|HISTORY_TRACE_THOUGHT/);
    const initial=await (await page.request.get(base+route+"/platform-transcript")).json();
    assert.ok(initial.entries.some(entry=>entry.input?.text==="REPLAY_BODY"));
    const nativeRead=await page.request.get(base+"/api/windows/"+native+"/platform-transcript");
    assert.equal(nativeRead.status(),409);
    const forbidden=await page.request.post(base+"/api/agent/platform-terminal/transcript",{data:initial});
    assert.equal(forbidden.status(),403);
    for(const theme of ["light","dark"]){
      await page.locator("#open-settings").click();
      await page.getByRole("dialog",{name:"工作台设置"}).getByLabel("主题模式").selectOption(theme);
      await page.waitForFunction(theme=>document.documentElement.dataset.theme===theme,theme);
      await page.keyboard.press("Escape");
      await idle();
      assert.equal(await status.locator("time").count(),0);
      const narrow=await rightAligned();
      await pane.locator(".terminal-status").dblclick();
      await page.waitForFunction(({id,narrow})=>document.querySelector(`[data-window="${id}"] .platform-status-bar`).clientWidth>narrow+80,{id,narrow});
      await rightAligned();
      await shot(theme,"wide-idle");

      fs.rmSync(release,{force:true});
      const text="rich-view-fixture "+theme;
      await send(text);
      const record=turn(text);
      await record.getByText("已读取/搜索 3 次",{exact:true}).waitFor();
      await record.getByText("fixture.cs",{exact:true}).waitFor();
      await record.getByText("dotnet build",{exact:true}).waitFor();
      await record.getByText("dotnet test",{exact:true}).waitFor();
      await record.getByText("@测试搭档",{exact:true}).waitFor();
      await record.locator('[data-status="failed"]').getByText(/失败/).waitFor();
      assert.match(await record.locator(".platform-thought").textContent(),/正在核对工具输出/);
      await rightAligned();
      await shot(theme,"live-steps");
      await pane.locator(".terminal-status").dblclick();
      await page.waitForFunction(({id,narrow})=>document.querySelector(`[data-window="${id}"] .platform-status-bar`).clientWidth<=narrow+45,{id,narrow});
      await status.getByText("34.7%",{exact:true}).waitFor();
      await status.locator("time").waitFor();
      assert.equal(await pane.locator(".terminal-status .work-duration").count(),0);
      assert.match(await pane.locator(".terminal-status").getAttribute("title"),/已工作.*\d{2}:\d{2}/);
      await rightAligned();
      await shot(theme,"narrow");
      await pane.locator(".terminal-status").dblclick();
      await page.waitForFunction(({id,narrow})=>document.querySelector(`[data-window="${id}"] .platform-status-bar`).clientWidth>narrow+80,{id,narrow});
      fs.writeFileSync(release,"allow response");

      await record.getByRole("heading",{name:"已完成变更"}).waitFor();
      await record.getByRole("button",{expanded:false,name:/思考.*失败/}).waitFor();
      await record.getByRole("table").waitFor();
      await record.locator(".hljs .hljs-keyword").first().waitFor();
      await record.getByRole("button",{name:"复制",exact:true}).click();
      await record.getByRole("button",{name:"已复制",exact:true}).waitFor();
      assert.match(await page.evaluate(()=>navigator.clipboard.readText()),/public static int Main/);
      const file=record.getByRole("button",{name:"协作 示例.cs:12",exact:true});
      await file.waitFor();
      assert.equal(await record.getByRole("link",{name:"官方文档"}).getAttribute("rel"),"noopener noreferrer");
      assert.equal(await record.locator("img,script").count(),0);
      assert.equal(await page.evaluate(()=>window.richInjected),undefined);
      await shot(theme,"markdown");

      const details=record.getByRole("button",{expanded:false,name:/思考.*失败/});
      await details.click();
      await record.getByText("fixture compiler failure",{exact:false}).waitFor();
      await record.getByText("已经确认入口。正在核对工具输出和本地文件链接。",{exact:true}).waitFor();
      await shot(theme,"expanded");
      await file.click();
      await page.locator(".file-caption").getByText("协作 示例.cs",{exact:true}).waitFor();
      await shot(theme,"file-preview");
      await page.getByRole("button",{name:"关闭右侧抽屉",exact:true}).click();

      await scroll.evaluate(node=>node.scrollTop=0);
      await conversation.getByRole("button",{name:/回到底部/}).waitFor();
      await idle();
      await send("/model "+(theme==="light"?"fixture-small":"fixture-large"),"/platform-control");
      await conversation.getByRole("button",{name:/回到底部/}).waitFor();
      assert.ok(await scroll.evaluate(node=>node.scrollTop<25));
      await conversation.getByRole("button",{name:/回到底部/}).click();
      await send("/reconnect","/platform-control");
      await conversation.getByText("已原位重连会话",{exact:true}).last().waitFor();
      await idle();
      await viewButton("终端").click();
      await pane.locator(".terminal-viewport").waitFor();
      const raw=pane.locator(".xterm-helper-textarea");
      await raw.focus();
      await page.keyboard.type("/trace");
      await page.keyboard.press("Enter");
      await page.waitForFunction(id=>{
        const term=window.panes.get(id).term;
        return Array.from({length:term.buffer.active.length},(_,i)=>term.buffer.active.getLine(i)?.translateToString(true))
          .some(line=>line.includes("执行详情"));
      },id);
      await shot(theme,"terminal");
      await viewButton("对话").click();
      await record.getByRole("heading",{name:"已完成变更"}).waitFor();
      assert.equal(await record.getByRole("button",{expanded:true,name:/思考.*失败/}).count(),1);
      assert.equal(await conversation.getByText("REPLAY_BODY",{exact:true}).count(),1);
      await pane.locator(".terminal-status").dblclick();
      await page.waitForFunction(({id,narrow})=>document.querySelector(`[data-window="${id}"] .platform-status-bar`).clientWidth<=narrow+45,{id,narrow});
    }
    fs.rmSync(release,{force:true});
    await send("rich-view-fixture sticky");
    const sticky=turn("rich-view-fixture sticky");
    await sticky.getByText("正在核对工具输出和本地文件链接",{exact:true}).waitFor();
    const clip=await (await page.request.get(base+route+"/platform-transcript")).json();
    assert.ok(clip.entries.find(entry=>entry.input?.text==="rich-view-fixture sticky").thought.length<=16000);
    await sticky.getByRole("button",{name:/查看全部/}).click();
    fs.writeFileSync(release,"allow response");
    await sticky.getByRole("heading",{name:"已完成变更"}).waitFor();
    await sticky.getByRole("button",{expanded:true,name:/思考.*失败/}).waitFor();
    await sticky.getByText("fixture compiler failure",{exact:false}).waitFor();
    console.log("PASS Chromium rich transcript: history, streams, categorized steps, Markdown, local file, copy, scroll, controls, narrow/wide and terminal switch in both themes");
  }finally{ await browser.close(); }
}
verify().catch(error=>{console.error(error);process.exitCode=1;});
