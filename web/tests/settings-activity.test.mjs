import test from "node:test";
import assert from "node:assert/strict";
import {createServer} from "vite";

test("settings report category changes once, including mobile index and reopening",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {setSettingsActive,subscribeSettingsActivity}=await server.ssrLoadModule("/src/store/settingsActivity.ts");
    const events=[];
    const stop=subscribeSettingsActivity((active,category)=>events.push([active,category]));
    setSettingsActive(true,null);
    setSettingsActive(true,"general");
    setSettingsActive(true,"general");
    setSettingsActive(true,"engines");
    setSettingsActive(true,"general");
    setSettingsActive(false,null);
    setSettingsActive(true,"general");
    stop();
    setSettingsActive(false,null);
    assert.deepEqual(events,[[false,null],[true,null],[true,"general"],[true,"engines"],[true,"general"],[false,null],[true,"general"]]);
  } finally { await server.close(); }
});
