const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const {chromium} = require("playwright");
const [base,project,topicId] = process.argv.slice(2);
const accepted = path.join(project,"accepted.txt");
const received = () => fs.existsSync(accepted) ? fs.readFileSync(accepted,"utf8") : "";

(async () => {
  const browser = await chromium.launch({executablePath:process.env.CHROME_PATH});
  try {
    const page = await browser.newPage({viewport:{width:1600,height:960}});
    page.on("pageerror",error=>console.error(error.message));
    async function post(route,data) {
      const response = await page.request.post(base+"/api"+route,{data});
      assert(response.ok(),await response.text());
      return response.json();
    }
    const topic = {id:topicId};
    const agent = await post("/windows",{topic:topic.id,name:"Cursor",engine:"cursor",newSession:true});
    const view = async () => (await (await page.request.get(base+"/api/state")).json()).windows.find(w=>w.agent.id===agent.id);
    async function wait(label,predicate) {
      const end = Date.now()+18000;
      let state;
      do {
        state=await view();
        if (predicate(state)) return;
        await page.waitForTimeout(180);
      } while(Date.now()<end);
      throw Error(label+": "+JSON.stringify({ready:state.inputReady,activity:state.activity,inbox:state.inbox.map(i=>i.state)}));
    }
    const delivered = text => wait(text,v=>received().includes(text) && !v.inbox.length);
    async function key(value) {
      await page.evaluate(({id,value})=>new Promise((resolve,reject)=>{
        const socket=new WebSocket(location.origin.replace("http","ws")+"/api/windows/"+id+"/terminal");
        socket.onopen=()=>{socket.send(Uint8Array.of(value));setTimeout(()=>{socket.close();resolve();},120);};
        socket.onerror=reject;
      }),{id:agent.id,value});
    }
    await page.goto(base);
    if (process.argv.includes("--cursor-chat-receipt")) {
      await page.locator('.topic-tab[data-topic="'+topic.id+'"]').click();
      await page.getByRole("button",{name:"多窗口",exact:true}).click();
      assert((await page.request.put(base+"/api/windows/"+agent.id+"/auto-receive",{data:{enabled:true,mode:"immediate"}})).ok());
      await wait("Cursor is ready",v=>v.inputReady);
      for (const [control,activity] of [[2,"working"],[16,"waiting"]]) {
        await key(control);
        await wait("Cursor "+activity,v=>v.activity===activity);
        const text="cursor-follow-up-"+activity;
        await post("/topics/"+topic.id+"/chat",{text,targets:[agent.id]});
        const postRow=page.locator(".chat-message").filter({has:page.getByText(text,{exact:true})});
        await postRow.locator(".chat-receipt-count").filter({hasText:"排队中"}).waitFor({state:"attached"});
        assert(!received().includes(text));
        await key(21);
        await delivered(text);
        await postRow.locator(".chat-receipt-count").filter({hasText:"已接收"}).waitFor({state:"attached"});
        assert.equal(received().split(text).length-1,1);
      }
      console.log("PASS Cursor chat shows pending during work or approval, then received once after release");
      return;
    }
    await page.locator('.topic-choice[data-topic="'+topic.id+'"] .topic-label').click();
    async function verifyPicker(form,field) {
      await field.fill("#");
      const list=form.getByRole("listbox",{name:"引用成员"});
      assert.deepEqual(await list.locator(".chat-member-divider").allTextContents(),
        ["本组成员","回归协作组 · 成员"]);
      assert.deepEqual(await list.locator(".chat-member-project").allTextContents(),["project","other"]);
      assert.equal(await list.getByRole("option",{name:/运维-Codebuddy/}).locator(".chat-member-link").count(),1);
      assert.equal(await list.getByRole("option",{name:/Cursor/}).locator(".chat-member-link").count(),0);
      const more=form.getByRole("button",{name:"查看更多成员"});
      await more.waitFor();
      assert.equal(await list.getByRole("option").count(),16);
      assert.equal(await list.evaluate(el=>getComputedStyle(el).scrollbarWidth),"none");
      assert.match(await list.getByRole("option").first().innerText(),/Cursor/);
      await more.hover();
      const overlay=await more.evaluate(button=>{
        const list=button.parentElement.querySelector('[role="listbox"]').getBoundingClientRect();
        const icon=button.getBoundingClientRect();
        const style=getComputedStyle(button);
        const y=icon.top+icon.height/2;
        return {
          overList:icon.bottom<=list.bottom+1 && icon.top>=list.top &&
            Math.abs(icon.left+icon.width/2-list.left-list.width/2)<1,
          transparent:style.backgroundColor==="rgba(0, 0, 0, 0)" && style.borderTopWidth==="0px",
          sidesClickable:[icon.left-4,icon.right+4].every(x=>!!document.elementFromPoint(x,y)?.closest('[role="option"]'))
        };
      });
      assert.deepEqual(overlay,{overList:true,transparent:true,sidesClickable:true});
      await more.click();
      assert(await list.evaluate(el=>el.scrollTop>0));
      await field.press("ArrowUp");
      await more.waitFor({state:"hidden"});
      assert.equal(await list.getByRole("option").last().getAttribute("aria-selected"),"true");
      const last=list.getByRole("option").last();
      await last.click();
      assert.match(await field.inputValue(),/#回归协作组\/外组协作者/);
      await field.fill("#");
      await field.press("ArrowUp");
      await field.press("ArrowDown");
      await more.waitFor();
      await field.fill("#Cur");
      await more.waitFor({state:"hidden"});
      await field.press("Escape");
      await field.fill("");
    }
    const groupInput=page.locator("#group-chat-input");
    await groupInput.fill("@");
    const localMembers=page.getByRole("listbox",{name:"选择收件人"});
    await localMembers.getByRole("option").first().waitFor();
    assert.deepEqual(await localMembers.locator(".chat-member-divider").allTextContents(),
      ["本组成员","回归协作组 · 成员"]);
    await groupInput.fill("@运维-Codebuddy");
    await localMembers.getByRole("option",{name:/运维-Codebuddy/}).click();
    assert.match(await groupInput.inputValue(),/@运维-Codebuddy/);
    await groupInput.fill("@跨组成员");
    assert.deepEqual(await localMembers.locator(".chat-member-divider").allTextContents(),["回归协作组 · 成员"]);
    await groupInput.press("Escape");
    await verifyPicker(page.locator("#group-chat"),groupInput);
    await wait("ready",v=>v.inputReady);
    const branch=page.locator('.topic-choice[data-topic="'+topic.id+'"] .tree-arrow');
    if(await branch.getAttribute("aria-expanded")==="false") await branch.click();
    await page.locator('[data-agent="'+agent.id+'"] .member-name:visible').first().click();
    const composer=page.getByRole("form",{name:"Cursor 的 CLI 输入框"});
    const input=composer.getByRole("textbox");
    const height=()=>input.evaluate(el=>el.clientHeight);
    const single=await height();
    assert(single<=40,"idle editor should fit a single line");
    await input.fill("自动换行".repeat(100));
    assert(await height()>single,"wrapping should grow the editor");
    await input.fill("");
    assert.equal(await height(),single);
    await verifyPicker(composer,input);
    await composer.getByRole("button",{name:"表情",exact:true}).click();
    await composer.getByRole("button",{name:"👍",exact:true}).click();
    assert.equal(await input.inputValue(),"👍");
    await input.fill("@literal");
    assert.equal(await composer.getByRole("listbox").count(),0);
    await input.fill("#Cur");
    await composer.getByRole("option",{name:/#Cursor/}).click();
    assert.equal(await input.inputValue(),"#Cursor ");
    await input.fill("cursor-inline-approval Enter to confirm");
    const upload=composer.locator("input[type=file]");
    const png=Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/bS8AAAAASUVORK5CYII=","base64");
    await upload.setInputFiles({name:"photo.png",mimeType:"image/png",buffer:png});
    await composer.getByRole("button",{name:"预览 photo.png"}).click();
    assert(await composer.locator("dialog img").isVisible());
    await page.keyboard.press("Escape");
    await composer.getByRole("button",{name:"移除 photo.png"}).click();
    await upload.setInputFiles({name:"big.bin",mimeType:"application/octet-stream",buffer:Buffer.alloc(20*1024**2+1)});
    assert.match(await composer.getByRole("alert").innerText(),/20 MiB/);
    await upload.setInputFiles([{name:"photo.png",mimeType:"image/png",buffer:png},
      {name:"notes.txt",mimeType:"text/plain",buffer:Buffer.from("notes")}]);
    const [uploadResponse]=await Promise.all([
      page.waitForResponse(response=>response.request().method()==="POST" &&
        new URL(response.url()).pathname==="/api/windows/"+agent.id+"/messages"),
      composer.getByRole("button",{name:"发送给此终端"}).click()
    ]);
    assert(uploadResponse.ok(),"pane attachment POST returned "+uploadResponse.status()+": "+await uploadResponse.text());
    await delivered("cursor-inline-approval Enter to confirm");
    assert(received().includes("ATTACH_FILES:") && received().includes("photo.png") && received().includes("notes.txt"));
    const history=await (await page.request.get(base+"/api/topics/"+topic.id+"/chat")).json();
    assert(!JSON.stringify(history).includes("cursor-inline-approval"));
    const setting=await page.request.put(base+"/api/windows/"+agent.id+"/auto-receive",{data:{enabled:true,mode:"immediate"}});
    assert(setting.ok());
    const chat=text=>post("/topics/"+topic.id+"/chat",{text,targets:[agent.id]});
    await wait("idle before typing",v=>v.inputReady);
    const terminal=page.locator('.pane[data-window="'+agent.id+'"] .xterm-helper-textarea');
    await terminal.focus();
    await page.keyboard.type("draft",{delay:65});
    await chat("received-around-draft");
    await page.waitForTimeout(2600);
    await page.keyboard.type(" text",{delay:65});
    await page.waitForTimeout(3300);
    assert(!received().includes("received-around-draft"));
    await delivered("received-around-draft");
    await wait("restored draft",v=>!v.inputReady && v.activity==="idle");
    await terminal.focus();
    await page.keyboard.press("Enter");
    await wait("native draft submitted separately",()=>received().split(/\r?\n/).includes("draft text"));
    assert(!received().split(/\r?\n/).some(line=>line.includes("received-around-draft") && line.includes("draft text")));
    await key(16);
    await wait("approval",v=>v.activity==="waiting");
    await chat("hold-real-approval");
    await page.waitForTimeout(5200);
    assert(!received().includes("hold-real-approval"));
    await key(21);
    await delivered("hold-real-approval");
    await key(2);
    await wait("working",v=>v.activity==="working");
    await input.fill("hold-while-busy");
    await composer.getByRole("button",{name:"发送给此终端"}).click();
    const pendingRow=page.getByRole("list",{name:"当前终端的待发消息"}).getByRole("listitem").filter({hasText:"hold-while-busy"});
    await pendingRow.waitFor();
    assert.match(await pendingRow.innerText(),/待发送/);
    assert((await pendingRow.boundingBox()).y < (await input.boundingBox()).y);
    await page.reload();
    await page.getByRole("region",{name:"工位总览",exact:true}).getByRole("button",{name:/聚焦 @Cursor/}).click();
    await pendingRow.waitFor();
    await page.waitForTimeout(5200);
    assert(!received().includes("hold-while-busy"));
    await key(21);
    await delivered("hold-while-busy");
    await pendingRow.waitFor({state:"hidden"});
    for (const marker of ["cursor-inline-approval","hold-real-approval","hold-while-busy"])
      assert.equal(received().split(marker).length-1,1);
    console.log("PASS pane preview, 20 MiB rejection, references, private attachment send, Cursor approval text, real approval and busy hold/release");
  } finally { await browser.close(); }
})().catch(error=>{console.error(error);process.exitCode=1;});
