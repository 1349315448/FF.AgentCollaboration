import assert from "node:assert/strict";
import test from "node:test";
import { createServer } from "vite";

test("group links retain routing credentials and preview old and current links", async () => {
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {parseGroupShare,collaborationDecisionLabel,canWithdrawGroupApplication}=
      await server.ssrLoadModule("/src/services/permanentGroups.ts");
    const direct=new URL("ffcp://workbench.example:5190/share/token?window=abc&pin=trusted");
    assert.equal(parseGroupShare(direct.href).suggestedMember,"abc");
    direct.searchParams.set("ffGroup","开发组");
    direct.searchParams.set("ffPurpose","接口联调");
    direct.searchParams.set("ffMember","xyz");
    const preview=parseGroupShare(direct.href);
    assert.deepEqual([preview.name,preview.purpose,preview.transport,preview.suggestedMember],["开发组","接口联调","直连","xyz"]);
    assert.equal(new URL(preview.url).searchParams.get("pin"),"trusted");
    assert.equal(new URL(preview.url).searchParams.get("ffGroup"),"开发组");
    assert.equal(new URL(preview.url).searchParams.has("ffMember"),false);
    const rtc=parseGroupShare("ffcp://signal.example/signal/room?agent=Reviewer#join.secret");
    assert.equal(rtc.transport,"跨内网");
    assert.equal(rtc.name,"Reviewer");
    assert.equal(new URL(rtc.url).hash,"#join.secret");
    assert.equal(parseGroupShare("https://workbench.example/share/token"),null);
    assert.equal(parseGroupShare("ffcp://user:pass@workbench.example/share/token"),null);

    for (const [status,outgoing,incoming,withdraw] of [
      ["applying","等待对方审核","待审核",true], ["pending","等待对方审核","待审核",true],
      ["approved","对方已同意","已同意",false], ["rejected","对方已拒绝","已拒绝",false],
      ["revoked","已解除协作","已解除协作",false],
    ]) {
      assert.equal(collaborationDecisionLabel({status,requester:true}),outgoing);
      assert.equal(collaborationDecisionLabel({status,requester:false}),incoming);
      assert.equal(canWithdrawGroupApplication({status,requester:true}),withdraw);
      assert.equal(canWithdrawGroupApplication({status,requester:false}),false);
    }
    assert.equal(collaborationDecisionLabel({status:"approved",requester:true,needsInvitation:true}),
      "链接已过期，需对方重新分享链接");

    const {isOneWayClient,isOneWayProvider,groupDirectionLabel,approvedGroupRecipients}=
      await server.ssrLoadModule("/src/services/permanentGroups.ts");
    const clientGroup={id:"g1",topic:"t1",status:"approved",memberMode:"client",members:[],connected:true,
      policy:{nodeId:"n1"},remote:{topic:"rt",repliesOnly:false},recipients:[{key:"r1",name:"远端助手"}]};
    const providerGroup={id:"g2",topic:"t1",status:"approved",memberMode:"all",members:["w1"],connected:true,
      policy:{nodeId:"n2"},remote:{topic:"rt2",repliesOnly:true},recipients:[]};
    const legacyBi={id:"g3",topic:"t1",status:"approved",memberMode:"all",members:["w1"],connected:true,
      policy:{nodeId:"n3"},remote:{topic:"rt3",repliesOnly:false},recipients:[]};
    assert.equal(isOneWayClient(clientGroup),true);
    assert.equal(isOneWayProvider(providerGroup),true);
    assert.equal(groupDirectionLabel(clientGroup),"我接入");
    assert.equal(groupDirectionLabel(providerGroup),"我开放");
    assert.equal(groupDirectionLabel(legacyBi),"双向协作");
    assert.equal(approvedGroupRecipients([clientGroup],"t1","any-actor").length,1);
  } finally { await server.close(); }
});

test("overview isolates topics and history, deduplicates bidirectional connections and retains paused links",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {groupSections}=await server.ssrLoadModule("/src/components/federation/collaborationOverview.ts");
    const row=(id,status="approved",requester=false,topic="a")=>({id,topic,status,requester,remote:{name:id,members:[{name:"审阅员"}]}});
    const list=[row("同组"),row("同组"),row("历史1","revoked"),row("历史2","rejected"),row("另一组","approved",true,"b")];
    assert.equal(groupSections(list,"a","").current.length,1);
    assert.equal(groupSections(list,"a","历史").current.length,0);
    assert.equal(groupSections(list,"a","审阅").current.length,1);
    list.push(row("审批","pending"),row("申请","applying",true),row("撤回","pending",true),row("暂停","paused"));
    const result=groupSections(list,"a","");
    assert.deepEqual(Object.values(result).map(set=>set.map(g=>g.id)),[["审批"],["申请","撤回"],["同组","暂停"],["历史1","历史2"]]);
  } finally { await server.close(); }
});
