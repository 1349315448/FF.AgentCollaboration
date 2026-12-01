const assert=require("node:assert/strict");
const {execFileSync}=require("node:child_process");
const path=require("node:path");
const agentCommand=require("./agent_cli.cjs");

module.exports=async function checkWorkstationEffects(page,{base,topic,members}) {
  const [first,attention,offline,leader]=members;
  const grants=JSON.parse(process.env.FF_PRODUCTIZATION_GRANTS);
  const chat=page.getByRole("region",{name:"小组群聊"});
  const overview=page.getByRole("region",{name:"工位总览",exact:true});
  const card=id=>overview.locator('[data-workstation="'+id+'"]');
  const layer=page.locator(".workstation-fx-layer");
  const chatUrl=base+"/api/topics/"+topic+"/chat";
  const send=(from,args)=>agentCommand(process.env.FF_PRODUCTIZATION_HOST,base,grants[from],"send_to_agent",args);
  const delivered=id=>execFileSync(process.env.FF_PRODUCTIZATION_PYTHON,["-c",
    "import sqlite3,sys; db=sqlite3.connect(sys.argv[1]); db.execute(\"update inbox set state='delivered' where id=?\",(sys.argv[2],)); db.commit()",
    process.env.FF_PRODUCTIZATION_STATE,id],{windowsHide:true,timeout:7000});
  const sendChat=async (text,target,requestReply=false)=>{
    const response=await page.request.post(chatUrl,{data:{text,targets:[target],requestReply}});
    assert(response.ok(),await response.text());
    await chat.getByText(text,{exact:true}).waitFor();
    const rows=await (await page.request.get(chatUrl)).json();
    return rows.find(post=>post.text===text).receipts[0].id;
  };
  const center=async locator=>{
    const box=await locator.boundingBox();
    return [box.x+box.width/2,box.y+box.height/2];
  };
  const expectPoint=(actual,expected)=>assert(Math.hypot(actual[0]-expected[0],actual[1]-expected[1])<5,
    JSON.stringify({actual,expected}));

  await page.getByRole("group",{name:"工作区布局"}).getByRole("button",{name:"工位模式",exact:true}).click();
  await overview.waitFor();
  await page.emulateMedia({reducedMotion:"no-preference"});
  const halo=card(first).locator(".monitor-led-halo");
  const sweep=card(first).locator(".office-code-sweep");
  assert.equal(await halo.evaluate(el=>getComputedStyle(el).animationName),"monitor-working-breathe");
  assert.equal(await card(attention).locator(".monitor-led-halo").evaluate(el=>getComputedStyle(el).animationName),"none");
  assert.equal(await card(offline).locator(".office-chair").getAttribute("data-away"),"true");
  assert.equal(await sweep.evaluate(el=>getComputedStyle(el).animationDuration),"2.2s");
  assert.equal(await sweep.evaluate(el=>el.getAnimations()[0].effect.getKeyframes()
    .every(frame=>Object.keys(frame).every(key=>["offset","computedOffset","easing","composite","transform","opacity"].includes(key)))),true);
  await page.mouse.move(0,0);
  await page.evaluate(()=>{
    window.officeFlights=[];
    const observer=new MutationObserver(records=>{
      for (const {addedNodes} of records) for (const node of addedNodes) {
        if (!node.matches?.(".workstation-fx-flight,.workstation-fx-ring")) continue;
        const motion=node.getAnimations()[0], kind=node.dataset.effect;
        const part=node.matches(".workstation-fx-ring")?"ring":"flight";
        const {duration}=motion.effect.getTiming();
        const positions=part==="flight" ? motion.effect.getKeyframes().map(frame=>
          frame.transform.match(/translate\((-?[\d.]+)px,\s*(-?[\d.]+)px\)/).slice(1).map(Number)) : [];
        window.officeFlights.push({kind,part,duration,positions,pointer:getComputedStyle(node).pointerEvents});
        if (window.officeFreeze===kind+"-"+part) {
          window.officeFreeze="";
          motion.pause();
          motion.currentTime=duration*.15;
        }
      }
    });
    observer.observe(document.body,{childList:true,subtree:true});
  });
  const shots=process.env.FF_WORKSTATION_FX_SHOTS;
  const arm=async (kind,part)=>page.evaluate(value=>{window.officeFreeze=value;},kind+"-"+part);
  const count=()=>page.evaluate(()=>window.officeFlights.length);
  async function flight(kind,duration,file) {
    const node=page.locator('.workstation-fx-flight[data-effect="'+kind+'"]');
    await node.waitFor();
    const frame=await page.evaluate(()=>window.officeFlights.at(-1));
    assert.equal(frame.kind,kind);
    assert.equal(frame.part,"flight");
    assert.equal(frame.duration,duration);
    assert.equal(frame.pointer,"none");
    assert.equal(await page.locator(".chat-envelope-flight").count(),0);
    if (shots&&file) await page.screenshot({path:path.join(shots,file+".png")});
    if (kind!=="result") await arm(kind,"ring");
    await node.evaluate(el=>el.getAnimations()[0].play());
    return frame.positions;
  }
  async function ring(kind,duration,file) {
    const node=page.locator('.workstation-fx-ring[data-effect="'+kind+'"]');
    await node.waitFor();
    assert.deepEqual(await page.evaluate(()=>window.officeFlights.at(-1)),
      {kind,part:"ring",duration,positions:[],pointer:"none"});
    if (shots&&file) await page.screenshot({path:path.join(shots,file+".png")});
    await node.evaluate(el=>el.getAnimations()[0].play());
    await layer.waitFor({state:"detached"});
  }
  const screen=id=>card(id).locator(".desk-screen");
  const flag=id=>card(id).locator("[data-cubicle-flag-anchor]");
  const fromBank=await card(first).locator("xpath=..").boundingBox(), toBank=await card(leader).locator("xpath=..").boundingBox();
  const scale=fromBank.width/668;
  const depth=([x,y])=>-x+y*.5;
  const back=box=>depth([box.x+150*scale,box.y+74*scale]);
  const crossesAisle=positions=>positions.some(point=>depth(point)>back(fromBank)+136*1.25*scale && depth(point)<back(toBank));
  await arm("leader","flight");
  await card(leader).locator(".desk-bubble-open").hover();
  await card(leader).getByRole("button",{name:"更多工位操作"}).click();
  await card(leader).getByRole("button",{name:"设为组长",exact:true}).click();
  await page.getByRole("dialog",{name:"移交话题组长"}).getByRole("button",{name:"确认",exact:true}).click();
  const flags=await flight("leader",480,"leader-midflight");
  expectPoint(flags[0],await center(flag(first)));
  expectPoint(flags.at(-1),await center(flag(leader)));
  assert(crossesAisle(flags));
  assert(Math.abs((flags[0][1]+flags.at(-1)[1])/2-flags[8][1]-34)<.1);
  await ring("leader",320);

  await arm("dispatch","flight");
  const userTask=await sendChat("验收：请从当前工位回传结果",leader,true);
  const toAgent=await flight("dispatch",440,"dispatch-midflight");
  const chatBox=await chat.boundingBox();
  expectPoint(toAgent[0],[chatBox.x+chatBox.width-4,chatBox.y+chatBox.height*.36]);
  expectPoint(toAgent.at(-1),await center(screen(leader)));
  await ring("dispatch",300,"dispatch-ripple");
  delivered(userTask);
  const afterDispatch=await count();
  send(leader,{target:"@工作台用户",message:"验收：进度回执",replyTo:userTask,finalReply:false});
  await chat.getByText("验收：进度回执",{exact:true}).waitFor();
  assert.equal(await count(),afterDispatch);
  await arm("result","flight");
  send(leader,{target:"@工作台用户",message:"验收：组长最终结果",replyTo:userTask,finalReply:true});
  const toChat=await flight("result",440);
  expectPoint(toChat[0],await center(screen(leader)));
  expectPoint(toChat.at(-1),toAgent[0]);
  await layer.waitFor({state:"detached"});

  await arm("dispatch","flight");
  const task=send(leader,{target:first,message:"验收：格子间发给格子间",supersedePrevious:false});
  const between=await flight("dispatch",440);
  expectPoint(between[0],await center(screen(leader)));
  expectPoint(between.at(-1),await center(screen(first)));
  assert(crossesAisle(between));
  await ring("dispatch",300);
  delivered(task.id);
  await arm("result","flight");
  send(first,{target:leader,message:"验收：组员向组长交付",replyTo:task.id,finalReply:true});
  const toLeader=await flight("result",440,"result-midflight");
  expectPoint(toLeader[0],await center(screen(first)));
  expectPoint(toLeader.at(-1),await center(screen(leader)));
  assert(crossesAisle(toLeader));
  await layer.waitFor({state:"detached"});
  const beforeRefresh=await count();
  await page.evaluate(()=>refresh());
  assert.equal(await count(),beforeRefresh);

  const canvas=overview.locator(".workstation-canvas");
  const bounds=await canvas.boundingBox();
  const controls=overview.getByRole("group",{name:"工位画布缩放"});
  await arm("dispatch","flight");
  await sendChat("验收：拖动开始时清理飞行",attention);
  await layer.waitFor();
  await page.mouse.move(bounds.x+6,bounds.y+6);
  await page.mouse.down();
  await layer.waitFor({state:"detached"});
  const duringDrag=await count();
  await sendChat("验收：拖动中不创建飞行",attention);
  assert.equal(await count(),duringDrag);
  await page.mouse.move(bounds.x+39,bounds.y+24,{steps:4});
  await page.mouse.up();

  const [screenX,screenY]=await center(screen(attention));
  const beforeZoom=await page.locator(".office-room").evaluate(node=>node.style.transform);
  await page.mouse.move(screenX,screenY);
  await page.mouse.wheel(0,-135);
  await page.waitForFunction(value=>document.querySelector(".office-room").style.transform!==value,beforeZoom);
  await arm("dispatch","flight");
  await sendChat("验收：平移和缩放后仍命中屏幕",attention);
  const zoomedPath=await flight("dispatch",440);
  expectPoint(zoomedPath.at(-1),await center(screen(attention)));
  const ripple=page.locator('.workstation-fx-ring[data-effect="dispatch"]');
  await ripple.waitFor();
  const [rx,ry]=await center(ripple);
  expectPoint([rx,ry],await center(card(attention).locator(".cubicle-desk-reflection")));
  await page.mouse.wheel(0,120);
  await layer.waitFor({state:"detached"});
  await controls.getByRole("button",{name:"适应画面"}).click();

  await arm("dispatch","flight");
  await sendChat("验收：播放时切到减少动态效果",attention);
  await layer.waitFor();
  await page.emulateMedia({reducedMotion:"reduce"});
  await layer.waitFor({state:"detached"});
  assert.equal(await halo.evaluate(el=>getComputedStyle(el).animationName),"none");
  assert.equal(await sweep.evaluate(el=>getComputedStyle(el).animationName),"none");
  const resting=await count();
  await sendChat("验收：减少动态效果静默",attention);
  assert.equal(await count(),resting);

  await page.emulateMedia({reducedMotion:"no-preference"});
  await page.evaluate(()=>{
    Object.defineProperty(document,"visibilityState",{configurable:true,value:"hidden"});
    document.dispatchEvent(new Event("visibilitychange"));
  });
  assert.equal(await halo.evaluate(el=>getComputedStyle(el).animationPlayState),"paused");
  await sendChat("验收：后台静默",attention);
  await page.evaluate(()=>{
    delete document.visibilityState;
    document.dispatchEvent(new Event("visibilitychange"));
  });
  assert.equal(await count(),resting);
  await arm("dispatch","flight");
  await sendChat("验收：离开总览会清理飞行层",attention);
  await layer.waitFor();
  await card(first).locator(".workstation-open").click();
  await layer.waitFor({state:"detached"});
  await page.getByRole("navigation",{name:"工位切换"}).getByRole("button",{name:/返回工位/}).click();
  await overview.waitFor();
  const modes=page.getByRole("group",{name:"工作区布局"});
  await modes.getByRole("button",{name:"多窗口",exact:true}).click();
  await sendChat("验收：多窗口继续使用原信封动效",attention);
  const envelope=page.locator(".chat-envelope-flight");
  await envelope.waitFor();
  assert.equal(await layer.count(),0);
  await envelope.waitFor({state:"detached"});
  await modes.getByRole("button",{name:"工位模式",exact:true}).click();
  await overview.waitFor();
  await page.emulateMedia({reducedMotion:"reduce"});
  console.log("PASS leader 480/320ms, dispatch 440/300ms, result 440ms, real routes, transformed anchors/ripple, drag/zoom cleanup, reduced motion/background, legacy envelope in tiles");
};
