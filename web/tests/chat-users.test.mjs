import assert from "node:assert/strict";
import test from "node:test";
import { createServer } from "vite";

test("new delivery transitions and workstation activity remain independent of inbox reminders", async () => {
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {chatArrivals,deliveryLabel}=await server.ssrLoadModule("/src/components/chat/chatModel.ts");
    const {agentActivity,supervisionStatus}=await server.ssrLoadModule("/src/components/workspace/agentSupervision.ts");
    const view={agent:{id:"one",online:true},activity:"working",inbox:[{replyTo:"earlier",state:"pending"}]};
    assert.equal(supervisionStatus(view).supervision,"working");
    assert.equal(supervisionStatus(view).badge.label,"待验收");
    const stalled={...view,activity:"reading",inbox:[{state:"delivery_uncertain",stalledReason:"retry-limit"}]};
    assert.equal(supervisionStatus(stalled).supervision,"reading");
    assert.equal(supervisionStatus(stalled).badge.tone,"danger");
    assert.equal(agentActivity({...view,activity:"waking",agent:{online:false}}),"waking");
    assert.equal(agentActivity({...view,agent:{online:false}}),"offline");
    const offered={id:"old",target:"one",delivery:"cli_queued"};
    const pinned={id:"other",target:"two",delivery:"delivered"};
    const current={id:"post",topic:"topic",receipts:[offered,pinned]};
    const arrived={...offered,delivery:"delivered",deliveredBy:"batch-steer"};
    const updated={...current,receipts:[arrived,pinned]};
    assert.deepEqual(chatArrivals([current],[updated]),[{topic:"topic",receipt:arrived}]);
    assert.deepEqual(chatArrivals([updated],[updated]),[]);
    assert.deepEqual(chatArrivals([], [updated]),[]);
    assert.deepEqual(chatArrivals([current],[{...updated,replyTo:"earlier"}]),[]);
    assert.equal(deliveryLabel(pinned,agentActivity(view)),"已接收");
  } finally {
    await server.close();
  }
});

test("single and group peer activity reaches chat recipients and falls back on disconnect", async () => {
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {chatTargets}=await server.ssrLoadModule("/src/components/chat/chatModel.ts");
    const topic={id:"home",name:"本组",project:"/work",status:"active"};
    const remote={id:"direct",topicId:topic.id,nodeId:"peer",nodeName:"跨端",agentName:"远程助手",
      status:"approved",online:true,connected:true,activity:"working"};
    const group={id:"link",topic:topic.id,status:"approved",connected:true,policy:{nodeId:"peer-2"},remote:{topic:"partner"},
      recipients:[{key:"grouped",name:"协作助手",engine:"dsh",online:true,activity:"waiting"}]};
    const snapshot={topics:[topic],windows:[],federation:{remotes:[remote],groups:[group]}};
    const presence=()=>Object.fromEntries(chatTargets(snapshot,topic,[]).filter(row=>row.kind==="agent")
      .map(row=>[row.key,[row.activity,row.status]]));
    assert.deepEqual(presence(),{direct:["working","进行中"],grouped:["waiting","需要处理"]});
    remote.connected=false;
    delete group.recipients[0].activity;
    assert.deepEqual(presence(),{direct:["offline","断联"],grouped:["idle","在线"]});
  } finally {
    await server.close();
  }
});

test("member picker groups native, direct and partner agents by the owning topic and respects send scope", async () => {
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {chatTargets,groupLinks,deliveryLabel}=await server.ssrLoadModule("/src/components/chat/chatModel.ts");
    assert.equal(deliveryLabel({delivery:"pending"},"waking"),"正在唤醒");
    assert.equal(deliveryLabel({delivery:"pending"},"offline"),"等待上线");
    assert.equal(deliveryLabel({delivery:"delivered"},"waking"),"已接收");
    assert.equal(deliveryLabel({delivery:"delivered",deliveredBy:"steer"},"working"),"已追加到当前轮次");
    assert.equal(deliveryLabel({delivery:"delivered",deliveredBy:"batch"},"idle"),"已合并送达");
    assert.equal(deliveryLabel({delivery:"delivered",deliveredBy:"batch-steer"},"working"),"已合并追加");
    assert.equal(deliveryLabel({delivery:"cli_queued"},"working"),"已入 CLI 队列（对方工作中）");
    assert.equal(deliveryLabel({delivery:"cli_queued"},"waiting"),"已入 CLI 队列（对方工作中）");
    assert.equal(deliveryLabel({delivery:"cli_queued"},"idle"),"已入 CLI 队列，待执行");
    assert.equal(deliveryLabel({delivery:"offered",retryCount:2},"idle"),"自动重试中（2/3）");
    assert.equal(deliveryLabel({delivery:"pointer_sent",retryCount:3,stalledReason:"retry-limit"},"idle"),"滞留待重推");
    assert.equal(deliveryLabel({delivery:"cancelled",stalledReason:"retry-limit"},"idle"),"已撤回");
    const topic=(id,project)=>({id,name:id,status:"active",project,leaderWindowId:id+"-lead"});
    const home=topic("开发","/one"), other=topic("运维","/two"), partner=topic("联调","/one");
    const window=(group,id=group.leaderWindowId)=>({activity:"offline",agent:{id,name:id,topicId:group.id,engine:"codex"}});
    const capsule=(owner,id,status="approved")=>({id,topicId:owner.id,nodeId:"node",nodeName:"节点",groupName:"来源组",
      agentName:"同名协作者",status,online:true,connected:true});
    const team=owner=>({topic:owner.id,status:"approved",policy:{nodeId:"node"},remote:{topic:"peer"},
      recipients:[{key:owner.id+"-peer",engine:"codex",topic:"跨端组",name:"评审",online:true}],connected:true});
    const state={topics:[other,home,partner],windows:[window(other),window(home),window(partner),window(partner,"旁听")],
      groupLinks:[{first:home.id,second:partner.id,secondMode:"selected",secondMembers:[partner.leaderWindowId]}],
      federation:{remotes:[capsule(other,"outside"),capsule(home,"own"),capsule(home,"pending","pending")],
        groups:[team(other),team(home)]}};
    const agents=chatTargets(state,home,groupLinks(state,home)).filter(row=>row.kind==="agent");
    assert.deepEqual(agents.map(row=>row.project),["/one","/one","/one","/one","/one","/one","/two","/two","/two"]);
    const homeRows=agents.filter(row=>row.groupId.startsWith(home.id+"/"));
    assert.deepEqual(homeRows.map(row=>[row.groupName,row.key,!!row.linked]),[
      ["本组成员","own",true],["本组成员","开发-lead",false],
      ["协作小组","开发-peer",true],["协作小组","联调-lead",true]]);
    assert.deepEqual(agents.filter(row=>row.project==="/two").map(row=>[row.groupName,row.key]),[
      ["运维 · 成员","outside"],["运维 · 成员","运维-lead"],["运维 · 协作小组","运维-peer"]]);
    assert.deepEqual(new Set(agents.filter(row=>!row.referenceOnly).map(row=>row.key)),
      new Set(["开发-lead","own","联调-lead","开发-peer","运维-lead"]));
    assert(agents.find(row=>row.key==="旁听").referenceOnly);
    assert(!agents.some(row=>row.key==="pending"));
  } finally { await server.close(); }
});

test("chat merges group and direct user routes by node and keeps distinct destination groups", async () => {
  const server = await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {chatTargets} = await server.ssrLoadModule("/src/components/chat/chatModel.ts");
    const own={id:"home",name:"开发",status:"active",project:"D:/one"};
    const qa={id:"qa",name:"测试",status:"active",project:"D:/two"};
    const ops={id:"ops",name:"运维",status:"active",project:"D:/three"};
    const member=(group,id,activity)=>({activity,agent:{topicId:group.id,id,name:"同名",engine:"codex"}});
    const roster={topics:[own,qa,ops],windows:[member(qa,"a","idle"),member(ops,"b","idle"),
      member(own,"c","offline"),member(qa,"d","offline")]};
    assert.deepEqual(chatTargets(roster,own,[]).map(t=>[t.groupName,t.key]),[
      ["本组成员","c"],["测试 · 成员","a"],["测试 · 成员","d"],["运维 · 成员","b"]]);
    const topic = {id:"local",leaderWindowId:"leader"};
    const group = (id, remoteTopic, nodeId, connected=false) => ({
      id, topic:topic.id, status:"approved", connected, policy:{nodeId}, remote:{topic:remoteTopic},
      recipients:[{key:"user-"+id,link:id,name:"蓦然 · 用户",topic:remoteTopic,user:"蓦然"}]
    });
    const remote = (id,nodeId,connected=false) => ({
      id, nodeId, connected, topicId:topic.id, status:"approved", nodeName:"蓦然", agentName:"审阅", online:false
    });
    const federation = {
      groups:[group("borrowed","review","one"),group("team","review","one",true),group("tools","tools","one")],
      remotes:[remote("direct","one"),remote("same-name","two",true)],
      grants:[{id:"incoming",nodeId:"one",nodeName:"蓦然",windowId:"leader",status:"approved",paused:false,connected:false}],
      presence:{team:"unavailable",tools:"unavailable",direct:"online"}
    };
    const snapshot = {windows:[],federation};
    const users = () => chatTargets(snapshot,topic,[]).filter(candidate=>candidate.kind!=="agent");
    assert.deepEqual(users().map(({key,status})=>[key,status]),[
      ["user-team","在线"],["user-tools","在线"],["remote:same-name","在线"]
    ]);
    federation.groups[1].connected = false;
    federation.presence.direct = "offline";
    assert.equal(users().find(candidate=>candidate.detail.startsWith("review")).status,"对端离线");
    federation.presence.direct = "online";
    assert.equal(users().find(candidate=>candidate.detail.startsWith("review")).status,"在线");
    federation.groups = [];
    federation.remotes[0].connected = true;
    delete federation.presence.direct;
    assert.deepEqual(users().map(({key,status})=>[key,status]),[
      ["remote:direct","在线"],["remote:same-name","在线"]
    ]);
  } finally {
    await server.close();
  }
});

test("chat shortMessageId and isReplyToUser distinguish replies to the user from internal agent chatter", async () => {
  const server = await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {shortMessageId, isReplyToUser} = await server.ssrLoadModule("/src/components/chat/chatModel.ts");
    assert.equal(shortMessageId("a05601fa1234567890"), "a05601fa");
    assert.equal(shortMessageId("  221f98df  "), "221f98df");
    assert.equal(shortMessageId(""), "");
    assert.equal(shortMessageId(undefined), "");
    assert.equal(isReplyToUser({}, false, false, "我", ["工作台用户"]), true);
    assert.equal(isReplyToUser({}, false, false, "@全栈GPT、我", ["@全栈GPT", "我"]), true);
    assert.equal(isReplyToUser({kind:"human-in"}, false, false, "", []), true);
    assert.equal(isReplyToUser({}, false, false, "@全栈GPT", ["@全栈GPT"]), false);
    assert.equal(isReplyToUser({}, true, false, "@全栈GPT", ["@全栈GPT"]), false);
    assert.equal(isReplyToUser({}, false, true, "我", ["工作台用户"]), false);
  } finally {
    await server.close();
  }
});

test("formatTraceSummary and resolveTraceSummary keep hidden or cold list updates authoritative over cached detail", async () => {
  const server = await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {formatTraceSummary, resolveTraceSummary} = await server.ssrLoadModule("/src/components/chat/chatModel.ts");
    assert.equal(formatTraceSummary({available:false}), "终端详情已隐藏或不可用");
    assert.equal(formatTraceSummary({available:true, thoughtMs:50, toolCount:1, failedTools:1, hasAnswer:true}),
      "思考 50ms · 工具 1 次（1 项失败） · 含终端回复");
    assert.equal(formatTraceSummary({available:true, thoughtMs:2400, toolCount:3, failedTools:0, hasAnswer:false}),
      "思考 2.4s · 工具 3 次");
    assert.equal(formatTraceSummary({available:true}), "终端过程");
    const cachedLive = { summary: { available: true, live: true, sharedTurn: false, thoughtMs: 800, toolCount: 2, hasAnswer: true } };
    const hidden = resolveTraceSummary({ available: false, live: false, sharedTurn: true }, cachedLive);
    assert.equal(hidden.available, false);
    assert.equal(hidden.live, false);
    const cold = resolveTraceSummary({ available: true, live: false, thoughtMs: 800, toolCount: 2, hasAnswer: true }, cachedLive);
    assert.equal(cold.available, true);
    assert.equal(cold.live, false);
    assert.equal(cold.running, false);
    assert.equal(cold.latestLine, null);
    const liveRunning = {
      available: true, live: true, running: true,
      startedAtUtc: "2026-12-15T01:00:00.000Z",
      latestLine: "命令 · 进行中", latestKind: "tool", toolCount: 2
    };
    assert.equal(formatTraceSummary(liveRunning, Date.parse("2026-12-15T01:00:12.500Z")), "思考中 12s · 工具 2 次");
    assert.equal(formatTraceSummary(liveRunning, Date.parse("2026-12-15T01:01:05.000Z")), "思考中 1m05s · 工具 2 次");
    const finished = resolveTraceSummary(
      { available: true, live: true, running: false, thoughtMs: 3400, toolCount: 2, hasAnswer: true },
      { summary: liveRunning }
    );
    assert.equal(finished.running, false);
    assert.equal(finished.latestLine, null);
  } finally {
    await server.close();
  }
});

test("splitFollowupPrefix, canCancelPost, and isAllCancelled handle nested followups and withdrawal states", async () => {
  const server = await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {splitFollowupPrefix, canCancelPost, isAllCancelled} = await server.ssrLoadModule("/src/components/chat/chatModel.ts");
    assert.deepEqual(splitFollowupPrefix("【追加补充（原消息 31f5d717）：【追加补充（原消息 da8bd455）：旧文】】 新补充"), {
      followupOf: "31f5d717", body: "新补充"
    });
    assert.deepEqual(splitFollowupPrefix("普通消息"), { body: "普通消息" });
    const base = { receipts: [{ delivery: "pending" }] };
    assert.equal(canCancelPost(base, true, false), true);
    assert.equal(canCancelPost({ receipts: [{ delivery: "offered" }, { delivery: "delivered" }] }, true, false), true);
    assert.equal(canCancelPost({ receipts: [{ delivery: "delivered" }] }, true, false), false);
    assert.equal(canCancelPost({ receipts: [{ delivery: "cli_queued" }] }, true, false), false);
    assert.equal(canCancelPost(base, false, false), false);
    assert.equal(canCancelPost(base, true, true), false);
    assert.equal(isAllCancelled({ receipts: [{ delivery: "cancelled" }] }), true);
    assert.equal(isAllCancelled({ receipts: [{ delivery: "cancelled" }, { delivery: "delivered" }] }), false);
    assert.equal(isAllCancelled({ receipts: [] }), false);
  } finally {
    await server.close();
  }
});

test("canDispatchPost, formatFullDateTime, recentRecipientKeys, and groupRecentConversations support 3-column chat and send guard", async () => {
  const server = await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {canDispatchPost, formatFullDateTime, recentRecipientKeys, groupRecentConversations} =
      await server.ssrLoadModule("/src/components/chat/chatModel.ts");
    const valid = { id: "p1", topic: "t1", source: "workbench-user", kind: "post", canForward: true, receipts: [] };
    assert.equal(canDispatchPost(valid, "t1"), true);
    assert.equal(canDispatchPost(valid, "t2"), false);
    assert.equal(canDispatchPost({ ...valid, source: "agent" }, "t1"), false);
    assert.equal(canDispatchPost({ ...valid, kind: "system" }, "t1"), false);
    assert.equal(canDispatchPost({ ...valid, canForward: false }, "t1"), false);
    assert.equal(canDispatchPost({ ...valid, receipts: [{ id: "r1", target: "a1", delivery: "delivered" }] }, "t1"), false);

    assert.match(formatFullDateTime("2026-12-15T01:02:03.000Z"), /^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$/);
    assert.equal(formatFullDateTime("invalid"), "");

    const posts = [
      { id: "m1", topic: "t1", source: "workbench-user", sender: "工作台用户", text: "第一问", createdAt: "2026-12-15T01:00:00Z", attachments: [], receipts: [{ id: "r1", target: "a1", delivery: "delivered" }] },
      { id: "m2", topic: "t1", source: "agent", sender: "开发", text: "回复一", replyTo: "m1", createdAt: "2026-12-15T01:01:00Z", attachments: [], receipts: [] },
      { id: "m3", topic: "t1", source: "workbench-user", sender: "工作台用户", text: "已撤回", createdAt: "2026-12-15T01:02:00Z", attachments: [], receipts: [{ id: "r2", target: "a2", delivery: "cancelled" }] },
      { id: "m4", topic: "t1", source: "workbench-user", sender: "工作台用户", text: "第二问", createdAt: "2026-12-15T01:03:00Z", attachments: [], receipts: [{ id: "r3", target: "a2", delivery: "delivered" }, { id: "r4", target: "a3", delivery: "delivered" }] },
      { id: "m5", topic: "t1", source: "workbench-user", sender: "工作台用户", text: "第三问", createdAt: "2026-12-15T01:04:00Z", attachments: [], receipts: [{ id: "r5", target: "a4", delivery: "delivered" }] },
    ];
    assert.deepEqual(recentRecipientKeys(posts, 3), ["a4", "a2", "a3"]);
    const groups = groupRecentConversations(posts);
    assert.equal(groups.length, 3);
    assert.equal(groups[0].rootId, "m5");
    assert.equal(groups[2].rootId, "m1");
    assert.equal(groups[2].count, 2);
    assert.equal(groups[2].focusId, "m2");
  } finally {
    await server.close();
  }
});

test("only the latest bound receipt displays each shared turn", async () => {
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {traceOwners,chatOverview}=await server.ssrLoadModule("/src/components/chat/chatOverview.ts");
    const a={target:"one",name:"A",delivery:"delivered",work:"working",trace:{available:true,running:true,turnKey:"round"}};
    const post=(id,...receipts)=>({id,text:id,receipts,attachments:[]});
    const first=post("first",{...a,id:"1"});
    const next=post("next",{...a,id:"2",trace:null,work:"queued",delivery:"pending"});
    assert.deepEqual([...traceOwners([first,next])],["1"]);
    const later=post("later",{...a,id:"3"},{...a,id:"4",target:"two",name:"B"},
      {id:"5",target:"three",name:"C",delivery:"attachment_failed"});
    assert.deepEqual([...traceOwners([first,next,later])],["3","4"]);
    const presence=new Map([["one",{activity:"working"}],["two",{activity:"offline"}]]);
    assert.deepEqual(chatOverview([first,next,later],new Map()).liveTasks.map(t=>t.meta),["A、B"]);
    const {pending,liveTasks}=chatOverview([first,next,later],presence);
    assert.deepEqual(pending.map(p=>p.label),["C · 附件投递失败"]);
    assert.deepEqual(liveTasks.map(p=>p.post.id),["later"]);
    const other=post("other",{...a,id:"6",trace:{available:true,turnKey:"different",running:false}});
    assert.equal(traceOwners([first,other]).size,2);
    assert.equal(chatOverview([other],presence).liveTasks.length,0);
    assert.equal(chatOverview([first,next],new Map([["one",{activity:"offline"}]])).pending.length,0);
  } finally { await server.close(); }
});
