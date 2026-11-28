import assert from "node:assert/strict";
import test from "node:test";
import { createServer } from "vite";

test("chat merges group and direct user routes by node and keeps distinct destination groups", async () => {
  const server = await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {chatTargets} = await server.ssrLoadModule("/src/components/chat/chatModel.ts");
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
