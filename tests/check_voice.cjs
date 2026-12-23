const {chromium}=require('playwright');
const assert=require('node:assert/strict');
const [base,out]=process.argv.slice(2);
require('fs').mkdirSync(out,{recursive:true});
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
 try{
  for(const width of [390,1440])for(const colorScheme of ['light','dark']){
   const page=await browser.newPage({colorScheme,viewport:{width,height:width===390?844:900},hasTouch:width===390});
   page.setDefaultTimeout(12000);
   const errors=[];
   page.on('pageerror',e=>errors.push(e.message));
   let alert;
   await page.addInitScript(()=>{
    const original=AudioContext.prototype.createOscillator;
    window.toneCount=0;
    AudioContext.prototype.createOscillator=function(){window.toneCount++;return original.call(this);};
   });
   await page.route('**/*',async r=>{
    const u=new URL(r.request().url());
    if(u.origin!==base)return r.abort();
    if(alert && u.pathname==='/api/state'){
     const response=await r.fetch(),data=await response.json();
     return r.fulfill({json:{...data,alerts:[alert]}});
    }
    return r.continue();
   });
   await page.goto(base);
   await page.waitForSelector('#connection[data-state=online]');
   if(width===390){
    await page.locator('.mobile-navigation button').filter({hasText:'设置'}).click();
    await page.locator('.settings-index button').filter({hasText:'语音助手'}).click();
   }else{
    await page.click('#open-settings');
    await page.click('#settings-category-voice');
   }
   const root=page.locator('.voice-settings');
   await root.locator('input[type=password]').waitFor();
   assert.equal(await root.locator('input[type=password]').inputValue(),'');
   assert.ok((await root.innerText()).includes('····'));
   await root.getByLabel('试听待审批').click();
   const toggle=root.getByLabel('回复与完成',{exact:true});
   await toggle.check();
   assert.equal(await page.evaluate(()=>JSON.parse(localStorage.getItem('ff.notificationChime.v1')).reply),true);
   await toggle.uncheck();
   async function shot(name){
    await page.waitForTimeout(350);
    assert.equal(await page.evaluate(()=>document.documentElement.dataset.theme),colorScheme);
    assert.ok(await root.evaluate(el=>el.scrollWidth<=el.clientWidth+1&&document.documentElement.scrollWidth<=innerWidth));
    await page.screenshot({path:out+'/'+width+'-'+name+'-'+colorScheme+'.png'});
   }
   const auto=root.getByLabel('免点击自动发送（3 秒可撤回）');
   assert.equal(await auto.isChecked(),false);
   assert.equal(await root.getByText("默认模式").count(),0);
   await auto.check();
   assert.equal(await page.evaluate(()=>localStorage.getItem("ff.voiceAutoSend.v1")),"true");
   await shot('settings');
   await auto.uncheck();
   const voice=root.getByLabel("回复音色");
   const model=root.getByLabel("模型 ID");
   const provider=root.getByRole("combobox",{name:/服务商/});
   const options=()=>voice.locator("option").evaluateAll(nodes=>nodes.map(o=>o.value));
   assert.equal(await provider.inputValue(),"qwen");
   assert.equal((await options()).length,57);
   assert(!(await options()).includes("Cherry"));
   await voice.selectOption("Kiki");
   await model.fill("qwen3-omni-flash-realtime-2025-09-15");
   assert.equal(await voice.inputValue(),"");
   assert((await options()).includes("Cherry"));
   await voice.selectOption("Cherry");
   await model.fill("unknown-model");
   assert(await voice.isDisabled());
   assert.deepEqual(await options(),[""]);
   await model.fill("qwen3.5-omni-flash-realtime");
   await voice.selectOption("Theo Calm");
   await voice.evaluate(el=>el.scrollIntoView({block:"center"}));
   await shot("qwen-voice");
   await root.getByText('保存语音设置',{exact:true}).click();
   await root.getByText('已保存语音设置',{exact:true}).waitFor();
   const picker=root.getByLabel('选择语音配置');
   const active=await picker.inputValue();
   const previous=await root.getByLabel('配置名称').inputValue();
   const label="备用线路-"+width+"-"+colorScheme;
   await root.getByText("新增配置",{exact:true}).click();
   await root.getByLabel("配置名称").fill(label);
   assert.equal(await voice.inputValue(),"");
   assert.deepEqual((await options()).sort(),["","alloy","ash","ballad","cedar","coral","echo","marin","sage","shimmer","verse"]);
   await voice.selectOption("marin");
   await provider.selectOption("qwen");
   assert.equal(await voice.inputValue(),"");
   await provider.selectOption("openai");
   await voice.selectOption("cedar");
   await voice.evaluate(el=>el.scrollIntoView({block:"center"}));
   await shot("openai-voice");
   assert.equal(await root.locator('input[type=password]').inputValue(),'');
   await root.locator('input[type=password]').fill('dummy-'+label+'1234');
   await root.getByText("保存并使用",{exact:true}).click();
   await root.locator(".voice-profiles span").filter({hasText:label}).waitFor();
   assert.equal(await voice.inputValue(),"cedar");
   await picker.selectOption(active);
   assert.equal(await voice.inputValue(),"Theo Calm");
   await picker.scrollIntoViewIfNeeded();
   assert.equal(await root.getByLabel('配置名称').inputValue(),previous);
   assert.equal(await root.locator('input[type=password]').inputValue(),'');
   await shot('profiles');
   const [req]=await Promise.all([page.waitForRequest(r=>r.method()==='PUT'&&r.url().endsWith('/voice/settings')),
      root.getByText('切换到此配置',{exact:true}).click()]);
   assert(!('profiles' in req.postDataJSON())&&!('apiKey' in req.postDataJSON()));
   assert(!('voiceCatalog' in req.postDataJSON())&&req.postDataJSON().voice==="Theo Calm");
   await root.locator(".voice-profiles span").filter({hasText:previous}).waitFor();
   await root.getByText('操作记录' ,{exact:true}).click();
   await root.locator('summary').first().waitFor();
   await shot('audit');
   await page.waitForFunction(()=>window.toneCount===2);
   const topic=await page.locator('#chat-anchor').getAttribute('title');
   const state=await (await page.request.get(base+'/api/state')).json();
   const t=state.topics.find(x=>topic.endsWith(' / '+x.name));
   alert={id:'fixture',kind:'approval',title:'待审批',messageId:'fixture',sender:'测试',
     topicId:t.id,topicName:t.name,project:t.project,createdAt:new Date().toISOString()};
   await page.evaluate(()=>window.dispatchEvent(new Event('ff:state-changed')));
   await page.waitForFunction(()=>window.toneCount===4);
   await page.locator('.global-island').waitFor();
   assert.deepEqual(errors,[]);
   console.log('PASS Edge',width,colorScheme);
   await page.close();
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
