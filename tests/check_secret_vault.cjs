const assert=require("node:assert/strict");
const {spawn}=require("node:child_process");
const {createHash}=require("node:crypto");
const {once}=require("node:events");
const fs=require("node:fs");
const path=require("node:path");
const {chromium}=require("playwright");

const [base,root,shots,topic,first,second,reader]=process.argv.slice(2);
const [grant,secondGrant,readerGrant]=["GRANT","SECOND_GRANT","READER_GRANT"].map(name=>process.env["FF_TEST_"+name]);
const [value,fallback,cardValue]=["VALUE","FALLBACK","CARD"].map(name=>process.env["FF_TEST_SECRET_"+name]);
const delay=ms=>new Promise(resolve=>setTimeout(resolve,ms));
const hash=text=>createHash("sha256").update(text).digest("hex");
const proxies=new Set();

async function project(key) {
  const input=path.join(root,"projection-request.json"), output=path.join(root,"projection-result.json");
  fs.writeFileSync(input+".tmp",JSON.stringify({grant:key}));
  fs.renameSync(input+".tmp",input);
  for(let attempt=0;attempt<80;++attempt) {
    if(fs.existsSync(output)) {
      const result=JSON.parse(fs.readFileSync(output,"utf8"));
      fs.unlinkSync(output);
      assert.ok(Array.isArray(result),JSON.stringify(result));
      return result;
    }
    await delay(50);
  }
  throw Error("Managed MCP projection fixture timed out");
}

async function runProxy(server,expected) {
  const launch=JSON.stringify(server);
  for(const secret of [value,fallback,cardValue]) assert.ok(!launch.includes(secret));
  assert.deepEqual(server.env,{});
  const child=spawn(server.command,server.args,{stdio:["pipe","pipe","pipe"],windowsHide:true});
  const closed=once(child,"exit");
  proxies.add(child);
  child.once("exit",()=>proxies.delete(child));
  child.stdin.on("error",()=>{});
  let stdout="", stderr="";
  child.stdout.on("data",chunk=>{stdout+=chunk;});
  child.stderr.on("data",chunk=>{stderr+=chunk;});
  const id="request.1";
  child.stdin.write(JSON.stringify({jsonrpc:"2.0",id,method:"fixture"})+"\n");
  if(expected===null) {
    await Promise.race([closed,delay(5000).then(()=>{if(child.exitCode===null){child.kill();throw Error("Revoked ticket was accepted");}})]);
    assert.equal(stdout,"");
    return;
  }
  for(let attempt=0;attempt<100&&!stdout.includes("\n")&&child.exitCode===null;++attempt) await delay(35);
  assert.ok(stdout.includes("\n"),`MCP target closed without response (${child.exitCode})`);
  assert.equal(stderr,"");
  const response=JSON.parse(stdout.split("\n")[0]);
  assert.equal(response.id,id);
  assert.equal(response.jsonrpc,"2.0");
  const {hash:actualHash,text,data,relaxed,defaults,nested,prose,inheritedGrant}=response.result;
  const masked="[已隐藏]";
  assert.equal(actualHash,hash(expected));
  assert.ok(text===masked,"Raw secret was not masked");
  assert.equal(inheritedGrant,false);
  assert.ok(data[masked]===masked,"Structured secret or key was not masked");
  assert.deepEqual([data.number,data.ok,data.normal],[42,true,"literal \\n and 汉字"]);
  const outer=JSON.parse(nested).outer;
  assert.ok(prose.startsWith("before ")&&prose.endsWith(" after"));
  for(const encoded of [relaxed,defaults,JSON.parse(outer).embedded,prose.slice(7,-6)]) {
    const decoded=JSON.parse(encoded);
    assert.ok(decoded.sample===masked,"Escaped secret was not masked");
    assert.equal(decoded.ok,"keep");
  }
  return {child,closed};
}

async function stopped(running) {
  await Promise.race([running.closed,delay(5500).then(()=>{
    if(running.child.exitCode===null) {running.child.kill();throw Error("running secret MCP survived revocation");}
  })]);
}

async function verify(){
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,headless:true,args:["--disable-gpu"]});
  const errors=[];
  async function open(width,height) {
    const page=await browser.newPage({viewport:{width,height},hasTouch:width<600});
    page.setDefaultTimeout(14000);
    page.on("pageerror",error=>errors.push(error.message));
    await page.route(/\/api\/quota\//,route=>route.fulfill({json:{supported:false}}));
    const ready=page.waitForResponse(response=>response.url()===base+"/api/page"&&response.request().method()==="POST");
    await page.goto(base);
    const view=await (await ready).json();
    await page.locator("#connection[data-state=online]").waitFor();
    return {page,view};
  }
  const meta=async (page,view,route,method="GET",data)=>page.request.fetch(base+route,{method,data,headers:{"X-FF-View":view}});
  const agent=(page,key,command,data)=>page.request.post(base+"/api/agent/commands/"+command,{data,headers:{"X-FF-Window-Grant":key}});
  try {
    const {page,view}=await open(1280,800);
    const save=async data=>{
      const response=await meta(page,view,"/api/secrets","POST",data);
      assert.equal(response.status(),200,await response.text());
      assert.ok(!(await response.text()).includes(data.value));
      return response.json();
    };
    const permissions=(id,manage,access)=>meta(page,view,`/api/windows/${id}/secret-permissions`,"PUT",
      {allowSecretManage:manage,allowSecretAccess:access});
    const firstProject=path.join(root,"project");
    const global=await save({name:"VAULT_TEST",scope:"global",value:fallback});
    const override=await save({name:"VAULT_TEST",scope:"project",projectPath:firstProject,value});
    assert.equal((await meta(page,view,`/api/secrets/${override.id}`,"PUT",{description:"项目密钥",revision:override.revision,value:""})).status(),200);
    assert.equal((await meta(page,"0".repeat(32),"/api/secrets")).status(),403);
    assert.equal((await permissions(reader,true,true)).status(),403);
    assert.equal((await agent(page,readerGrant,"list_secrets",{})).status(),403);
    const mcp={name:"vault-fixture",transport:"stdio",command:process.execPath,args:[path.join(root,"fixture.cjs")],
      env:{TEST_VAULT_TOKEN:"${secret:VAULT_TEST}"}};
    assert.equal((await page.request.post(base+"/api/managed-mcps",{data:mcp})).status(),403);
    assert.equal((await meta(page,view,"/api/managed-mcps","POST",{...mcp,args:["${secret:VAULT_TEST}"]})).status(),400);
    const saved=await meta(page,view,"/api/managed-mcps","POST",mcp);
    assert.equal(saved.status(),200,await saved.text());
    const managed=await saved.json();
    assert.deepEqual(await project(grant),[]);
    assert.equal((await permissions(first,true,true)).status(),200);
    assert.equal((await permissions(second,false,true)).status(),200);
    const firstMeta=await (await agent(page,grant,"list_secrets",{})).json();
    const secondMeta=await (await agent(page,secondGrant,"list_secrets",{})).json();
    assert.equal(firstMeta.length,2);
    assert.equal(secondMeta.length,1);
    assert.equal(secondMeta[0].id,global.id);
    assert.ok(!JSON.stringify(firstMeta).includes(value));
    assert.equal((await agent(page,secondGrant,"request_user_confirmation",{kind:"secret_create",secretName:"DENIED",title:"X",summary:"X"})).status(),403);
    const [projected]=await project(grant);
    const running=await runProxy(projected,value);
    const [forOther]=await project(secondGrant);
    const other=await runProxy(forOther,fallback);
    assert.equal((await permissions(first,true,false)).status(),200);
    await stopped(running);
    await runProxy(projected,null);
    assert.deepEqual(await project(grant),[]);
    assert.equal(other.child.exitCode,null);
    const disabled=await meta(page,view,`/api/managed-mcps/${managed.id}`,"PUT",{...mcp,enabled:false,updatedAt:managed.updatedAt});
    assert.equal(disabled.status(),200,await disabled.text());
    await stopped(other);
    await runProxy(forOther,null);
    console.log("PASS live page, project isolation, default-deny and dedicated review; stdio environment, response redaction and revocation");

    const pending=await agent(page,grant,"request_user_confirmation",{
      kind:"secret_create",secretName:"CARD_TEST",title:"创建卡片测试密钥",summary:"由工作台用户填写的测试密钥"});
    assert.equal(pending.status(),200,await pending.text());
    const id=(await pending.json()).id;
    assert.equal((await meta(page,view,`/api/topics/${topic}/confirmations/${id}/decide`,"POST",{decision:"confirm"})).status(),400);
    await page.getByRole("heading",{name:"创建卡片测试密钥"}).or(page.getByLabel("创建卡片测试密钥")).waitFor();
    const input=page.locator("#group-chat textarea");
    await input.fill("保留已有草稿");
    await page.getByRole("button",{name:/^回复给 /}).first().click();
    await page.waitForFunction(()=>document.querySelector("#group-chat textarea").value.includes("@"));
    const drafted=await input.inputValue();
    assert.match(drafted,/^保留已有草稿 /);
    await page.getByRole("button",{name:/^回复给 /}).first().click();
    assert.equal(await input.inputValue(),drafted);
    assert.ok(await input.evaluate(node=>node===document.activeElement));
    await page.screenshot({path:path.join(shots,"1280x800-快捷回复与密钥卡.png")});
    const card=page.getByLabel("创建卡片测试密钥");
    await card.getByLabel("文本密钥").fill(cardValue);
    await card.getByRole("button",{name:"保存密钥"}).click();
    await card.getByText("已保存",{exact:true}).waitFor();
    assert.ok(!(await page.locator("#group-chat").textContent()).includes(cardValue));
    assert.equal((await meta(page,view,`/api/topics/${topic}/confirmations/${id}/secret`,"POST",{decision:"save",value:cardValue})).status(),409);
    for(const [width,height] of [[390,844],[375,667]]) {
      const mobile=await open(width,height);
      assert.equal((await meta(mobile.page,view,"/api/secrets")).status(),403);
      await mobile.page.locator(".mobile-navigation").getByRole("button",{name:"设置"}).click();
      await mobile.page.getByRole("button",{name:/密钥管理/}).click();
      await mobile.page.locator(".secret-settings").getByText("CARD_TEST",{exact:true}).waitFor();
      assert.ok(await mobile.page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
      await mobile.page.screenshot({path:path.join(shots,`${width}x${height}-密钥管理.png`)});
      await mobile.page.close();
    }
    assert.deepEqual(errors,[]);
    console.log("PASS confirmation create-once, draft-preserving quick reply, desktop/mobile settings and stale page rejection");
  } finally {
    for(const child of proxies) child.kill();
    await browser.close();
  }
}

verify().catch(error=>{console.error(error);process.exitCode=1;});
