const {chromium}=require('playwright'),fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const [base,out,w,folder,topic]=process.argv.slice(2),width=Number(w);
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
 const page=await browser.newPage({viewport:{width,height:width===390?844:900},hasTouch:width===390});
 const el=s=>page.locator(s),errors=[];
 let rows=[];
 page.on('pageerror',e=>errors.push(e.message));
 page.on('response',async r=>{
   if(new URL(r.url()).pathname==='/api/state' && r.ok())rows=(await r.json()).alerts||[];
 });
 await page.addInitScript(()=>Object.defineProperty(navigator,'clipboard',{value:{writeText:async()=>{}}}));
 page.setDefaultTimeout(11000);
 const shot=async label=>{
   for(const colorScheme of ['light','dark']){
     await page.emulateMedia({colorScheme});await page.waitForTimeout(380);
     assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
     await page.screenshot({path:path.join(out,w+'-'+label+'-'+colorScheme+'.png')});
   }
 };
 await page.route('**/*',r=>{
   const u=new URL(r.request().url());
   if(u.origin!==base)return r.abort();
   if(u.pathname==='/api/updates'||u.pathname.startsWith('/api/quota/'))return r.fulfill({json:{supported:false}});
   return r.continue();
 });
 try{
   await page.goto(base);await page.getByText("验收组",{exact:true}).first().waitFor({state:"attached"});
   await el('#connection[data-state=online]').waitFor();await page.waitForTimeout(700);
   assert.match(await el('#chat-anchor').getAttribute('title'),/验收组/);
   fs.writeFileSync(path.join(folder,'ready'),'');
   const island=el('.global-island');
   await island.waitFor();await island.hover();
   await el('.island-body [data-kind=interrupt]').waitFor();
   await page.waitForTimeout(4700);
   for(const kind of ['approval','interrupt','reply','completed'])assert(await el('.island-body [data-kind='+kind+']').isVisible(),kind);
   assert(rows.every(a=>a.topicId===topic && Object.keys(a).sort().join()==='createdAt,id,kind,messageId,project,sender,title,topicId,topicName'));
   assert(!JSON.stringify(rows).includes('摘要不应外传'));
   await shot('expanded');
   await el('.island-heading').click();await shot('compact');
   await el('.island-heading').click();
   const kind=width===1440?'reply':width===1040?'interrupt':'approval';
   const target=rows.find(r=>r.kind===kind);
   await island.locator('.island-body button:has([data-kind='+kind+'])').first().click();
   await el('[data-message="'+target.messageId+'"].chat-message--pulse').waitFor();
   assert.match(await el('#chat-anchor').getAttribute('title'),/开发组/);
   await shot('jump');
   await page.mouse.move(2,400);
   const folded=el('.chat-fold button').filter({hasText:'内部接口'}).first();
   assert(await folded.isVisible());
   for(const text of ['我的原始问题','这里是回给用户的结果','申请变更','异常停工测试']){
     assert(await el('.chat-message:not(.chat-fold)').filter({hasText:text}).count(),text);
   }
   assert((await el('.chat-message time').allTextContents()).every(t=>/^\d{4}-\d\d-\d\d \d\d:\d\d$/.test(t)));
   await folded.scrollIntoViewIfNeeded();await shot('collapsed');
   await folded.click();fs.writeFileSync(path.join(folder,'expand'),'');
   await page.getByText("刷新后仍保持展开",{exact:true}).first().waitFor({state:"attached"});
   const expanded=el('.chat-message:not(.chat-fold)').filter({hasText:'内部接口'}).first();
   await expanded.waitFor();await expanded.scrollIntoViewIfNeeded();await shot('unfolded');
   await expanded.getByRole('button',{name:'复制消息',exact:true}).click();
   const notice=el('.ui-toast').filter({hasText:'已复制消息'});
   await notice.waitFor();assert(await island.isVisible());
   await notice.waitFor({state:'hidden',timeout:3500});
   await expanded.getByRole('button',{name:'收起',exact:true}).first().click();await folded.waitFor();
   await page.waitForTimeout(4700);assert(await island.isVisible());assert.equal(await el('.island-body [data-kind=reply]').count(),0);
   assert.deepEqual(errors,[]);console.log('PASS',w,'jump, four kinds, hover, timestamp, fold, refresh, no errors');
 }catch(e){console.error(rows.map(a=>a.kind),errors);await page.screenshot({path:path.join(out,w+'-error.png')});throw e}
 finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1});
