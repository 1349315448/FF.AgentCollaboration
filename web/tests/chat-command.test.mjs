import assert from "node:assert/strict";
import test from "node:test";
import {createServer} from "vite";

test("chat commands have one topic owner and no fallback dispatch",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {bindChatComposer,composeChat}=await server.ssrLoadModule("/src/services/chatCommands.ts");
    const {openChatRecipient,navigation}=await server.ssrLoadModule("/src/services/navigation.ts");
    const calls=[];
    const command={kind:"recipient",keys:["agent"]};
    assert.equal(composeChat("A",command),false);
    const stale=bindChatComposer({topic:"A",accept:()=>assert.fail("stale receiver")});
    const release=bindChatComposer({topic:"B",accept:c=>{calls.push(c);return c.kind!=="reply";}});
    stale();
    assert.equal(composeChat("A",command),false);
    assert.equal(composeChat("B",{...command,kind:"reply",postId:"id",sender:"A",summary:"text"}),false);
    assert.equal(composeChat("B",command),true);
    assert.deepEqual(calls.map(c=>c.kind),["reply","recipient"]);
    let rejected=0;
    navigation.switchTopic=async()=>{};
    assert.equal(await openChatRecipient("B",command.keys,()=>rejected++),true);
    navigation.switchTopic=async()=>{release();};
    assert.equal(await openChatRecipient("B",command.keys,()=>rejected++),false);
    assert.equal(rejected,1);
    assert.equal(calls.length,3);
    assert.equal(composeChat("B",command),false);
  }finally{await server.close();}
});
