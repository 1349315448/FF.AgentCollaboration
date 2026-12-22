const assert = require("node:assert/strict");
const path = require("node:path");
const {chromium} = require("playwright");
const [base,topic,question,dismiss,plain,width,shots] = process.argv.slice(2);
const mobile = Number(width)<600;

async function verify(){
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH||undefined});
  const page=await browser.newPage({viewport:{width:+width,height:mobile?844:900},hasTouch:mobile});
  page.setDefaultTimeout(32000);
  const errors=[], sent=[], decisions=[];
  page.on("pageerror",e=>errors.push(e.message));
  page.on("request",req=>{
    if(req.url().endsWith("/decide"))decisions.push(req.postDataJSON());
  });
  const shot=name=>page.screenshot({path:path.join(shots,width+"-"+name+".png")});
  try{
    await page.addInitScript(id=>localStorage.setItem("lx.agent.workbench.layout."+id,JSON.stringify({workspaceMode:"chat"})),topic);
    await page.route("**/api/topics/"+topic+"/chat",route=>{
      if(route.request().method()!=="POST")return route.continue();
      sent.push(route.request().postDataJSON());
      if(sent.length===1)return route.fulfill({status:503,json:{error:"暂时无法发送"}});
      return route.continue();
    });
    await page.goto(base);
    const click=node=>mobile?node.tap():node.click();
    const row=id=>page.locator('[data-message="'+id+'"]');
    const custom=row(question).getByRole("button",{name:"自定义回复",exact:true});
    const input=page.locator("#group-chat-input");
    await custom.waitFor();
    assert.equal(await row(plain).getByText("自定义回复").count(),0);
    await input.fill("保留草稿，按上月核对");
    await click(custom);
    await page.waitForFunction(()=>document.activeElement===document.querySelector("#group-chat-input"));
    const quote=page.locator(".chat-followup-bar").filter({hasText:question.slice(0,8)});
    await quote.waitFor();
    assert.match(await input.inputValue(),/保留草稿.*@方案助手/);
    assert.equal(sent.length+decisions.length,0);
    await shot("editor");
    await click(page.getByRole("button",{name:"取消引用回复"}));
    await quote.waitFor({state:"hidden"});
    await click(custom);
    assert.equal((await input.inputValue()).match(/@方案助手/g).length,1);
    if(mobile){
      await input.press("Enter");
      await page.getByText("暂时无法发送",{exact:true}).waitFor();
      assert.ok(await quote.isVisible() && await custom.isVisible());
      assert.match(await input.inputValue(),/保留草稿/);
      await input.press("Enter");
      await row(question).getByText("已回复",{exact:true}).waitFor();
      assert.equal(sent.length,2);
      assert.equal(sent[0].requestId,sent[1].requestId);
      assert.equal(sent[1].replyTo,question);
      assert.equal(sent[1].answerChoice,true);
      assert.equal(await input.inputValue(),"");
      await page.locator(".chat-quote").filter({hasText:question.slice(0,8)}).waitFor();
      await click(page.getByRole("button",{name:"群概览",exact:true}));
    }
    const sidebar=page.locator(".chat-activity");
    const close=sidebar.getByRole("button",{name:"关闭问题：已取消的需求"});
    await close.waitFor();
    assert.equal(await sidebar.locator(".chat-close-question").count(),mobile?1:2);
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
    await shot("overview");
    if(mobile){
      await click(close);
      await close.waitFor({state:"detached"});
      assert.deepEqual(decisions,[{decision:"close"}]);
      await click(page.getByRole("button",{name:"关闭群概览",exact:true}));
      await row(dismiss).getByText("已关闭",{exact:true}).waitFor();
      await shot("result");
    }
    assert.deepEqual(errors,[]);
    console.log("PASS",width,"choice reply focus, exact reference, preserve draft, scoped close",mobile?"and send/retry/resolve":"");
  } catch(e) {
    await shot("failed");
    throw e;
  } finally {await browser.close();}
}
verify().catch(err=>{console.error(err);process.exitCode=1;});
