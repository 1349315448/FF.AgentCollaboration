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
      const composer=chat.locator(".chat-composer");
      for(const original of originals) await item(original.id).getByRole("button",{name:"转发",exact:true}).waitFor();
      await item(card).getByRole("button",{name:"保存密钥"}).waitFor({state:"attached"});
      assert.equal(await item(card).getByRole("button",{name:"转发",exact:true}).count(),0);
      const picker=width<600 ? page.getByRole("dialog",{name:"选择收件人"}) : composer.locator(".chat-member-picker");
      for(const [index,original] of originals.entries()) {
        const note=index===0 ? "保留转发前的草稿" : "";
        await draft.fill(note);
        await item(original.id).getByRole("button",{name:"转发",exact:true}).click();
        await picker.waitFor();
        assert.equal(await draft.inputValue(),note);
        assert.ok(await picker.evaluate(panel=>{
          const rect=panel.getBoundingClientRect();
          return rect.left>=0&&rect.right<=innerWidth+1&&rect.top>=0&&rect.bottom<=innerHeight+1&&
            panel.scrollWidth<=panel.clientWidth+1&&document.documentElement.scrollWidth<=innerWidth;
        }),`overflow at ${width}x${height}`);
        if(index===2) await page.screenshot({path:path.join(output,`${width}x${height}-转发附件.png`)});
        await picker.getByRole("option",{name:/^@转发对象一/}).click();
        if(index===2) {
          await composer.getByRole("button",{name:"选择收件人",exact:true}).click();
          await picker.getByRole("option",{name:/^@转发对象二/}).click();
        }
        const [sent]=await Promise.all([
          page.waitForResponse(r=>r.request().method()==="POST"&&r.url().endsWith("/forward")),
          composer.getByRole("button",{name:"转发",exact:true}).click(),
        ]);
        assert.equal(sent.status(),200,await sent.text());
        const {id}=await sent.json();
        await item(id).getByText("已转发",{exact:true}).waitFor();
        const text=await item(id).locator(".chat-text").innerText();
        if(note) {
          assert.ok(text.includes(note));
          assert.ok(text.includes(original.text));
        } else assert.equal(text,original.text);
        assert.equal(await draft.inputValue(),"");
        if(index===2) {
          const download=await page.request.get(base+`/api/topics/${topic}/chat/${id}/attachments/0`);
          assert.equal(download.status(),200);
          assert.equal((await download.body()).toString("base64"),bytes);
          assert.equal(await item(id).locator(".chat-destination").innerText(),"→ @转发对象一、@转发对象二");
        }
      }
      if (width >= 600) {
        await page.locator("#open-settings").click();
        await page.locator("#settings-category-general").click();
      } else {
        await page.getByRole("navigation",{name:"手机工作区"}).getByRole("button",{name:"设置",exact:true}).click();
        await page.locator(".settings-index").getByRole("button",{name:/常规与外观/}).click();
      }
      const retry=page.getByRole("switch",{name:"失败后自动续办一次"});
      await retry.and(page.locator(":enabled")).waitFor();
      assert.equal(await retry.isChecked(),false);
      const [enabled]=await Promise.all([
        page.waitForResponse(r=>r.url().endsWith("/api/settings/failed-turn-retry")&&r.request().method()==="PUT"),
        retry.click()
      ]);
      assert.deepEqual(await enabled.json(),{enabled:true});
      await page.getByText("失败续办已开启",{exact:true}).waitFor();
      assert.equal(await retry.isChecked(),true);
      await retry.scrollIntoViewIfNeeded();
      const settings=page.locator(".settings-scroll:visible");
      assert.ok(await settings.evaluate(el=>el.scrollWidth<=el.clientWidth+1));
      assert.ok(await retry.evaluate(el=>el.getBoundingClientRect().right<=innerWidth));
      await page.screenshot({path:path.join(output,`${width}x${height}-失败续办设置.png`)});
      const [disabled]=await Promise.all([
        page.waitForResponse(r=>r.url().endsWith("/api/settings/failed-turn-retry")&&r.request().method()==="PUT"),
        retry.click()
      ]);
      assert.deepEqual(await disabled.json(),{enabled:false});
      await page.getByText("失败续办已关闭",{exact:true}).waitFor();
      assert.equal(await retry.isChecked(),false);
      assert.deepEqual(errors,[]);
      await page.close();
      console.log(`PASS ${width}x${height}: forwarding and retry switch load, enable, disable and layout`);
    }
  } finally {await browser.close();}
}

verify().catch(error=>{console.error(error);process.exitCode=1;});
