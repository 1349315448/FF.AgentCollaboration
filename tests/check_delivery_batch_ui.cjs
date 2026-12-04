const assert=require("node:assert/strict");
const {chromium}=require("playwright");

async function main(){
  const [base,id,available,count]=process.argv.slice(2);
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
  try {
    const page=await browser.newPage({viewport:{width:390,height:844}});
    await page.route(url=>url.pathname==="/api/state",async route=>{
      const response=await route.fetch(),state=await response.json();
      const view=state.windows.find(window=>window.agent.id===id);
      // Supply an idle terminal without changing the server's queue eligibility.
      Object.assign(view,{activity:"idle",inputReady:true,effectiveTerminalMode:"platform"});
      view.agent.online=true;
      await route.fulfill({response,json:state});
    });
    await page.goto(base,{waitUntil:"domcontentloaded"});
    await page.getByRole("navigation",{name:"手机工作区"}).getByRole("button",{name:"成员与终端",exact:true}).click();
    await page.locator(`[data-mobile-agent="${id}"] .mobile-agent-open`).click();
    const queue=page.locator("#primary-panes .pane-send-queue");
    await queue.waitFor();
    const action=queue.getByRole("button",{name:"立即合并发送",exact:true});
    await action.waitFor({state:available==="true"?"visible":"hidden"});
    assert.equal(await queue.locator("li:not(.pane-batch-row)").count(),Number(count));
    console.log(`PASS manual merge button ${available==="true"?"shown":"hidden"} with ${count} original queue rows`);
  } finally {
    await browser.close();
  }
}

main().catch(error=>{console.error(error);process.exitCode=1;});
