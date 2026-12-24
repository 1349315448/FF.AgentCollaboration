import {useEffect,useRef,useState} from "react";
import {createPortal} from "react-dom";
import {request} from "../../services/api";
import {pageId} from "../../services/workbenchPage";
import "./dshUsage.css";

interface Usage {
  input:number; hits:number; miss:number; writes:number; output:number; calls:number;
  partial:boolean; known:boolean; cost?:number|null;
}
interface Step {turn:number;step:number;tokens:number}
interface Controls {mode:string;steps:number;recall:boolean}
interface Report {
  controls?:Controls;turnSteps?:number;
  contextBreakdown?:{systemTokens:number;toolsTokens:number;messageTokens:number};
  turnTools?:{calls:number;results:number;bytes:number};
  available:boolean; session?:Usage;turn?:Usage;today?:Usage;
  rates:{model?:string;peak:boolean;usage:Usage}[];recent:Step[];top:Step[];
}
const number=(n:number)=>n.toLocaleString("zh-CN");
const ratio=(u?:Usage)=>u?.known && u.input ? (100*u.hits/u.input).toFixed(1)+"%" : "不可用";
const money=(u:Usage)=>u.cost==null?"不可用":"¥"+u.cost.toFixed(8).replace(/0{1,6}$/,"");
const stepName=(s:Step)=>"第 "+s.turn+" 轮 · 步骤 "+s.step;

function Totals({name,u}:{name:string;u?:Usage}){
  return <section><strong>{name}</strong>{u ? <>
    <div>输入 {number(u.input)} · 输出 {number(u.output)} · {u.partial?"已记录 ":""}{u.calls} 次模型调用</div>
    <div>命中率 {ratio(u)}{u.known && <> · 命中 {number(u.hits)} · 未命中 {number(u.miss)}（含写入 {number(u.writes)}）</>}</div>
    <div>预估 {money(u)}{u.partial && " · 明细不完整"}</div>
  </> : <div>暂无用量数据</div>}</section>;
}

function ControlForm({id,value,saved,custom}:{custom:boolean;id:string;value:Controls;saved:(v:Controls)=>void}){
  const [mode,setMode]=useState(custom?"custom":value.mode);
  const [steps,setSteps]=useState(String(value.steps||8));
  const [saving,setSaving]=useState(false);
  const [note,setNote]=useState("");
  async function save(){
    setSaving(true);
    try {
      const v=await request<Controls>("/windows/"+id+"/dsh-controls",{
        method:"PUT",body:{mode,steps:mode==="custom"?Number(steps):0},headers:{"X-FF-View":pageId}
      });
      saved(v);
      setNote("已保存，下次请求生效");
    } catch(error){setNote(String(error));}
    finally{setSaving(false);}
  }
  return <section>
    <div className="dsh-controls">
      <label>本窗口节流 <select disabled={saving} value={mode} onChange={e=>{setMode(e.target.value);setNote("");}}>
        <option value="standard">标准（不提醒）</option><option value="economy">8 步提醒</option>
        <option value="custom">自定义提醒步数</option></select></label>
      {mode==="custom" && <label>提醒步数（1–200） <input type="number" min={1} max={200} value={steps}
        disabled={saving} onChange={e=>{setSteps(e.target.value);setNote("");}}/></label>}
      <button type="button" disabled={saving} onClick={save}>保存</button>
    </div>
    <div role="status">{note}</div>
    <p>开启后提示 DSH 复用结果，达到步数提醒检查进度。不会强制中断或改变审批。</p>
  </section>;
}

export function DshUsage({id,running}:{id:string;running:boolean}){
  const [data,setData]=useState<Report>();
  const [open,setOpen]=useState(false);
  const [custom,setCustom]=useState(false);
  const [saving,setSaving]=useState(false);
  const [error,setError]=useState("");
  const version=useRef(0);
  async function save(delta:Partial<Controls>){
    setSaving(true);
    setError("");
    try {
      const controls=await request<Controls>("/windows/"+id+"/dsh-controls",{
        method:"PUT",body:delta,headers:{"X-FF-View":pageId}
      });
      version.current++;
      setData(old=>old && {...old,controls});
    }catch(e){setError(String(e));}
    finally{setSaving(false);}
  }
  const dialog=useRef<HTMLDialogElement>(null);
  useEffect(()=>{
    const controller=new AbortController();
    let timer:number|undefined,loading=false;
    async function refresh(){
      if(loading) return;
      loading=true;
      const before=version.current;
      try {
        const result=await request<Report>("/windows/"+id+"/dsh-usage",{
          headers:{"X-FF-View":pageId},signal:controller.signal
        });
        if(!controller.signal.aborted && before===version.current) setData(result);
      } catch {if(!controller.signal.aborted) setData({available:false} as Report);}
      loading=false;
      if((running || open) && !controller.signal.aborted && !document.hidden) timer=window.setTimeout(refresh,5000);
    }
    function resume(){window.clearTimeout(timer);if(!document.hidden) void refresh();}
    resume();
    document.addEventListener("visibilitychange",resume);
    return ()=>{controller.abort();window.clearTimeout(timer);document.removeEventListener("visibilitychange",resume);};
  },[id,running,open]);
  useEffect(()=>{if(open) dialog.current?.showModal();},[open]);
  const controls=data?.controls;
  const showTurn=!data?.session?.known && data?.turn?.known && data.turn.input>0;
  const context=data?.contextBreakdown, tools=data?.turnTools;
  const warning=data?.controls && data.controls.steps>0 && (data.turnSteps??0)>=data.controls.steps;
  const max=Math.max(1,...(data?.recent??[]).map(x=>x.tokens));
  return <>
    {controls && <div className="dsh-quick">
      <select aria-label="DSH 会话策略" title="独立问题按需切换会话，续办保留上下文" disabled={saving}
        value={controls.recall===false?"keep":"auto"} onChange={e=>void save({recall:e.target.value==="auto"})}>
        <option value="auto">按需召回</option><option value="keep">沿用会话</option>
      </select>
      <select aria-label="DSH 步数提醒" disabled={saving} value={controls.mode} onChange={e=>{
        if(e.target.value==="edit"){setCustom(true);setOpen(true);}
        else void save({mode:e.target.value});
      }}>
        <option value="standard">不提醒</option>
        <option value="economy">8 步提醒</option>
        {controls.mode==="custom"&&<option value="custom" disabled>{controls.steps} 步提醒</option>}
        <option value="edit">自定义…</option>
      </select>
      {error&&<button className="text-button danger" title={error} onClick={()=>setOpen(true)}>未保存</button>}
    </div>}
    <button className="text-button dsh-meter" type="button" aria-haspopup="dialog"
      title={(warning?"已达提醒步数 · ":"")+(showTurn?"本会话缺少完整缓存明细，显示本轮命中率":"本会话缓存命中率 · 查看 DSH 用量")}
      onClick={()=>setOpen(true)}>{warning && <span className="dsh-alert" role="img" aria-label="已达提醒步数">!</span>}{showTurn?"本轮 "+ratio(data?.turn):"命中 "+(data?ratio(data.session):"…")}</button>
    {open && createPortal(<dialog className="dsh-report" ref={dialog} aria-label="DSH 用量" onClose={()=>{setOpen(false);setCustom(false);}}>
      <header><strong>DSH 用量</strong><button type="button" className="text-button" onClick={()=>dialog.current?.close()}>关闭</button></header>
      <div className="dsh-scroll">
        {error && <p role="alert">{error}</p>}
        <p>按需召回会在长任务结束后为独立问题新开会话，保留历史。续办和审批沿用原会话。选「沿用会话」关闭自动切换和知识提示。</p>
        {data?.controls && <ControlForm key={id} custom={custom} id={id} value={data.controls}
          saved={controls=>{version.current++;setData(old=>old && {...old,controls});}}/>}
        {!data?.available ? <p>{data?"暂无可用的 DSH 用量数据":"正在读取用量…"}</p> : <>
          <div className="dsh-totals"><Totals name="本轮" u={data.turn}/><Totals name="本会话" u={data.session}/>
            <Totals name="本会话今日" u={data.today}/></div>
          <h3>本轮工具 · {data.turnSteps} 个模型步骤{warning && " · 已达提醒步数"}</h3>
          {tools ? <div>工具调用 {tools.calls} 次 · 回包 {tools.results} 个 · 内容 {number(tools.bytes)} 字节</div> : "暂无工具统计"}
          <h3>当前上下文构成估算 · Token</h3>
          {context ? <div>系统 {number(context.systemTokens)} · 工具定义 {number(context.toolsTokens)} · 对话 {number(context.messageTokens)}</div> : "暂无估算"}
          <h3>预估费用 · 本会话</h3>
          {data.rates.map((r,i)=><div className="dsh-row" key={i}><span>{r.model||"未知模型"} · {r.peak?"高峰":"空闲"} · {r.usage.calls} 次</span><b>{money(r.usage)}</b></div>)}
          <p>按 DeepSeek 公开价估算，第三方接口也按同名模型折算。北京时间周一至周五 9–12 时、14–18 时按高峰价，未校正法定节假日，可能高估。以实际账单为准。</p>
          <h3>高消耗步骤 · Token</h3>
          {data.top.map(s=><div className="dsh-row" key={stepName(s)}><span>{stepName(s)}</span><b>{number(s.tokens)}</b></div>)}
          <h3>最近步骤 · 从早到晚</h3>
          <div className="dsh-bars">{data.recent.map(s=><div key={stepName(s)} title={stepName(s)+" · "+s.tokens}>
            <span style={{height:Math.max(2,64*s.tokens/max)}}/><small>{s.turn}.{s.step}</small></div>)}</div>
          <p>今日按北京时间统计。仅记录接入后的步骤，不含历史回放。未提供缓存读取量时，命中率和费用不可用。</p>
        </>}
      </div>
    </dialog>,document.body)}
  </>;
}
