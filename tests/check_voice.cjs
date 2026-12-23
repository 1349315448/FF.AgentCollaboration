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
   await root.getByText('保存语音设置',{exact:true}).click();
   await root.getByText('已保存语音设置',{exact:true}).waitFor();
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
