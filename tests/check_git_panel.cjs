const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const {execFileSync} = require("node:child_process");
const {chromium} = require("playwright");

const [base,,root] = process.argv.slice(2);
const project=path.join(root,"one");
function git(...args) { return execFileSync("git",["-C",project,...args],{encoding:"utf8"}); }
(async()=>{
  git("init","--initial-branch=main");
  git("config","core.autocrlf","false");
  git("config","user.name","Fixture");
  git("config","user.email","fixture@example.invalid");
  fs.appendFileSync(path.join(project,".git","info","exclude"),"\nterminal-*.txt\n");
  fs.writeFileSync(path.join(project,"App.cs"),"before\n");
  fs.writeFileSync(path.join(project,"Removed.cs"),"removed line\n");
  git("add","App.cs","Removed.cs");
  git("commit","-m","Baseline");
  fs.writeFileSync(path.join(project,"App.cs"),"after\n");
  fs.unlinkSync(path.join(project,"Removed.cs"));
  fs.writeFileSync(path.join(project,"New.cs"),"new line\n");
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
  try {
    const page=await browser.newPage({viewport:{width:1530,height:940}});
    page.setDefaultTimeout(14000);
    const errors=[];page.on("pageerror",e=>errors.push(String(e)));
    let statusRequests=0;
    page.on("request",r=>{if(new URL(r.url()).pathname==="/api/git/status")statusRequests++;});
    const post=async(route,data)=>{
      const res=await page.request.post(base+"/api"+route,{data});assert(res.ok(),await res.text());return res.json();
    };
    assert((await page.request.put(base+"/api/project",{data:{path:project}})).ok());
    const topic=await post("/topics",{name:"Git 审阅",project});
    const agent=await post("/windows",{topic:topic.id,name:"终端",engine:"codex",newSession:true});
    await page.goto(base);
    const composer=page.getByRole("group",{name:"消息工具"});
    await composer.getByRole("button",{name:"发送",exact:true}).waitFor();
    assert(await composer.getByRole("button",{name:"发送",exact:true}).isDisabled());
    assert((await composer.getByRole("button",{name:"发送",exact:true}).boundingBox()).height<=28);
    await composer.getByRole("button",{name:"表情",exact:true}).click();
    await page.getByRole("button",{name:"👍",exact:true}).click();
    assert.equal(await page.getByRole("textbox",{name:"群聊消息"}).inputValue(),"👍");
    await page.getByRole("textbox",{name:"群聊消息"}).fill("");
    await page.locator(".workbench-menu summary").filter({hasText:"查看"}).click();
    await page.locator('#workspace-mode-switch [data-mode="code"]').click();
    await page.locator("#inspector-tab-changes").click();
    assert.equal(await page.locator("#workspace-stage").getAttribute("data-mode"),"code");
    const rail=page.getByRole("region",{name:"Git 变更列表"}), diff=page.locator(".diff-viewer");
    const unstaged=rail.getByRole("region",{name:"未暂存"});
    const divider=page.getByRole("separator",{name:"Git 变更列表宽度"});
    const width=async()=> (await rail.boundingBox()).width;
    await divider.waitFor();
    const initialWidth=await width();
    assert(initialWidth>212);
    const bar=await divider.boundingBox();
    await page.mouse.move(bar.x+2,bar.y+25);
    await page.mouse.down();
    await page.mouse.move(bar.x-45,bar.y+25,{steps:4});
    await page.mouse.up();
    await page.waitForFunction(initial=>document.querySelector(".git-rail").clientWidth<initial-20,initialWidth);
    const resized=await width();
    await page.locator("#inspector-tab-docs").click();
    for(const kind of ["Skills","MCP"]) {
      await page.getByRole("group",{name:"协作文档来源"}).getByRole("button",{name:kind,exact:true}).click();
      const dialog=page.getByRole("dialog",{name:"MCP 与 Skills 管理"});
      await dialog.getByRole("button",{name:kind+" 管理",exact:true,pressed:true}).waitFor();
      await dialog.getByRole("button",{name:"关闭管理面板"}).click();
    }
    await page.locator("#inspector-tab-changes").click();
    await divider.waitFor();
    assert(Math.abs(await width()-resized)<2);
    assert(await rail.getByRole("button",{name:"提交",exact:true}).isDisabled());
    await rail.getByText("先全部暂存，或点文件旁的「+」单独暂存。",{exact:true}).waitFor();
    const marks=[["added","+"],["modified","M"],["deleted","−"]];
    await page.locator("#inspector-tab-files").click();
    const tree=page.getByRole("navigation",{name:"项目文件"});
    await tree.getByRole("button",{name:"App.cs",exact:true}).waitFor();
    await tree.getByRole("button",{name:"New.cs",exact:true}).waitFor();
    assert.equal(await tree.locator("[data-git-kind], .git-file-mark").count(),0);
    assert.equal(await tree.getByRole("button",{name:/Removed.cs/}).count(),0);
    await tree.getByRole("searchbox").fill("App");
    await tree.getByRole("button",{name:"App.cs",exact:true}).waitFor();
    assert.equal(await tree.locator("[data-git-kind], .git-file-mark").count(),0);
    await tree.getByRole("searchbox").fill("Removed");
    await tree.getByRole("status").filter({hasText:"没有匹配文件"}).waitFor();
    assert.equal(await tree.getByRole("button",{name:/Removed.cs/}).count(),0);

    await page.locator("#inspector-tab-changes").click();
    const colors=new Set();
    for(const [kind,symbol] of marks) {
      const mark=rail.locator('[data-git-kind="'+kind+'"] .git-file-mark').first();
      await mark.waitFor();
      assert.equal(await mark.textContent(),symbol);
      colors.add(await mark.evaluate(el=>getComputedStyle(el).color));
    }
    assert.equal(colors.size,3);
    await unstaged.getByRole("button",{name:/Removed.cs/}).first().click();
    await diff.locator(".diff-line.deleted").filter({hasText:"-removed line"}).waitFor();
    fs.unlinkSync(path.join(project,"New.cs"));
    console.log("PASS file tree and search use real files while Git marks and deleted diff stay in Changes");
    await unstaged.getByRole("button",{name:/App.cs/}).first().click();
    await diff.locator(".diff-line.deleted").filter({hasText:"-before"}).waitFor();
    await diff.locator(".diff-line.added").filter({hasText:"+after"}).waitFor();
    assert.equal(await diff.locator(".diff-line.added span").nth(1).textContent(),"1");
    if(process.env.FF_GIT_SCREENSHOT)
      await page.locator("#workspace-stage").screenshot({path:process.env.FF_GIT_SCREENSHOT});
    await diff.getByRole("button",{name:"原文件"}).click();
    await diff.getByText("after",{exact:true}).waitFor();
    await unstaged.getByRole("button",{name:"放弃未暂存改动 App.cs"}).click();
    await page.locator('#confirm-action button[value="cancel"]').click();
    assert.equal(fs.readFileSync(path.join(project,"App.cs"),"utf8"),"after\n");
    await rail.getByRole("button",{name:"全部暂存",exact:true}).click();
    const staged=rail.getByRole("region",{name:"已暂存"});
    await staged.getByRole("button",{name:"取消暂存 App.cs"}).waitFor();
    await staged.getByRole("button",{name:"取消暂存 Removed.cs"}).waitFor();
    await staged.getByRole("button",{name:"取消全部暂存",exact:true}).click();
    await unstaged.getByRole("button",{name:"暂存 Removed.cs",exact:true}).waitFor();
    await rail.getByRole("button",{name:"全部暂存",exact:true}).click();
    await staged.getByRole("button",{name:"取消暂存 App.cs"}).waitFor();
    await rail.getByRole("textbox",{name:"提交说明"}).fill("Chromium 提交");
    await rail.getByRole("button",{name:"提交",exact:true}).click();
    await rail.getByText("工作区干净").waitFor();
    await page.locator("#inspector-tab-files").click();
    await tree.getByRole("searchbox").fill("Removed");
    assert.equal(await tree.getByRole("button",{name:/Removed.cs/}).count(),0);
    await page.locator("#inspector-tab-changes").click();
    await rail.getByRole("button",{name:"历史",exact:true}).click();
    await page.getByRole("region",{name:"最近提交"}).getByText("Chromium 提交").waitFor();
    const terminal=page.locator('.pane[data-window="'+agent.id+'"]');
    if (!await terminal.isVisible()) {
      await page.locator('[data-agent="'+agent.id+'"]:visible .member-name').first().click();
      await terminal.waitFor();
    }
    await page.waitForFunction(async id=>{
      const state=await (await fetch("/api/state")).json();
      return state.windows.some(window=>window.agent.id===id && window.inputReady);
    },agent.id,{polling:250});
    await terminal.locator(".xterm-helper-textarea").focus();
    await page.keyboard.press("Control+b");
    await page.locator('.pane[data-window="'+agent.id+'"][data-activity="working"]').waitFor();
    fs.writeFileSync(path.join(project,"App.cs"),"after automation\n");
    const requestsBefore=statusRequests;
    await page.keyboard.press("Control+u");
    await page.locator('.pane[data-window="'+agent.id+'"][data-activity="idle"]').waitFor();
    assert.equal(statusRequests,requestsBefore);
    await unstaged.getByRole("button",{name:/App.cs/}).first().waitFor();
    assert.equal(statusRequests,requestsBefore+1);
    await page.setViewportSize({width:390,height:825});
    assert(await page.locator(".git-workbench").evaluate(e=>e.getBoundingClientRect().width<=390));
    assert.deepEqual(errors,[]);
    console.log("PASS Chromium capsule, two-number Unified, original file, cancel discard, commit and history, 2-second completion refresh and mobile");
  } finally { await browser.close(); }
})().catch(e=>{console.error(e);process.exitCode=1;});
