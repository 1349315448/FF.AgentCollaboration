const assert = require("node:assert/strict");
const { chromium } = require("playwright");
const [base,topicA,a,topicB,b] = process.argv.slice(2);

async function check() {
  const browser = await chromium.launch({executablePath:process.env.CHROME_PATH || undefined});
  try {
    const page = await browser.newPage({viewport:{width:1440,height:860}});
    const errors = [], failures = [];
    page.setDefaultTimeout(10000);
    page.on("pageerror",e=>errors.push(e.message));
    // Keep real projects, project switching, React rendering and xterm. No live CLI or account.
    await page.route("**/api/state*",async route=>{
      const response = await route.fetch();
      const state = await response.json();
      for (const v of state.windows) {
        v.agent.online=true;
        v.effectiveTerminalMode=v.agent.id===a ? "platform" : "native";
        v.activity="idle";
        v.terminal=v.agent.id;
      }
      await route.fulfill({response,json:state});
    });
    await page.routeWebSocket(/\/terminal(?:\?|$)/,socket=>{
      socket.send(JSON.stringify({cols:90,rows:25,replayThrough:1}));
      const data=Buffer.concat([Buffer.alloc(8),Buffer.from(Array.from({length:180},(_,n)=>"row "+n+"\r\n").join(""))]);
      data.writeBigInt64BE(1n);
      socket.send(data);
    });
    await page.addInitScript(({topicA,topicB})=>{
      for (const id of [topicA,topicB])
        localStorage.setItem("lx.agent.workbench.layout."+id,JSON.stringify({workspaceMode:"workstation"}));
      const Source=window.EventSource;
      window.EventSource=class {
        constructor(url,options) {
          if (!url.endsWith("/platform-transcript/stream")) return new Source(url,options);
          this.n=0;
          window.nextTurn=()=>this.onmessage?.({data:JSON.stringify({
            revision:++this.n,reset:true,firstId:1,entries:Array.from({length:40+this.n},(_,i)=>({
              id:i+1,kind:"turn",answer:"answer "+(i+1),thoughtMs:0,inProgress:false
            }))
          })});
          this.timer=setTimeout(window.nextTurn,120);
        }
        close(){clearTimeout(this.timer);}
      };
    },{topicA,topicB});
    const verify=(name,ok)=>{
      console.log(ok?"PASS":"FAIL",name);
      if(!ok) failures.push(name);
    };
    const open=async id=>{
      await page.locator('[data-workstation="'+id+'"] .desk-bubble-open').click();
      await page.locator('[data-window="'+id+'"]:visible .terminal-surface').waitFor();
    };
    const back=async ()=>{
      await page.keyboard.press("Alt+Escape");
      await page.locator("#workstation-overview:visible").waitFor();
    };
    const project=async (name,topic)=>{
      await page.locator("#project-switcher-trigger").click();
      await page.locator(".project-popover-choice").filter({hasText:name}).click();
      await page.waitForFunction(t=>window.selectedTopicId===t && !document.querySelector("#workspace-stage").inert,topic);
    };
    const scroll=page.locator('[data-window="'+a+'"] .platform-transcript');
    const readHistory=async ()=>{
      await scroll.evaluate(el=>el.scrollTop=0);
      await page.locator(".platform-bottom:visible").waitFor();
    };
    const atEnd=async ()=>scroll.evaluate(el=>el.clientHeight>0 && el.scrollHeight>el.clientHeight &&
      el.scrollHeight-el.scrollTop-el.clientHeight<3);
    const settle=()=>page.evaluate(async()=>{
      await Promise.all(document.getAnimations().filter(x=>x.id==="workbench-focus").map(x=>x.finished.catch(()=>{})));
      await new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve)));
    });
    await page.goto(base);
    await page.waitForFunction(()=>window.snapshot?.windows.length===2);
    await open(a);
    await scroll.getByText("answer 41",{exact:true}).waitFor();
    await settle();
    verify("initial transcript follows latest",await atEnd());
    await readHistory();
    await page.evaluate(()=>window.nextTurn());
    await scroll.getByText("answer 42",{exact:true}).waitFor();
    await page.evaluate(()=>window.refresh());
    await settle();
    verify("new turn and state refresh preserve active reading",await scroll.evaluate(el=>el.scrollTop<2));
    await back();
    await open(a);
    await settle();
    verify("reopen from office follows latest",await atEnd());
    await readHistory();
    await project("DeskB",topicB);
    await open(b);
    await page.waitForFunction(id=>window.panes.get(id).term.buffer.active.baseY>50,b);
    await page.evaluate(id=>window.panes.get(id).term.scrollToTop(),b);
    await settle();
    await page.evaluate(()=>window.refresh());
    verify("native history remains in place on state refresh",await page.evaluate(id=>
      window.panes.get(id).term.buffer.active.viewportY===0,b));
    await back();
    await open(b);
    await settle();
    verify("native pane follows latest on re-entry",await page.evaluate(id=>{
      const buf=window.panes.get(id).term.buffer.active;
      return buf.viewportY===buf.baseY && buf.baseY>0;
    },b));
    await page.evaluate(id=>window.panes.get(id).term.scrollToTop(),b);
    await project("DeskA",topicA);
    const focused=id=>page.evaluate(id=>window.layout.workstationFocusedId===id &&
      !!document.querySelector('[data-window="'+id+'"] .terminal-surface')?.offsetHeight,id);
    verify("project A restores its own terminal",await focused(a));
    if(!await focused(a)) await open(a);
    await settle();
    verify("restored transcript follows latest",await atEnd());
    await readHistory();
    const switcher=page.locator('[data-window="'+a+'"] .platform-view-switch');
    await switcher.getByRole("button",{name:"终端",exact:true}).click();
    await switcher.getByRole("button",{name:"对话",exact:true}).click();
    await settle();
    verify("return from terminal to conversation shows latest",await atEnd());
    await back();
    await project("DeskB",topicB);
    verify("project B restores its own terminal",await focused(b));
    await settle();
    verify("restored native terminal follows latest",await page.evaluate(id=>{
      const buf=window.panes.get(id).term.buffer.active;
      return buf.viewportY===buf.baseY && buf.baseY>0;
    },b));
    await project("DeskA",topicA);
    verify("explicit return to office persists",await page.locator("#workstation-overview").isVisible());
    await open(a);
    await page.getByRole("button",{name:"多窗口",exact:true}).click();
    await settle();
    await readHistory();
    await page.locator('[data-window="'+a+'"] .terminal-status').dblclick();
    await page.waitForFunction(id=>window.layout.focusedWindowId===id,a);
    await settle();
    verify("double click to focus follows latest",await atEnd());
    await page.setViewportSize({width:390,height:844});
    await project("DeskB",topicB);
    verify("phone project switch opens group chat",await page.locator("#group-chat").isVisible());
    assert.deepEqual(errors,[]);
    assert.deepEqual(failures,[]);
  } finally {await browser.close();}
}
check().catch(error=>{console.error(error);process.exitCode=1});
