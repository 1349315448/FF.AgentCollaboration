import assert from "node:assert/strict";
import test from "node:test";
import {createServer} from "vite";

test("voice meter suppresses silence and noise, tracks real amplitude and resets without history",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try{
    const {microphoneLevel}=await server.ssrLoadModule("/src/services/voiceSession.ts");
    const signal=new Float32Array(2048);
    const level=amplitude=>microphoneLevel(signal.fill(amplitude));
    assert.equal(level(0),0);
    assert.equal(level(.003),0);
    assert.ok(level(.03)>0);
    assert.ok(level(.12)>level(.03));
    assert.equal(level(-.12),level(.12));
    assert.equal(level(1),1);
    assert.equal(level(0),0);
  }finally{await server.close();}
});
