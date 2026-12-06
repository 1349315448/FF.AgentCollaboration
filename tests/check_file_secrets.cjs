const assert=require("node:assert/strict");
const path=require("node:path");
const {chromium}=require("playwright");

const [base,output]=process.argv.slice(2);
const file=(name,text)=>({name,mimeType:"application/octet-stream",buffer:Buffer.from(text)});
const button=(root,name)=>root.getByRole("button",{name,exact:true});

async function check() {
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,headless:true,args:["--disable-gpu"]});
  try {
    for(const [width,height] of [[1280,800],[390,844],[375,667]]) {
      const page=await browser.newPage({viewport:{width,height},hasTouch:width<600});
      await page.route(/\/api\/quota\//,route=>route.fulfill({json:{supported:false}}));
      await page.goto(base);
      await page.locator("#connection[data-state=online]").waitFor();
      const mobile=page.locator(".mobile-navigation");
      if(width===390) {
        await button(mobile,"群聊").click();
        const card=page.getByLabel("创建文件密钥",{exact:true});
        const field=card.getByLabel("选择密钥文件");
        await field.setInputFiles(file("手机凭据.json","example-file-secret-card-41"));
        await card.getByText(/手机凭据\.json · \d+ B/).waitFor();
        await page.screenshot({path:path.join(output,"390x844-文件密钥卡.png")});
        await button(card,"保存密钥").click();
        await card.getByText("已保存",{exact:true}).waitFor();
        assert.equal(await field.count(),0);
        assert.ok(!(await card.innerText()).includes("example-file-secret-card-41"));
      } else {
        if(width<600) await button(mobile,"设置").click();
        else await page.locator("#open-settings").click();
        await page.getByRole("button",{name:/密钥管理/}).click();
        const vault=page.locator(".secret-settings:visible");
        await button(vault,"新增密钥").click();
        const form=vault.locator("form");
        await form.getByLabel("名称",{exact:true}).fill("PICK_"+width);
        await form.getByRole("radio",{name:"文件"}).check();
        const field=form.getByLabel("选择密钥文件");
        await field.setInputFiles(file("空文件.pem",""));
        await form.getByText("请选择非空文件",{exact:true}).waitFor();
        assert.equal(await field.evaluate(input=>input.checkValidity()),false);
        await field.setInputFiles(file("工作台凭据.pem","ui-file-fixture"));
        await form.getByText(/工作台凭据\.pem · \d+ B/).waitFor();
        await page.screenshot({path:path.join(output,width+"x"+height+"-文件密钥设置.png")});
        await button(form,"保存密钥").click();
        await form.waitFor({state:"detached"});
        await vault.getByText("PICK_"+width,{exact:true}).waitFor();
      }
      assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
      await page.close();
      console.log("PASS file secret UI",width,height);
    }
  } finally {await browser.close();}
}

check().catch(error=>{console.error(error);process.exitCode=1;});
