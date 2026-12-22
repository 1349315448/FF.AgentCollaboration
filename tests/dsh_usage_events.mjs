import {apply} from "../src/FF.AgentCollaboration/Plugins/DeepSeek/usage.mjs";
import assert from "node:assert/strict";
import {DatabaseSync} from "node:sqlite";
import {join} from "node:path";

const root=process.argv[2],session=process.argv[3];
let change,event,dispose;
const ctx={on:(k,f)=>{if(k==="dispose")dispose=f;else event=f;},logger:{warn:()=>assert.fail("ledger")},
  sessionProjections:{onChanged:f=>change=f}};
const s={id:session,requestContext:()=>({model:"deepseek-v4-flash"})};
const time=Date.now(), totals=(n,h)=>({uncachedInputTokens:n,cacheReadTokens:h,cacheWriteTokens:n/5,outputTokens:0});
const send=(seq,type,usage,step=1)=>event(s,{type,seq,time,data:{turn:1,step,usage}});
await apply(ctx,{session,root});
function settle(seq,n,h,all,allHits,step){
  change(s,"tokenUsage",totals(all,allHits),seq);
  send(seq,"assistant/message",{inputTokens:n,cacheWriteTokens:n/5,cacheReadTokens:h,outputTokens:0},step);
}
settle(2,5,30,5,30);
settle(3,10,30,10,30);
send(4,"llm/retry-started");
settle(5,10,30,20,60);
settle(5,10,30,20,60);
dispose();
await apply(ctx,{session,root});
for(let step=2;step<=6;step++){
  settle(5+step,10,30,10*(step+1),30*(step+1),step);
}
dispose();
const db=new DatabaseSync(join(root,"dsh-usage.sqlite"));
assert.equal(db.prepare("select count(*) n from samples").get().n,7);
assert.equal(db.prepare("select sum(uncached) n from samples").get().n,70);
await apply(ctx,{session:"zero",root});
const zero={...s,id:"zero"};
change(zero,"tokenUsage",totals(10,0),1);
event(zero,{type:"assistant/message",seq:1,time,data:{turn:1,step:1,usage:{inputTokens:10,cacheReadTokens:0,outputTokens:0}}});
change(zero,"tokenUsage",totals(20,0),2);
event(zero,{type:"assistant/message",seq:2,time,data:{turn:1,step:2,usage:{inputTokens:10,outputTokens:0}}});
assert.deepEqual(db.prepare("select known from samples where session='zero' order by seq").all().map(x=>x.known),[1,0]);
dispose();
db.close();
console.log("PASS replacement, retry, repeated seq, reconnect, explicit zero vs missing");
