import {readFileSync} from "node:fs";
import {join} from "node:path";

// Admission refresh reads one window's settings. Never cancel an accepted tool or turn.
export function installEconomy(ctx,root,windowId){
  if(!/^[a-f0-9]{32}$/i.test(windowId)) return;
  const file=join(root,"dsh-controls",windowId+".json");
  const guidance=readFileSync(new URL("./economy.md",import.meta.url),"utf8").trim();
  // Stable within a mode: do not invalidate the cached prompt prefix on every step.
  ctx.systemPrompt.section({name:"ff-dsh-economy",order:900,interpolate:false,text(){
    try {
      const {mode,steps}=JSON.parse(readFileSync(file,"utf8"));
      if(mode!=="economy" && mode!=="custom") return "";
      if(!Number.isInteger(steps)||steps<1||steps>200) return "";
      return guidance+" 每轮达到 "+steps+" 步时检查进度，避免无效往返。";
    } catch(error){
      if(error.code!=="ENOENT") ctx.logger.warn("FF DSH controls unavailable");
      return "";
    }
  }});
}
