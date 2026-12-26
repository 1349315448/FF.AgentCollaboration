import assert from "node:assert/strict";
import test from "node:test";
import {createServer} from "vite";

test("settings has one live receiver and rejects unknown or unbound requests",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {bindSettingsOpener,openSettings}=await server.ssrLoadModule("/src/store/settingsActivity.ts");
    const calls=[];
    assert.equal(openSettings(),false);
    const release=bindSettingsOpener(target=>calls.push(["desktop",target]));
    assert.equal(openSettings(),true);
    const detach=bindSettingsOpener(target=>calls.push(["mobile",target]));
    release();
    assert.equal(openSettings("devices"),true);
    assert.equal(openSettings("secrets"),false);
    detach();
    assert.equal(openSettings("devices"),false);
    assert.deepEqual(calls,[["desktop",undefined],["mobile","devices"]]);
  } finally { await server.close(); }
});
