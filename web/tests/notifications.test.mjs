import assert from "node:assert/strict";
import test from "node:test";
import {createServer} from "vite";

test("notice sources preserve independent actions, mute state and FIFO toasts",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try{
    const store=await server.ssrLoadModule("/src/store/notifications.ts");
    const {toast}=await server.ssrLoadModule("/src/services/feedback.ts");
    const ids=()=>store.currentNotices().map(item=>item.id);
    let changes=0;
    const unsubscribe=store.subscribeNotices(()=>changes++);
    const task={id:"card",kind:"approval",sticky:true,title:"Review"};
    store.syncScopedNotices("workbench",[task]);
    toast("first");toast("second","success");
    const first=store.currentToast();
    store.pushNotice({id:"action",kind:"warning",title:"Retry",onAction:()=>{}});
    store.syncScopedNotices("other",[{...task,id:"other"}]);
    store.syncScopedNotices("workbench",[]);
    assert(!ids().includes("card") && ids().includes("action") && ids().includes("other"));
    assert.equal(store.currentToast(),first);
    store.dismissNotice(first.id);
    assert.equal(store.currentToast().title,"second");
    store.muteNotice("card");
    store.syncScopedNotices("workbench",[task,{...task,id:"new"}]);
    assert(!ids().includes("card") && ids().includes("new"));
    store.finishFlash(["action","new"]);
    assert(!ids().includes("action") && ids().includes("new"));
    unsubscribe();
    const count=changes;
    store.dismissNotice("other");
    assert(count>0 && changes===count);
  }finally{await server.close();}
});
