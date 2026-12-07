const assert=require("node:assert/strict");
const path=require("node:path");
const {chromium}=require("playwright");

const [base,output,payload]=process.argv.slice(2);
const {topic,originals,card,bytes}=JSON.parse(payload);

async function verify() {
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,headless:true,args:["--disable-gpu"]});
  try {
    for(const [width,height] of [[1280,800],[390,844],[375,667]]) {
      const page=await browser.newPage({viewport:{width,height},hasTouch:width<600});
      const errors=[];
      page.on("pageerror",error=>errors.push(error.message));
      await page.route(/\/api\/quota\//,route=>route.fulfill({json:{supported:false}}));
      await page.goto(base);
      const chat=page.locator("#group-chat");
      if(width<600) await page.locator(".mobile-navigation").getByRole("button",{name:"群聊",exact:true}).click();
      const item=id=>chat.locator('[data-message="'+id+'"]');
      const draft=chat.locator("textarea");
      await draft.fill("保留转发前的草稿");
      for(const original of originals) await item(original.id).getByRole("button",{name:"转发",exact:true}).waitFor();
      await item(card).getByRole("button",{name:"保存密钥"}).waitFor({state:"attached"});
      assert.equal(await item(card).getByRole("button",{name:"转发",exact:true}).count(),0);
      const opened=page.getByRole("dialog",{name:"转发消息"});
      for(const [index,original] of originals.entries()) {
        await item(original.id).getByRole("button",{name:"转发",exact:true}).click();
        await opened.waitFor();
        await opened.getByRole("checkbox",{name:"@转发对象一",exact:true}).check();
        if(index===2) await opened.getByRole("checkbox",{name:"@转发对象二",exact:true}).check();
        assert.ok(await opened.evaluate(dialog=>{
          const rect=dialog.getBoundingClientRect();
          return rect.left>=0&&rect.right<=innerWidth+1&&rect.top>=0&&rect.bottom<=innerHeight+1&&
            dialog.scrollWidth<=dialog.clientWidth+1&&document.documentElement.scrollWidth<=innerWidth;
        }),`overflow at ${width}x${height}`);
        if(index===2) await page.screenshot({path:path.join(output,`${width}x${height}-转发附件.png`)});
        const [sent]=await Promise.all([
          page.waitForResponse(r=>r.request().method()==="POST"&&r.url().endsWith("/forward")),
          opened.getByRole("button",{name:"直接转发",exact:true}).click(),
        ]);
        assert.equal(sent.status(),200,await sent.text());
        const {id}=await sent.json();
        await item(id).getByText("已转发",{exact:true}).waitFor();
        assert.equal(await item(id).locator(".chat-text").innerText(),original.text);
        assert.equal(await draft.inputValue(),"保留转发前的草稿");
        if(index===2) {
          const download=await page.request.get(base+`/api/topics/${topic}/chat/${id}/attachments/0`);
          assert.equal(download.status(),200);
          assert.equal((await download.body()).toString("base64"),bytes);
          assert.equal(await item(id).locator(".chat-destination").innerText(),"→ @转发对象一、@转发对象二");
        }
      }
      assert.deepEqual(errors,[]);
      await page.close();
      console.log(`PASS ${width}x${height}: three ordinary sources, confirmed recipients, draft kept, attachment bytes and no overflow`);
    }
  } finally {await browser.close();}
}

verify().catch(error=>{console.error(error);process.exitCode=1;});
