const {chromium}=require('playwright'),fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const [base,out,w,folder,topic]=process.argv.slice(2),width=Number(w);
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
 const page=await browser.newPage({viewport:{width,height:width===390?844:width===1040?800:900},hasTouch:width===390});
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
 async function checkReminders(){
   const mobile=width===390;
   const preview=await browser.newPage({viewport:page.viewportSize(),hasTouch:mobile});
   const view=mobile?preview.frameLocator('iframe'):preview;
   const find=s=>view.locator(s);
   const card=find('.global-island');
   async function checkChatHeader(){
     const header=await find('.chat-header').boundingBox(),pill=await card.boundingBox();
     assert(pill.y+pill.height<=header.y || pill.y>=header.y+header.height);
     assert(Math.abs(pill.x+pill.width/2-width/2)<1);
     assert(await find('.chat-header-title small').isVisible());
     assert(await find('.chat-header-title strong').evaluate(e=>e.scrollWidth<=e.clientWidth));
     assert(await find('.chat-header-actions').evaluate(e=>e.scrollWidth<=e.clientWidth));
     console.log('mobile',JSON.stringify({header,pill}));
   }
   let active='first',decisions=0,currentPost;
   preview.on('pageerror',e=>errors.push(e.message));
   const alert=(id,age)=>({id,kind:'approval',messageId:id,topicId:'external',topicName:'设计组',project:'FF.AgentCollaboration',
     sender:'开发',title:'待审批',createdAt:new Date(Date.now()-age).toISOString()});
   const old=Array.from({length:14},(_,i)=>alert('past-'+i,86400000+60000+i));
   await preview.route('**/*',async route=>{
     const url=new URL(route.request().url());
     if(url.origin!==base)return route.abort();
     if(url.pathname==='/mock-phone')return route.fulfill({contentType:'text/html',body:'<style>body{margin:0}iframe{display:block;border:none;width:100%;height:100%}</style><iframe src="/portal/app"></iframe>'});
     if(url.pathname==='/portal/app')return route.fulfill({contentType:'text/html',body:await (await preview.request.get(base)).text()});
     if(url.pathname==='/api/access/privacy')return route.fulfill({json:{locked:true,others:0}});
     if(url.pathname==='/api/state'){
       const res=await route.fetch(),json=await res.json();
       json.alerts=active==='current'?[{...alert(active,0),topicId:topic,messageId:currentPost}]:active==='reply'?[{...alert(active,0),kind:'reply',title:'回复了你'},...old]:active?[alert(active,60000),...old]:old;
       return route.fulfill({json});
     }
     if(url.pathname.includes('/confirmations/') && route.request().method()!=='GET')decisions++;
     return route.continue();
   });
   const snap=async label=>{
     for(const colorScheme of ['light','dark']){
       await preview.emulateMedia({colorScheme});await preview.waitForTimeout(430);
       await preview.screenshot({path:path.join(out,w+'-'+label+'-'+colorScheme+'.png')});
     }
   };
   const load=async()=>{
     await preview.goto(base+(mobile?'/mock-phone':''));
     await find('#chat-anchor').waitFor({state:'attached',timeout:8000});
     if(mobile)await find('.remote-access-banner').waitFor({timeout:6000});
     await preview.waitForTimeout(500);
   };
   try{
     await load();
     await card.waitFor({timeout:5000});
     assert.match(await find('.island-heading').innerText(),/待审批 · 1/);
     const box=await card.boundingBox(),head=await find('.workbench-head').boundingBox();
     assert.equal(box.height,28);
     assert.equal(await find('.workspace').evaluate(e=>getComputedStyle(e).marginTop),'0px');
     if(mobile){
       assert(box.y>=7);
       await checkChatHeader();
       await find('.chat-header [aria-label="小组设置"]').click({trial:true,timeout:3000});
       for(const label of ['定时任务','协作','群概览','解除锁屏']){
         const button=find('button:visible').filter({hasText:label}).first();
         await button.click({trial:true,timeout:3000});
       }
     }
     for(const button of await find('.workbench-head .topbar button:visible,.remote-access-banner button:visible').all()){
       const b=await button.boundingBox();
       assert(b.y+b.height<=box.y||b.x+b.width<=box.x||b.x>=box.x+box.width);
     }
     console.log(w,JSON.stringify({head,box}));
     await snap('pill');
     await find('.island-heading').click();
     await preview.waitForTimeout(450);
     assert.equal(await find('.island-body button:visible').count(),1);
     assert.equal(await card.evaluate(e=>getComputedStyle(e).borderRadius),'10px');
     if(mobile){
       const rect=await card.boundingBox();
       assert(Math.abs(rect.x-12)<1 && rect.y>=head.y+head.height);
       assert.equal((await find('.workbench-head').boundingBox()).height,head.height);
     }
     assert.match(await card.innerText(),/历史审批（14）/);
     assert.equal(await find('.island-source small').first().innerText(),'设计组 · FF.AgentCollaboration');
     await snap('list');
     await find('.island-history summary').click();
     assert.equal(await find('.island-body button:visible').count(),15);
     assert(await find('.island-body').evaluate(e=>e.scrollHeight>e.clientHeight));
     await snap("history");
     const y=mobile?660:620;
     const point=mobile?preview.touchscreen.tap.bind(preview.touchscreen):preview.mouse.click.bind(preview.mouse);
     await find('body').evaluate(el=>{
       const btn=el.ownerDocument.createElement("button");
       btn.style.cssText="position:fixed;left:0;top:590px;width:70px;height:100px;z-index:9999";
       btn.addEventListener("click",()=>el.dataset.misclick="1");
       el.append(btn);
     });
     assert(await find('body').evaluate((el,y)=>el.ownerDocument.elementFromPoint(30,y)===el.lastElementChild,y));
     await point(30,y);
     await find('.global-island[data-open=false]').waitFor();
     assert.equal(await find('body').getAttribute('data-misclick'),null);
     await find('.island-heading').click();
     await find('.island-dismiss').click();
     await card.waitFor({state:'detached',timeout:2000});
     await load();assert.equal(await card.count(),0);
     active='second';await load();assert.equal(await card.count(),1);
     if(!mobile){
       await find('#open-settings').click();
       await find('#settings-dialog[open]').waitFor();
       await find('.island-heading').click();
       await snap("settings");
       const placement=await card.boundingBox();
       assert(Math.abs(placement.x+placement.width/2-width/2)<1);
       assert(await card.evaluate(e=>e.closest('dialog')?.id==='settings-dialog'));
       await find('.island-heading').click();
       await preview.keyboard.press('Escape');
       await find('#settings-dialog[open]').waitFor({state:"detached"});
     }
     active='';await load();assert.equal(await card.count(),0);await snap('old-only');
     if(mobile){
       const refresh=async()=>preview.frames()[1].evaluate(()=>window.dispatchEvent(new Event('ff:portal-resync')));
       active='third';await refresh();await find('.island-latest').waitFor({timeout:4000});
       await snap('remote-flash');
       await checkChatHeader();
       await find('.island-heading').waitFor({timeout:6500});
       assert.equal(await card.getAttribute('data-open'),'false');
       await find('.island-heading').click();await find('.island-dismiss').click();
       await preview.emulateMedia({reducedMotion:'reduce'});
       active='reply';await refresh();await find('.island-latest').waitFor({timeout:4000});
       assert.equal(await card.evaluate(e=>getComputedStyle(e).animationName),'none');
       await card.waitFor({state:'detached',timeout:6500});
       // Only a real, visible current-topic card is silent. A fabricated id is offscreen.
       currentPost=await find('.chat-message:not(.chat-fold)').evaluateAll(nodes=>nodes.find(el=>{
         const r=el.getBoundingClientRect();
         return r.height>26 && el.contains(el.ownerDocument.elementFromPoint(r.x+r.width/2,r.y+r.height/2));
       })?.dataset.message);
       assert(currentPost);
       active='current';await refresh();await preview.waitForTimeout(500);
       assert.equal(await card.count(),0);
       await find('.mobile-navigation button').filter({hasText:'设置'}).click();
       await card.waitFor({timeout:3000});
       await find('.mobile-navigation button').filter({hasText:'群聊'}).click();
       await card.waitFor({state:'detached',timeout:3000});
     }
     assert.equal(decisions,0);
   }catch(e){await preview.screenshot({path:path.join(out,w+'-preview-failure.png')});throw e;}
   finally{await preview.close();}
 }
 try{
   await page.goto(base);await page.getByText("验收组",{exact:true}).first().waitFor({state:"attached"});
   await el('#connection[data-state=online]').waitFor();await page.waitForTimeout(700);
   assert.match(await el('#chat-anchor').getAttribute('title'),/验收组/);
   fs.writeFileSync(path.join(folder,'ready'),'');
   const island=el('.global-island');
   await island.waitFor();await island.hover();
   await el('.island-expand small').filter({hasText:'+3'}).waitFor();
   await shot('flash');
   assert.equal(await island.getAttribute('data-open'),'false');
   assert.equal((await island.boundingBox()).height,30);
   assert.match(await el('.island-latest').innerText(),/· @.+ · ProjectA · 开发组/);
   assert(!await el('.island-body').isVisible());
   const chatBefore=await el('.chat-header').boundingBox();
   await el('.island-expand').click();
   await el('.island-body [data-kind=interrupt]').waitFor();
   await page.waitForTimeout(4700);
   for(const kind of ['approval','interrupt','reply','completed'])assert(await el('.island-body [data-kind='+kind+']').isVisible(),kind);
   assert(rows.every(a=>a.topicId===topic && Object.keys(a).sort().join()==='createdAt,id,kind,messageId,project,sender,title,topicId,topicName'));
   assert(!JSON.stringify(rows).includes('摘要不应外传'));
   await shot('expanded');
   assert.deepEqual(await el('.chat-header').boundingBox(),chatBefore);
   assert(await el('.island-body').evaluate(e=>e.scrollHeight>e.clientHeight && e.clientHeight<=186));
   await el('.island-heading').click();await shot('compact');
   const direct=width===1040;
   if(!direct)await el('.island-expand').click();
   const kind=direct?await el('.island-latest [data-kind]').getAttribute('data-kind'):width===1440?'reply':'approval';
   const target=rows.find(r=>r.kind===kind);
   if(direct)await el('.island-latest').click();
   else await island.locator('.island-body button:has([data-kind='+kind+'])').first().click();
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
   await notice.waitFor();assert(!await island.isVisible());
   await notice.waitFor({state:'hidden',timeout:3500});
   await expanded.getByRole('button',{name:'收起',exact:true}).first().click();await folded.waitFor();
   await page.waitForTimeout(4700);assert(!await island.isVisible());assert.equal(await el('.island-body [data-kind=reply]').count(),0);
   if(width===390){
     await page.getByRole('button',{name:'成员与终端',exact:true}).click();
     await island.waitFor();
     await page.getByRole('button',{name:'群聊',exact:true}).last().click();
     await island.waitFor({state:'detached'});
   }
   await checkReminders();
   assert.deepEqual(errors,[]);console.log('PASS',w,'jump, four kinds, hover, timestamp, fold, refresh, no errors');
 }catch(e){console.error(rows.map(a=>a.kind),errors);await page.screenshot({path:path.join(out,w+'-error.png')});throw e}
 finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1});
