const assert=require("node:assert/strict");
const path=require("node:path");
const {chromium}=require("playwright");
const [base,topic,win,second,shots]=process.argv.slice(2);

async function verify(){
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH||undefined});
  try {
    const page=await browser.newPage({viewport:{width:1440,height:900}});
    page.setDefaultTimeout(16000);
    const errors=[], posts=[], panes=[], commands=[];
    page.on("pageerror",e=>errors.push(e.message));
    await page.addInitScript(t=>{
      localStorage.setItem("lx.agent.workbench.layout."+t,JSON.stringify({workspaceMode:"workstation"}));
    },topic);
    await page.route("**/api/state*",async route=>{
      const response=await route.fetch();
      const state=await response.json();
      for (const v of state.windows) {
        if (v.agent.id!==win && v.agent.id!==second) continue;
        v.agent.online=true;
        v.effectiveTerminalMode="platform";
        v.activity="idle";
        v.terminal=v.agent.id;
      }
      await route.fulfill({response,json:state});
    });
    await page.routeWebSocket(/\/terminal(?:\?|$)/,socket=>socket.send(JSON.stringify({cols:90,rows:23,replayThrough:0})));
    await page.route("**/platform-transcript/stream",route=>route.fulfill({contentType:"text/event-stream",
      body:'retry: 60000\ndata: {"revision":1,"firstId":1,"reset":true,"entries":[]}\n\n'}));
    await page.route("**/api/topics/"+topic+"/chat",route=>{
      if (route.request().method()!=="POST") return route.continue();
      posts.push(route.request().postDataJSON());
      return route.fulfill({json:{id:"fixture"}});
    });
    await page.route("**/api/windows/"+win+"/messages",route=>{
      panes.push(route.request().postDataBuffer().toString("utf8"));
      return route.fulfill({json:{}});
    });
    await page.route("**/api/windows/"+win+"/platform-control",route=>{
      commands.push(route.request().postDataJSON());
      return route.fulfill({json:{}});
    });
    const chat=page.locator("#group-chat-input");
    const skills=page.getByRole("listbox",{name:"项目技能",exact:true});
    const choose=async name=>{
      await chat.pressSequentially("@");
      await page.locator("#chat-recipients [role=option]").filter({hasText:name}).first().click();
    };
    const key="【项目技能：.agents/shared】";
    const shot=name=>page.screenshot({path:path.join(shots,name+".png")});
    await page.goto(base);
    await chat.waitFor();
    await choose("演示");
    await chat.pressSequentially("/sha");
    await skills.getByRole("option").nth(1).waitFor();
    assert.equal(await skills.getByRole("option").count(),2);
    await chat.press("ArrowLeft");
    await skills.waitFor({state:"hidden"});
    await chat.press("End");
    await chat.press("Backspace");
    await chat.pressSequentially("a");
    await skills.getByRole("option").nth(1).waitFor();
    await shot("group");
    await chat.press("ArrowDown");
    await chat.press("ArrowUp");
    await chat.press("Enter");
    assert.ok((await chat.inputValue()).includes(key));
    assert.equal(posts.length,0);
    await chat.pressSequentially("check");
    await chat.press("Enter");
    await page.waitForFunction(()=>!document.querySelector("#group-chat-input").value);
    assert.equal(posts.length,1);
    assert.deepEqual(posts[0].targets,[win]);
    assert.ok(posts[0].text.includes(key) && posts[0].text.includes("check") && !posts[0].text.includes("native-A"));
    console.log("PASS group skill by keyboard, same names, no auto-send, intact recipient and compact reference");
    await choose("演示");
    await choose("乙方");
    await chat.pressSequentially("/");
    await skills.getByText(/没有共同可用/).waitFor();
    await chat.press("Escape");
    await chat.fill("");
    await chat.fill("https://example.com/ui");
    assert.equal(await skills.count(),0);
    await chat.fill("");
    await page.locator('[data-workstation="'+win+'"] .desk-bubble-open').click();
    const pane=page.locator('[data-window="'+win+'"]');
    const editor=pane.locator(".pane-composer textarea");
    await editor.fill("/model");
    assert.equal(await skills.count(),0);
    await editor.fill("/approval ask");
    await editor.press("Enter");
    await page.waitForFunction(id=>!document.querySelector('[data-window="'+id+'"] .pane-composer textarea').value,win);
    assert.equal(commands[0]?.value,"/approval ask");
    await editor.fill("/man");
    await skills.getByRole("option").waitFor();
    await shot("pane");
    await page.keyboard.down("Enter");
    await page.keyboard.down("Enter");
    await page.keyboard.up("Enter");
    assert.equal(panes.length,0);
    assert.match(await editor.inputValue(),/【项目技能：project\/managed】/);
    await editor.press("Enter");
    await page.waitForFunction(id=>!document.querySelector('[data-window="'+id+'"] .pane-composer textarea').value,win);
    assert.ok(panes[0].includes("【项目技能：project/managed】") && !panes[0].includes("managed-body"));
    console.log("PASS multi-engine intersection, URL, platform commands and pane form payload");
    await page.setViewportSize({width:390,height:844});
    await page.getByRole("button",{name:"群聊",exact:true}).first().click();
    await chat.fill("请处理");
    await page.locator(".chat-composer").getByRole("button",{name:"引用项目技能"}).click();
    await page.getByRole("searchbox",{name:"搜索技能"}).fill("managed");
    await skills.getByRole("option").waitFor();
    await shot("phone");
    await skills.getByRole("option").click();
    assert.equal(await chat.inputValue(),"请处理 【项目技能：project/managed】 ");
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
    assert.deepEqual(errors,[]);
    console.log("PASS 390 mobile skill button, sheet search, draft and no overflow");
  } finally {await browser.close();}
}
verify().catch(e=>{console.error(e);process.exitCode=1;});
