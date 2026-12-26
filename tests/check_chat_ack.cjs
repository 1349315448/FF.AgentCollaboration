// Feed the real host a post but drop its first reply. Hold the next receipt across a topic change.
const {chromium}=require("playwright"),assert=require("node:assert/strict");
const base=process.argv[2];
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
 try{
  const p=await browser.newPage({viewport:{width:1440,height:900}});
  p.setDefaultTimeout(12000);
  const input=p.locator("#group-chat-input");
  const submit=async()=>{
    const only=p.getByRole("button",{name:"仅发群聊",exact:true});
    if(!await only.isVisible())await p.locator(".chat-send:visible").click();
    await only.click();
  };
  await p.goto(base);await input.waitFor();
  const from=await p.locator(".topic-tab[data-selected=true]").getAttribute("data-topic");
  const url=base+"/api/topics/"+from+"/chat";
  let unlock,received,id,held=true;
  const wait=new Promise(done=>unlock=done),sent=new Promise(done=>received=done);
  const ids=[];
  await p.route(url,async r=>{
    if(r.request().method()==="POST"){
      ids.push(r.request().postDataJSON().requestId);
      const response=await r.fetch();assert(response.ok());
      const result=await response.json();
      if(ids.length===1){id=result.id;return r.abort("failed");}
      assert.equal(result.id,id);received();await wait;
      return r.fulfill({response});
    }
    if(held){
      // This synthetic feed needs a body even when the real feed has not changed.
      const headers={...r.request().headers()};
      delete headers["if-none-match"];
      const response=await r.fetch({headers}),list=await response.json();
      const json=list.map(row=>row.id===id?{...row,id:"a".repeat(32),source:"synthetic",sender:"其他人",text:"并发新消息"}:row);
      return r.fulfill({status:200,json});
    }
    return r.continue();
  });
  await input.fill("保留本条原稿");await submit();
  await p.locator(".chat-composer .form-error").waitFor();
  assert(await input.isEditable());assert.equal(await input.inputValue(),"保留本条原稿");
  await submit();await Promise.race([sent,p.waitForTimeout(5000).then(()=>{throw Error("receipt missing");})]);
  assert(ids[0]&&ids[1]===ids[0]);
  await p.locator(".topic-tab:not([data-selected=true])").first().click();
  await input.fill("另一个小组的草稿");unlock();
  await p.waitForTimeout(500);assert.equal(await input.inputValue(),"另一个小组的草稿");
  await p.locator('.topic-tab[data-topic="'+from+'"]').click();
  const retry=p.locator(".chat-send:visible").filter({hasText:"重新同步"});
  await retry.waitFor();assert.equal(await input.inputValue(),"保留本条原稿");assert(!await input.isEditable());
  assert(await p.locator('[data-message="'+"a".repeat(32)+'"]').isVisible());
  held=false;await retry.click();
  await p.locator('[data-message="'+id+'"]').waitFor();await p.waitForTimeout(300);
  assert.equal(await input.inputValue(),"");assert.equal(ids.length,2);
  assert.equal((await (await p.request.get(url)).json()).filter(x=>x.id===id).length,1);
  console.log("PASS lost ACK, same request ID, server dedup, no cross-topic clearance, unrelated message, GET-only recovery");
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
