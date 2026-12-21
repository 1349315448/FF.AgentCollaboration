import {join} from "node:path";

// Only committed numeric usage reaches the ledger. Seed events are not live calls.
export const name="ff-dsh-usage";
export const inject=["sessionProjections"];
const count=n=>Number.isSafeInteger(n)&&n>=0;
const buckets=v=>[v.uncachedInputTokens,v.cacheReadTokens,v.cacheWriteTokens,v.outputTokens];

export async function apply(ctx,{root,session}) {
  let db;
  const unavailable=()=>ctx.logger.warn("FF DSH usage unavailable");
  try {
    const {DatabaseSync}=await import("node:sqlite");
    db=new DatabaseSync(join(root,"dsh-usage.sqlite"));
    ctx.on("dispose",()=>db.close());
    db.exec(`
      PRAGMA busy_timeout=150;
      PRAGMA journal_mode=WAL;
      CREATE TABLE IF NOT EXISTS totals(session TEXT PRIMARY KEY,seq INTEGER,turn INTEGER,
        uncached INTEGER,hits INTEGER,writes INTEGER,output INTEGER);
      CREATE TABLE IF NOT EXISTS samples(session TEXT,seq INTEGER,turn INTEGER,step INTEGER,attempt INTEGER,
        at INTEGER,model TEXT,uncached INTEGER,hits INTEGER,writes INTEGER,output INTEGER,known INTEGER,
        PRIMARY KEY(session,turn,step,attempt),UNIQUE(session,seq));
      CREATE INDEX IF NOT EXISTS samples_time ON samples(session,at);
    `);
    const total=db.prepare(`INSERT INTO totals VALUES(?,?,?,?,?,?,?)
      ON CONFLICT(session) DO UPDATE SET seq=excluded.seq,turn=excluded.turn,
      uncached=excluded.uncached,hits=excluded.hits,writes=excluded.writes,output=excluded.output
      WHERE excluded.seq>totals.seq`);
    const sample=db.prepare(`INSERT INTO samples VALUES(?,?,?,?,?,?,?,?,?,?,?,?)
      ON CONFLICT(session,turn,step,attempt) DO UPDATE SET seq=excluded.seq,
      uncached=excluded.uncached,hits=excluded.hits,writes=excluded.writes,output=excluded.output,
      known=excluded.known WHERE excluded.seq>samples.seq`);
    let attempt=0,projection;
    ctx.sessionProjections.onChanged((s,key,value,seq)=>{
      if(s.id===session && key==="tokenUsage") projection={seq,value};
    });
    ctx.on("session/event",(s,{type,data,seq,time})=>{
      if(s.id!==session || !count(seq)) return;
      if(type==="step/start"){attempt=0;return;}
      if(type==="llm/retry-started"){attempt=seq;return;}
      const start=type==="turn/start";
      if(!start && type!=="assistant/message" && type!=="assistant/attempt") return;
      if(!count(data.turn)||!count(time)) return;
      try {
        const current=projection?.seq===seq?projection.value:ctx.sessionProjections.snapshot(s,["tokenUsage"]).values.tokenUsage;
        if(!current || !buckets(current).every(count)) return;
        // DSH only emits request/context on route changes. Its public fold survives resume.
        const route=s.requestContext()?.model;
        const model=typeof route==="string" && /^[a-z0-9._-]{1,80}$/i.test(route)?route:null;
        const u=data.usage??data.stream?.findLast?.(x=>x.type==="usage")?.usage;
        const values=u && [u.inputTokens,u.cacheReadTokens??0,u.cacheWriteTokens??0,u.outputTokens];
        db.exec("BEGIN IMMEDIATE");
        if(total.run(session,seq,data.turn,...buckets(current)).changes && !start && count(data.step)){
          const valid=values?.every(count);
          sample.run(session,seq,data.turn,data.step,attempt,time,model,
            ...(valid?values:[null,null,null,null]),valid&&count(u.cacheReadTokens)?1:0);
        }
        db.exec("COMMIT");
      } catch {
        if(db.isTransaction) db.exec("ROLLBACK");
        unavailable();
      }
    });
  } catch { unavailable(); }
}
