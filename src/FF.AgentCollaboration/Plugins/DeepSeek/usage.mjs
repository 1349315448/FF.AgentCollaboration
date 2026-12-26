import {installEconomy} from "./economy.mjs";
import {existsSync} from "node:fs";
import {join} from "node:path";

// Only committed numeric usage reaches the ledger. Seed events are not live calls.
export const name="ff-dsh-usage";
export const inject=["sessionProjections","systemPrompt"];
const count=n=>Number.isSafeInteger(n)&&n>=0;
const buckets=v=>[v.uncachedInputTokens,v.cacheReadTokens,v.cacheWriteTokens,v.outputTokens];

const ledgerVersion=1;
function checkLedger(db) {
  const {user_version:version}=db.prepare("PRAGMA user_version").get();
  if(version<0 || version>ledgerVersion) throw new Error("Unsupported DSH ledger version");
  const tables=new Set(db.prepare("SELECT name FROM sqlite_schema WHERE type='table' AND name NOT GLOB 'sqlite_*'").all().map(r=>r.name));
  if(tables.size && !tables.has("totals") && !tables.has("samples")) throw new Error("Unknown DSH ledger");
  // 旧版可能没有上下文或工具表。按位置写入的现存表必须保持原列顺序。
  const columns=db.prepare("SELECT name FROM pragma_table_info(?) ORDER BY cid");
  for(const [table,expected] of Object.entries({
    totals:"session,seq,turn,uncached,hits,writes,output",
    samples:"session,seq,turn,step,attempt,at,model,uncached,hits,writes,output,known",
    breakdown:"session,seq,system,tools,messages",
    tool_events:"session,seq,turn,at,bytes"
  })) {
    if(tables.has(table) && columns.all(table).map(r=>r.name).join(",")!==expected) throw new Error("Unknown DSH table");
  }
  return version;
}

function openLedger(DatabaseSync,path) {
  // 可写连接关闭前可能自动合并 WAL，先只读判版。
  if(existsSync(path+"-wal")) {
    const reader=new DatabaseSync(path,{readOnly:true});
    try { reader.exec("PRAGMA busy_timeout=150"); checkLedger(reader); }
    finally { reader.close(); }
  }
  const db=new DatabaseSync(path);
  try {
    db.exec("PRAGMA busy_timeout=150");
    checkLedger(db);
    db.exec("PRAGMA journal_mode=WAL; BEGIN IMMEDIATE");
    const version=checkLedger(db);
    db.exec(`
      CREATE TABLE IF NOT EXISTS totals(session TEXT PRIMARY KEY,seq INTEGER,turn INTEGER,
        uncached INTEGER,hits INTEGER,writes INTEGER,output INTEGER);
      CREATE TABLE IF NOT EXISTS samples(session TEXT,seq INTEGER,turn INTEGER,step INTEGER,attempt INTEGER,
        at INTEGER,model TEXT,uncached INTEGER,hits INTEGER,writes INTEGER,output INTEGER,known INTEGER,
        PRIMARY KEY(session,turn,step,attempt),UNIQUE(session,seq));
      CREATE TABLE IF NOT EXISTS breakdown(session TEXT PRIMARY KEY,seq INTEGER,system INTEGER,tools INTEGER,messages INTEGER);
      CREATE TABLE IF NOT EXISTS tool_events(session TEXT,seq INTEGER,turn INTEGER,at INTEGER,bytes INTEGER,
        PRIMARY KEY(session,seq));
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
    const breakdown=db.prepare(`INSERT INTO breakdown VALUES(?,?,?,?,?)
      ON CONFLICT(session) DO UPDATE SET seq=excluded.seq,system=excluded.system,tools=excluded.tools,
      messages=excluded.messages WHERE excluded.seq>=breakdown.seq`);
    const tool=db.prepare("INSERT OR IGNORE INTO tool_events VALUES(?,?,?,?,?)");
    if(version<ledgerVersion) db.exec(`PRAGMA user_version=${ledgerVersion}`);
    db.exec("COMMIT");
    return {db,total,sample,breakdown,tool};
  } catch(error) {
    try { if(db.isTransaction) db.exec("ROLLBACK"); }
    finally { db.close(); }
    throw error;
  }
}

export async function apply(ctx,{root,session,windowId}) {
  try { installEconomy(ctx,root,windowId); }
  catch { ctx.logger.warn("FF DSH controls unavailable"); }
  const unavailable=()=>ctx.logger.warn("FF DSH usage unavailable");
  try {
    const {DatabaseSync}=await import("node:sqlite");
    const {db,total,sample,breakdown,tool}=openLedger(DatabaseSync,join(root,"dsh-usage.sqlite"));
    ctx.on("dispose",()=>db.close());
    let attempt=0,projection;
    ctx.sessionProjections.onChanged((s,key,value,seq)=>{
      if(s.id!==session) return;
      if(key==="tokenUsage") projection={seq,value};
      if(key==="contextBreakdown" && value && [seq,value.systemTokens,value.toolsTokens,value.messageTokens].every(count)){
        try { breakdown.run(session,seq,value.systemTokens,value.toolsTokens,value.messageTokens); }
        catch { unavailable(); }
      }
    });
    ctx.on("session/event",(s,{type,data,seq,time})=>{
      if(s.id!==session || !count(seq)) return;
      if(type==="tool/call" || type==="tool/result"){
        if(!count(data.turn)||!count(time)) return;
        try {
          const bytes=type==="tool/call"?null:Buffer.byteLength(JSON.stringify(data.message.content));
          tool.run(session,seq,data.turn,time,bytes);
        } catch { unavailable(); }
        return;
      }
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
