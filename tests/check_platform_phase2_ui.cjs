const assert=require("node:assert/strict");
const fs=require("node:fs");
const path=require("node:path");
const {chromium}=require("playwright");
const [base,id,,directory,database]=process.argv.slice(2);
const project=path.join(path.dirname(path.dirname(database)),"project");

async function verify() {
  fs.mkdirSync(directory,{recursive:true});
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH||undefined});
  const page=await browser.newPage({viewport:{width:1440,height:900}});
  page.setDefaultTimeout(18000);
  const route="/api/windows/"+id;
  const terminal=()=>page.evaluate(id=>window.panes.get(id).generation,id);
  const readTerminal=()=>page.evaluate(id=>{
    const buffer=window.panes.get(id).term.buffer.active;
    return Array.from({length:buffer.length},(_,i)=>buffer.getLine(i)?.translateToString(true)).join("\n");
  },id);
  const answers=()=>fs.readFileSync(path.join(project,"approval-phase2.fixture"),"utf8").trim().split(/\r?\n/).map(JSON.parse);
  const waitAnswer=async index=>{
    await expectEventually(()=>{try { return answers().length>index; } catch { return false; }});
    return answers()[index].result.outcome;
  };
  const expectEventually=async check=>{
    for(let n=0;n<120;n++){
      if(await check()) return;
      await new Promise(resolve=>setTimeout(resolve,75));
    }
    throw new Error("浏览器或夹具未出现预期状态");
  };
  const image=name=>page.screenshot({path:path.join(directory,name+".png")});
  try {
    await page.goto(base);
    await page.getByRole("button",{name:"多窗口",exact:true}).click();
    const pane=page.locator('[data-window="'+id+'"]:visible');
    await pane.getByRole("button",{name:"终端",exact:true}).click();
    const header=pane.locator(".platform-status-bar");
    const card=pane.getByRole("region",{name:"工具审批"});
    const composer=pane.locator(".pane-composer textarea");
    const queue=pane.locator(".pane-send-queue");
    const textbox=pane.locator(".xterm-helper-textarea");
    const send=async text=>{
      await composer.fill(text);
      const sent=page.waitForResponse(response=>response.url().endsWith(route+"/messages")&&response.request().method()==="POST");
      await composer.press("Enter");
      const response=await sent;
      assert.ok(response.ok(),await response.text());
      await composer.locator('xpath=self::*[not(@readonly)]').waitFor();
      return (await response.json()).id;
    };
    const press=async keys=>{await textbox.focus();for(const key of keys)await page.keyboard.press(key);};
    const waitPhase=phase=>header.locator(`xpath=self::*[@data-phase="${phase}"]`).waitFor();
    await expectEventually(async()=>/REPLAY_BODY/.test(await readTerminal()));
    assert.doesNotMatch(await readTerminal(),/HIDDEN_HINT|FROM_AGENT|这是工作台绑定的会话/);
    let decided=0;
    for(const theme of ["light","dark"]){
      await page.locator("#open-settings").click();
      await page.getByRole("dialog",{name:"工作台设置"}).getByLabel("主题模式").selectOption(theme);
      await page.waitForFunction(theme=>document.documentElement.dataset.theme===theme,theme);
      await page.keyboard.press("Escape");
      await waitPhase("idle");
      await send("phase2-approval");
      await card.waitFor();
      assert.match(await readTerminal(),/工具审批/);
      await image(theme+"-approval");
      const prompt=await page.evaluate(id=>window.panes.get(id).view.platformStatus.pendingApproval.id,id);
      const generation=await terminal();
      const [approvalRequest]=await Promise.all([
        page.waitForRequest(request=>request.url().endsWith(route+"/platform-control")),
        card.getByRole("button",{name:theme==="light"?"允许本次":"始终允许",exact:true}).click()
      ]);
      const uiHeaders={"X-FF-View":(await approvalRequest.allHeaders())["x-ff-view"]};
      await card.waitFor({state:"hidden"});
      assert.equal((await waitAnswer(decided++)).optionId,theme==="light"?"once":"always");
      const stale={terminal:generation,action:"permission",id:prompt,value:"n"};
      assert.equal((await page.request.post(base+route+"/platform-control",{data:stale})).status(),403);
      assert.equal((await page.request.post(base+route+"/platform-control",{data:stale,headers:uiHeaders})).status(),409);

      await waitPhase("idle");
      await send("phase2-approval explicit");
      await card.waitFor();
      assert.equal(await card.getByRole("button",{name:"始终允许",exact:true}).count(),0);
      await (theme==="light" ? press(["y","Enter"]) : card.getByRole("button",{name:"拒绝",exact:true}).click());
      await card.waitFor({state:"hidden"});
      const denied=await waitAnswer(decided++);
      if(theme==="light") assert.equal(denied.optionId,"once");
      else assert.equal(denied.outcome,"cancelled");

      await waitPhase("idle");
      await send(theme==="light"?"watchdog-first":"watchdog-stream");
      await waitPhase("stalled");
      assert.match(await header.textContent(),theme==="light"?/等待模型响应超时/:/模型输出已静默/);
      await header.getByRole("button",{name:"中断",exact:true}).waitFor();
      await image(theme+"-watchdog");
      await pane.locator("input[type=file]").setInputFiles({
        name:theme+"-draft.txt",mimeType:"text/plain",buffer:Buffer.from("draft fixture")
      });
      await send("queue first "+theme);
      await send("queue second "+theme);
      const first=queue.locator("li").filter({hasText:"queue first "+theme});
      const second=queue.locator("li").filter({hasText:"queue second "+theme});
      await first.getByText("排队中",{exact:true}).waitFor();
      await second.getByText("排队中（前有 1 条）").waitFor();
      const peerResponse=await page.request.post(base+"/api/agent/commands/send_to_agent",{
        data:{target:id,message:"peer pending "+theme,supersedePrevious:false},
        headers:{"X-FF-Window-Grant":process.env.FF_PHASE2_PEER_GRANT}
      });
      assert.ok(peerResponse.ok(),await peerResponse.text());
      const peerId=(await peerResponse.json()).id;
      const peer=queue.locator("li").filter({hasText:"peer pending "+theme});
      await peer.getByText("@协作设置测试",{exact:true}).waitFor();
      assert.equal(await queue.getByText("追加到本轮").count(),0,"ACP must remain queued");
      await image(theme+"-queue");
      await composer.fill("existing draft");
      await first.getByRole("button",{name:"撤回编辑",exact:true}).click();
      await first.waitFor({state:"hidden"});
      await expectEventually(async()=>await composer.inputValue()===`existing draft\nqueue first ${theme}`);
      assert.ok(await composer.evaluate(field=>field===document.activeElement));
      await pane.locator(".pane-attachments").getByText(theme+"-draft.txt",{exact:true}).waitFor();
      await pane.getByRole("button",{name:"移除 "+theme+"-draft.txt",exact:true}).click();
      await composer.fill("");
      await second.getByText("排队中",{exact:true}).waitFor();
      await second.getByRole("button",{name:"撤回",exact:true}).click();
      await second.waitFor({state:"hidden"});
      await peer.getByRole("button",{name:"撤回",exact:true}).click();
      await peer.waitFor({state:"hidden"});
      const cancelled=await page.request.get(base+"/api/messages/"+peerId);
      assert.equal((await cancelled.json()).state,"cancelled");
      assert.equal((await page.request.delete(base+route+"/messages/"+peerId,{headers:uiHeaders})).status(),409);

      const captured=(await readTerminal()).match(/REPLAY_QUESTION_12/g)?.length ?? 0;
      if(theme==="light") {
        await textbox.focus();
        await page.keyboard.type("draft preserved");
        await header.getByRole("button",{name:"重连会话",exact:true}).click();
      } else {
        await textbox.focus();
        await page.keyboard.type("/reconnect");
        await page.keyboard.press("Enter");
      }
      await expectEventually(async()=>((await readTerminal()).match(/已原位重连会话/g)??[]).length===(theme==="light"?1:2));
      await waitPhase("idle");
      if(theme==="light")
        await expectEventually(async()=>/^› draft preserved$/m.test((await readTerminal()).split("已原位重连会话").at(-1)));
      const output=await readTerminal();
      assert.match(output,/已原位重连会话/);
      assert.equal(output.match(/REPLAY_QUESTION_12/g)?.length ?? 0,captured);
      assert.equal(await terminal(),generation);
      if(theme==="light") {
        assert.doesNotMatch(output,/draft preserved[^\n]*✓/);
        await press(["Control+u"]);
      }
      const claimed=await send("priority-current-turn "+theme);
      await waitPhase("requesting");
      assert.equal((await page.request.delete(base+route+"/messages/"+claimed,{headers:uiHeaders})).status(),409);
      await send("priority-older "+theme);
      await send("priority-selected "+theme);
      const selection=queue.locator("li").filter({hasText:"priority-selected "+theme});
      const primary=queue.locator("li").filter({hasText:"priority-older "+theme});
      await primary.getByText("排队中",{exact:true}).waitFor();
      await selection.getByText("排队中（前有 1 条）").waitFor();
      await selection.getByRole("button",{name:"打断并立即发",exact:true}).click();
      await expectEventually(async()=>{
        const output=await readTerminal();
        return output.includes("› priority-selected "+theme) && output.includes("› priority-older "+theme);
      });
      const prioritized=await readTerminal();
      assert.ok(prioritized.indexOf("› priority-selected "+theme)<prioritized.indexOf("› priority-older "+theme));
      assert.doesNotMatch(prioritized,/附件 0/);
      assert.ok(fs.readFileSync(path.join(project,"interrupt-phase2.fixture"),"utf8").includes("cancelled"));
      await image(theme+"-message-echo");
      await waitPhase("idle");
      assert.equal((await (await page.request.get(base+"/api/messages/"+claimed)).json()).state,"delivered");
      await send("trace-display-fixture");
      await waitPhase("thinking");
      const chip=header.locator(".platform-status-usage");
      assert.equal(await chip.textContent(),"34.7%");
      assert.match(await chip.getAttribute("title"),/164.8k\/475k/);
      await image(theme+"-compact-context");
      await waitPhase("idle");
    }
    console.log("PASS Chromium light/dark approval, stale 409, both watchdog phases, same ConPTY reconnect, draft, queue and context");
  } finally { await browser.close(); }
}
verify().catch(error=>{console.error(error);process.exitCode=1;});
