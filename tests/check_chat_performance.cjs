// node tests/check_chat_performance.cjs <static> <240|10000> [proof] [baseline|pages|batch|fold|native]
const {chromium}=require("playwright"),assert=require("node:assert/strict");
const {createServer}=require("node:http"),fs=require("node:fs"),path=require("node:path");
const dist=path.resolve(process.argv[2]),total=Number(process.argv[3]),proof=process.argv[4];
const baseline=process.argv[5]==="baseline",pages=process.argv[5]==="pages";
if(proof)fs.mkdirSync(proof,{recursive:true});
const project="D:\\fixtures",topic="a".repeat(32),agent="c".repeat(32);
const id=n=>String(n).padStart(32,"0");
const rows=Array.from({length:total},(_,i)=>({
  id:id(i+1),topic,source:i%3?agent:"workbench-user",sender:i%3?"小林":"用户",kind:"post",
  text:(i+1)+" 验证交接记录 "+(i%11?"请核对任务进展。":"**保留草稿**\n"+("检查结果与引用，".repeat(28))),
  createdAt:new Date(1750000000000+i*1000).toISOString(),receipts:[],attachments:[]
})).reverse();
Object.assign(rows[0],{replyTo:id(3),source:agent,sender:"小林"});
Object.assign(rows[total-3],{source:"workbench-user",sender:"工作台用户"});
rows[total-3].attachments=[{key:"0",name:"试验.md"}];
let reads=0,state=0,version=0,writes=0;
const streams=new Set();
const fold=process.argv[5]==="fold",native=process.argv[5]==="native";
let generation="test2";
const alerts=[];
if(fold){
  for(const [i,delivery] of ["delivered","cancelled","blocked","failed","delivery_uncertain","delivered"].entries()){
    Object.assign(rows[i],{source:agent,replyTo:null,sender:"小林",text:"仅测试正文"+i,recipients:["小王"],
      receipts:[{id:id(700+i),name:"小王",target:id(99),delivery,work:i===5?"need_info":null}]});
  }
}
if(process.argv[5]==="batch"){
  for(let i=10;i<20;i++){
    Object.assign(rows[total-i],{source:"workbench-system",sender:"工作台用户",confirmation:{
      id:id(50000+i),topic,name:"组员",project,requester:id(60000+Math.floor(i/2)),canDecide:true,status:"pending",
      request:{kind:"approval",title:"审批 "+i,summary:"合成对照",riskNote:i<12?"":"测试风险"}
    }});
  }
  Object.assign(rows[1],{source:agent,sender:"小林",replyTo:id(11),recipients:["我"]});
}
function notify(scope){
  const event={epoch:"demo",from:version,revision:++version,scope,topic};
  for(const stream of streams)stream.write("data: "+JSON.stringify(event)+"\n\n");
}
const server=createServer((req,res)=>{
  const url=new URL(req.url,"http://localhost"),p=url.pathname;
  const json=value=>{res.writeHead(200,{"Content-Type":"application/json","Cache-Control":"no-store"});res.end(JSON.stringify(value));};
  if(p==="/api/page")return json("test");
  if(p==="/api/initialize")return json({initialized:true});
  if(p==="/api/events/revision")return json({epoch:"demo",revision:version});
  if(p==="/api/events"){
    streams.add(res);res.on("close",()=>streams.delete(res));
    res.writeHead(200,{"Content-Type":"text/event-stream"});return res.write("data: "+JSON.stringify({epoch:"demo",revision:version,from:-1,scope:"both"})+"\n\n");
  }
  if(p==="/api/state")return json({project,projects:[project],timeline:[],timelineTopic:url.searchParams.get("topic"),
    ...(native?{alerts}:{}),topics:[{id:topic,project,name:"合成组",status:"active",activity:"working"}],
    windows:[{agent:{id:agent,topicId:topic,name:"小林",engine:"codex",project,online:true},workingMs:++state*330,
      activity:"working",inbox:[],inputReady:true,...(fold||native?{terminal:"test1",effectiveTerminalMode:"platform"}:{})},
      ...(fold||native?[{agent:{id:id(99),topicId:topic,name:"小王",engine:"codex",project,online:true,autoReceive:true},
        activity:"working",inbox:[],inputReady:true,terminal:generation,effectiveTerminalMode:"native"}]:[])]});
  if(p==="/api/topics/"+topic+"/chat"){
    reads++;if(req.method!=="GET")writes++;
    const before=url.searchParams.get("before"),refresh=url.searchParams.get("refresh");
    if(refresh)return json(rows.filter(r=>refresh.split(",").includes(r.id)));
    // First page + one large synthetic history batch to isolate rendering from network time.
    const offset=before?rows.findIndex(r=>before===r.createdAt+"/"+r.id)+1:0;
    return json(rows.slice(offset,before&&!pages?rows.length:offset+40));
  }
  if(p.endsWith("/attachments/0"))return json({kind:"text",path:"试验.md",content:"回看成功"});
  const f=path.resolve(dist,"."+(p==="/"?"/index.html":p));
  if(!f.startsWith(dist+path.sep)||!fs.existsSync(f)||!fs.statSync(f).isFile()){res.writeHead(404);return res.end();}
  const mime={".html":"text/html",".js":"text/javascript",".css":"text/css",".svg":"image/svg+xml"};
  res.writeHead(200,{"Content-Type":mime[path.extname(f)]||"application/octet-stream"});
  res.end(fs.readFileSync(f));
});
(async()=>{
  await new Promise(done=>server.listen(0,"127.0.0.1",done));
  const url="http://127.0.0.1:"+server.address().port;
  assert.notEqual(server.address().port,5186);
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,args:["--renderer-process-limit=1","--disable-background-networking"]});
  let timer;
  try{
    const page=await browser.newPage({viewport:{width:1440,height:900},hasTouch:true});
    page.setDefaultTimeout(18000);
    const errors=[];
    page.on("pageerror",e=>{errors.push(e.message);console.error(e.message.slice(0,180));});
    await page.route("**/*",route=>new URL(route.request().url()).origin===url?route.continue():route.abort());
    if(fold||native)await page.addInitScript(()=>{
      window.sockets=[];
      window.WebSocket=class extends EventTarget{
        static OPEN=1;
        constructor(url){super();this.url=url;this.readyState=1;window.sockets.push(this);}
        sent=[];
        send(data){this.sent.push(typeof data==="string"?JSON.parse(data):new TextDecoder().decode(data));}
        close(){this.readyState=3;this.dispatchEvent(new Event("close"));}
        receive(data){this.dispatchEvent(new MessageEvent("message",{data}));}
      };
    });
    await page.goto(url);
    const list=page.locator(".chat-thread"),input=page.locator("#group-chat-input");
    await input.waitFor();
    const post=n=>list.locator('[data-message="'+id(n)+'"]');
    try {await post(total).waitFor();}
    catch(error){
      console.log({reads,state,errors,screen:(await page.locator("body").innerText()).slice(-430)});
      throw error;
    }
    const distanceToBottom=()=>list.evaluate(el=>el.scrollHeight-el.scrollTop-el.clientHeight);
    const pause=ms=>new Promise(resolve=>setTimeout(resolve,ms));
    await pause(400);
    if(native){
      await page.evaluate(()=>{
        window.toneCount=0;window.audioStarts=[];
        const osc=AudioContext.prototype.createOscillator;
        AudioContext.prototype.createOscillator=function(){toneCount++;return osc.call(this);};
        window.AudioContext=class extends AudioContext{
          constructor(...args){audioStarts.push(performance.now());super(...args);}
        };
        window.addEventListener("click",()=>window.firstClick=performance.now(),{once:true,capture:true});
      });
      await input.click();
      assert.equal(await page.evaluate(()=>audioStarts.length),0);
      alerts.push({id:"fixture",project,topicId:id(12),topicName:"另组",sender:"测试",
        title:"测试审批",kind:"approval",createdAt:new Date().toISOString()});
      notify("state");
      await page.waitForFunction(()=>toneCount===2,null,{timeout:4500});
      console.log("PASS fresh approval during warm-up",await page.evaluate(()=>({
        startMs:Math.round(audioStarts[0]-firstClick),contexts:audioStarts.length,toneCount
      })));
      alerts.length=0;notify("state");
      await require("./hidden_native.cjs")(page,id(99),proof,()=>{generation="test3";notify("state");});
      assert.deepEqual(errors,[]);assert.equal(writes,0);
      return;
    }
    if(fold){
      const line=post(total).locator("button[aria-expanded=false]");
      await line.waitFor();
      const style=await line.evaluate(el=>{
        const s=getComputedStyle(el);return [s.borderWidth,s.padding,s.backgroundColor];
      });
      assert.deepEqual(style,["0px","4px 2px","rgba(0, 0, 0, 0)"]);
      assert.equal(await post(total-1).locator(".chat-withdrawn-notice").count(),1);
      assert.ok(!(await post(total-1).textContent()).includes("仅测试正文"));
      for(let i=2;i<=5;i++)assert.equal(await post(total-i).locator(".chat-text").count(),1);
      await line.click();await post(total).locator(".chat-text").waitFor();
      await post(total).getByText("收起",{exact:true}).click();await line.waitFor();
      console.log("PASS transparent fold, expand/collapse, withdrawn and four exception states");
      if(proof)await list.screenshot({path:path.join(proof,"fold.png")});
      await input.fill("保留测试草稿");
      await page.locator('button[data-mode="tiles"]:visible').first().click();await pause(650);
      const toggle=page.locator('.toggle-collapse[aria-controls="terminal-'+agent+'"]:visible');
      if(await toggle.getAttribute("aria-expanded")==="false"){await toggle.click();await pause(600);}
      await page.evaluate(()=>{
        window.output=[];
        const write=Terminal.prototype.write;
        Terminal.prototype.write=function(data,done){
          window.output.push(new TextDecoder().decode(data));
          return write.call(this,data,done);
        };
        const ws=window.sockets.find(s=>s.url.toString().includes(document.querySelector('[data-window^="cccc"]').dataset.window));
        ws.receive(JSON.stringify({cols:90,rows:25,replayThrough:0}));
        window.emit=n=>{
          const frame=new ArrayBuffer(9);
          new DataView(frame).setBigInt64(0,BigInt(n),true);
          new Uint8Array(frame)[8]=64+n;
          ws.receive(frame);
        };
        window.emit(1);
      });
      await pause(200);
      assert.deepEqual(await page.evaluate(()=>window.output),["A"]);
      await toggle.click();await pause(700);
      const surface=page.locator("#terminal-"+agent);
      assert.equal(await surface.evaluate(el=>el.hidden),true);
      await page.evaluate(()=>{window.emit(2);window.emit(3);});
      await pause(150);
      assert.deepEqual(await page.evaluate(()=>window.output),["A"]);
      await page.locator(".workstation-chip:visible").filter({hasText:"小林"}).first().click();
      await pause(700);await page.evaluate(()=>window.emit(4));await pause(150);
      assert.deepEqual(await page.evaluate(()=>window.output),["A","BC","D"]);
      assert.equal(await input.inputValue(),"保留测试草稿");
      assert.deepEqual(errors,[]);assert.equal(writes,0);
      console.log("PASS real xterm writes A / paused / BC / D, draft preserved, no posts");
      return;
    }
    console.log("initial bottom",await distanceToBottom());assert.ok(await distanceToBottom()<2);
    const count=()=>list.locator("article").count();
    const top=()=>post(total-39).evaluate(e=>e.getBoundingClientRect().top);
    await list.evaluate(e=>e.scrollTop=0);await pause(180);
    const anchor=await top();
    await list.evaluate(el=>{
      const row=el.querySelector("article");
      window.frameDrift=[];
      const y=row.getBoundingClientRect().top;
      const watcher=new MutationObserver(()=>{
        if(el.querySelector("[data-gap]")){
          window.frameDrift.push(row.isConnected?row.getBoundingClientRect().top-y:null);
          watcher.disconnect();
        }
      });
      watcher.observe(el,{childList:true});
    });
    await page.locator(".chat-history").click();
    if(!pages)await page.locator(".chat-history").waitFor({state:"hidden"});
    else await page.locator(".chat-history:enabled").waitFor();
    await pause(450);
    const drift=await post(total-39).count()?await top()-anchor:null;
    console.log("history",total,await count(),"anchor drift",drift);
    if(!baseline){
      const first=await page.evaluate(()=>window.frameDrift[0]);
      console.log("first commit drift",first);
      assert.ok(first!=null && Math.abs(first)<2 && drift!=null && Math.abs(drift)<2);
      assert.ok(await count()<60);
    }
    if(pages)for(let pageIndex=2;pageIndex<=5;pageIndex++){
      await list.evaluate(e=>e.scrollTop=0);await pause(350);
      const old=post(total-pageIndex*40+1);
      await old.waitFor();
      const start=await old.evaluate(e=>e.getBoundingClientRect().top);
      await page.locator(".chat-history").click();
      await pause(400);
      const diff=await old.evaluate(e=>e.getBoundingClientRect().top)-start;
      console.log("page",pageIndex+1,diff);assert.ok(Math.abs(diff)<2);
    }
    await list.evaluate(e=>e.scrollTop=e.scrollHeight);await pause(580);
    if(!baseline)assert.ok(await distanceToBottom()<2);
    await post(total).waitFor();
    if(process.argv[5]==="batch"){
      const go=async()=>{
        await post(total-1).locator(".chat-quote").click();
        const target=list.locator('[data-card="'+id(50011)+'"]');
        await target.waitFor();await pause(350);
        assert.ok(await target.evaluate(el=>{
          const box=el.getBoundingClientRect(),view=el.closest(".chat-thread").getBoundingClientRect();
          return box.top>=view.top && box.bottom<=view.bottom && el.contains(document.elementFromPoint(box.x+box.width/2,box.y+box.height/2));
        }));
        return target.getByRole("checkbox");
      };
      const option=await go();
      assert.ok(await option.isChecked());
      await option.uncheck();await input.focus();
      assert.ok(await list.getByRole("checkbox").count()>=4);
      if(proof)await page.screenshot({path:path.join(proof,"batch.png")});
      await list.evaluate(e=>e.scrollTop=e.scrollHeight);await pause(600);
      assert.equal(await list.getByRole("checkbox").count(),0);
      const again=await go();
      assert.equal(await again.isChecked(),false);
      assert.ok(await list.locator('[data-card="'+id(50010)+'"] input').isChecked());
      assert.deepEqual(errors,[]);assert.equal(writes,0);
      console.log("PASS detached default checked and unchecked batches, secondary card hit, selection restored");
      return;
    }
    await input.click();
    const box=await input.boundingBox(),start=state,before=reads;
    const click=[],type=[];
    await page.evaluate(()=>{
      window.samples={mousedown:[],beforeinput:[],keydown:[]};
      for(const [kind,values] of Object.entries(window.samples))
        document.addEventListener(kind,e=>values.push(performance.now()-e.timeStamp),true);
      window.renders=0;
      const orig=Date.prototype.getFullYear;
      Date.prototype.getFullYear=function(...args){if(+this>=1750000000000 && +this<1750011000000)window.renders++;return orig.apply(this,args);};
    });
    timer=setInterval(()=>notify("state"),330);
    for(let i=0;i<60;i++){
      await pause(42);
      const t=performance.now();
      await page.mouse.click(box.x+18,box.y+12);
      const k=performance.now();
      await page.keyboard.press("x");
      click.push(k-t);type.push(performance.now()-k);
    }
    clearInterval(timer);
    function stats(a){
      a.sort((a,b)=>a-b);
      return {p95:+a[Math.ceil(.95*a.length)-1].toFixed(1),max:+a.at(-1).toFixed(1)};
    }
    const samples=await page.evaluate(()=>window.samples);
    console.log("message date renders",await page.evaluate(()=>window.renders));
    console.log("event queue",Object.fromEntries(Object.entries(samples).map(([k,v])=>[k,v.length?stats(v):null])));
    console.log({total,updates:state-start,chatReads:reads-before,click:stats(click),input:stats(type),mounted:await count()});
    assert.ok(state-start>=8);assert.equal(reads,before);assert.equal(await input.inputValue(),"x".repeat(60));
    if(!baseline){
      assert.equal(await page.evaluate(()=>window.renders),0);
      await post(total).locator(".chat-quote").click();
      await post(3).waitFor();await pause(450);
      const distance=await post(3).evaluate(el=>{
        const r=el.getBoundingClientRect(),l=el.closest(".chat-thread").getBoundingClientRect();
        return r.top+r.height/2-l.top;
      });
      assert.ok(distance>0 && distance<await list.evaluate(el=>el.clientHeight),String(distance));
      if(proof)await page.screenshot({path:path.join(proof,"quote.png")});
      await post(3).getByText("试验.md",{exact:true}).click();
      await page.getByText("回看成功",{exact:true}).waitFor();
      await page.getByRole("button",{name:"关闭右侧抽屉"}).click();
      assert.equal(await input.inputValue(),"x".repeat(60));
      console.log("PASS quote across window, attachment, draft retained");
    }
    assert.deepEqual(errors,[]);assert.equal(writes,0);
  }finally{clearInterval(timer);await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;}).finally(()=>{server.closeAllConnections();server.close();});
