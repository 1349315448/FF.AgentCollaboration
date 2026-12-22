const assert = require("node:assert/strict");
const fs = require("node:fs");
const { chromium } = require("playwright");

async function verify() {
  const [base, id, capture] = process.argv.slice(2);
  const entries = JSON.parse(fs.readFileSync(capture, "utf8"));
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    for (const viewport of [{ width: 1280, height: 800 }, { width: 390, height: 844 }]) {
      const page = await browser.newPage({ viewport });
      page.setDefaultTimeout(35000);
      await page.route(url => url.pathname === "/api/state", async route => {
        const response = await route.fetch();
        const state = await response.json();
        const window = state.windows.find(view => view.agent.id === id);
        Object.assign(window, { activity: "idle", inputReady: true, effectiveTerminalMode: "platform", terminal: "controlled-browser-test" });
        window.agent.online = true;
        await route.fulfill({ response, json: state });
      });
      await page.routeWebSocket(/\/terminal(?:\?|$)/,socket=>socket.send(JSON.stringify({cols:90,rows:25,replayThrough:0})));
      await page.route("**/api/windows/" + id + "/platform-transcript/stream", route =>
        route.fulfill({contentType: "text/event-stream", body: "data: " +
          JSON.stringify({ revision: 1, firstId: entries[0].id, entries, reset: true }) + "\n\n"}));
      await page.addInitScript(()=>{
        const Source=window.EventSource;
        window.EventSource=class extends Source {
          constructor(url, options) {
            super(url, options);
            if (url.endsWith("/platform-transcript/stream")) window.errorFeed=this;
          }
        };
      });
      await page.goto(base, { waitUntil: "domcontentloaded" });
      if (viewport.width < 600) {
        await page.getByRole("navigation", {name: "手机工作区"}).getByRole("button", {name: "成员与终端", exact: true}).click();
        await page.locator('[data-mobile-agent="' + id + '"] .mobile-agent-open').click();
      } else {
        await page.getByRole("button", { name: "多窗口", exact: true }).click();
      }
      const pane = page.locator('[data-window="' + id + '"]:visible');
      const turn = pane.locator(".platform-turn").filter({hasText: "failure-after-ack"});
      const error = turn.locator(".platform-turn-error").filter({hasText: "本轮未完成"});
      await error.waitFor();
      assert.match(await error.textContent(), /429.*Provider cannot complete/s);
      assert.match(await error.textContent(), /\nAvailable again at 23:47 UTC\+8\. Choose another model\./);
      assert.equal(await error.locator("div").evaluate(element => getComputedStyle(element).whiteSpace), "pre-wrap");
      assert.equal(await turn.locator(".platform-answer").textContent(), "PARTIAL_OUTPUT");
      assert.doesNotMatch(await turn.textContent(), /fake-wire-secret|FOREIGN_TURN_ERROR/);
      const recovered = pane.locator(".platform-turn").filter({hasText: "retry-fixture"});
      assert.equal(await recovered.getByText("引擎重试提示", {exact: true}).count(), 1);
      assert.equal(await recovered.getByText("本轮未完成", {exact: true}).count(), 0);
      const prior=entries.find(e=>e.input?.text==="retry-fixture");
      const push=(rev,changes)=>page.evaluate(({rev,entry})=>{
        window.errorFeed.dispatchEvent(new MessageEvent("message",{data:JSON.stringify({
          revision:rev,firstId:1,reset:false,entries:[entry]
        })}));
      },{rev,entry:{...prior,inProgress:true,completedAtUtc:null,...changes}});
      const retry=recovered.locator(".platform-turn-error");
      await push(2,{noticesBeforeOutput:0,answer:"先前回答"});
      await retry.getByText("引擎正在重试").waitFor();
      await push(3,{tools:[{id:"read",name:"read",category:"read",target:"example",status:"running",input:"",output:""}]});
      await retry.getByText("引擎重试提示").waitFor();
      assert.ok(await retry.evaluate(node=>node.nextElementSibling.classList.contains("platform-steps")));
      await push(4,{answer:Array.from({length:80},(_,i)=>"resumed "+i).join("\n\n")});
      await recovered.getByText("resumed 79",{exact:true}).waitFor();
      await page.waitForFunction(()=>{
        const node=document.querySelector('.platform-turn-error[data-history]');
        return node && node.getBoundingClientRect().bottom<node.closest(".platform-transcript").getBoundingClientRect().top;
      });
      assert.equal(await recovered.getByText("引擎正在重试",{exact:true}).count(),0);
      await push(5,{notices:[...prior.notices,{text:"retry again",willRetry:true}]});
      await recovered.getByText("引擎正在重试",{exact:true}).waitFor();
      assert.equal(await retry.count(),2);
      await push(6,{inProgress:false});
      await recovered.getByText("Recovered response quoting HTTP 429",{exact:true}).waitFor();
      assert.equal(await recovered.getByText("引擎正在重试",{exact:true}).count(),0);
      console.log("PASS browser " + viewport.width + "px: readable original error, retained response and retry history");
      await page.close();
    }
  } finally {
    await browser.close();
  }
}

verify().catch(error => { console.error(error); process.exitCode = 1; });
