import assert from "node:assert/strict";
import test from "node:test";
import { createServer } from "vite";

test("same chat payload keeps rows but never masks edits, removal or approval changes",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try{
    const {stablePage,sameRows}=await server.ssrLoadModule("/src/components/chat/chatHistory.ts");
    const old=[{id:"a",text:"one"},{id:"b",confirmation:{canDecide:true}},{id:"c",receipts:[{work:"working"}]}];
    const clone=structuredClone(old);
    assert.equal(sameRows(old,stablePage(old,clone)),old);
    clone[1].confirmation.canDecide=false;
    clone[2].receipts[0].work="completed";
    const current=sameRows(old,stablePage(old,clone));
    assert.equal(current[0],old[0]);
    assert.equal(current[1],clone[1]);
    assert.equal(current[2],clone[2]);
    assert.deepEqual(stablePage(old,[clone[1]]),[clone[1]]);
    const {redundantClockFrame}=await server.ssrLoadModule("/src/store/frameClock.ts");
    const start={windows:[{workingMs:500,workingSince:new Date(0).toISOString(),agent:{id:"A"},inbox:[]}],topics:[]};
    const next=structuredClone(start);
    next.windows[0].workingMs=700;
    assert.equal(redundantClockFrame(start,next,900),true);
    for(const patch of [{workingMs:1200},{workingSince:null},{workingMs:200},{inbox:[{id:"1"}]},
      {agent:{id:"B"}},{terminal:"new"},{permission:false}]){
      assert.equal(redundantClockFrame(start,{...next,windows:[{...next.windows[0],...patch}]},900),false);
    }
    assert.equal(redundantClockFrame(start,{...next,topics:[{id:"B"}]},900),false);
  }finally{await server.close();}
});
