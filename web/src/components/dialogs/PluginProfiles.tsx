import { useLayoutEffect, useRef } from "react";
import type { PluginProfile, ProfileSchema } from "../../services/plugins";
import type { SecretMetadata } from "../../services/secrets";
import type { Agent } from "../../store/workbenchStore";

export function PluginProfiles({ schema, rows, secrets, agents, change }: {
  schema: ProfileSchema;
  rows: PluginProfile[];
  secrets: SecretMetadata[];
  agents: Agent[];
  change: (next: PluginProfile[]) => void;
}) {
  const group = useRef<HTMLFieldSetElement>(null);
  const adding = useRef(false);
  useLayoutEffect(() => {
    if (!adding.current) return;
    adding.current = false;
    const last = group.current?.querySelector<HTMLDetailsElement>("details:last-of-type");
    if (last) {
      last.open = true;
      last.querySelector("input")?.focus();
      last.scrollIntoView({ block: "nearest" });
    }
  }, [rows.length]);

  return <fieldset ref={group} onInvalidCapture={event => {
    const details = (event.target as HTMLElement).closest("details");
    if (details) details.open = true;
  }}>
    <legend>{schema.label} · {rows.length}/64</legend>
    <small className="plugin-subtitle">为每套配置选择可用的 Agent。{schema.fields.some(f=>f.type==="secret") &&
      "请在「变量配置」保存对应项，并为 Agent 开启「允许访问变量配置」。"}</small>
    {rows.map((row, index) => {
      const update = (patch: Partial<PluginProfile>) =>
        change(rows.map((item, i) => i === index ? { ...item, ...patch } : item));
      const setField = (key:string,value:string|boolean) => {
        const values={...row.values};
        if(value==="") delete values[key];
        else values[key]=value;
        update({values});
      };
      const count = agents.filter(agent => row.allowedWindows.includes(agent.id)).length;
      const names=schema.fields.filter(f=>f.type==="secret" && (f.required||row.values[f.name])).map(f=>
        secrets.find(item=>item.kind===f.secretKind && item.id===row.values[f.name])?.name??"待绑定");
      return <details key={index} className="plugin-profile">
        <summary>{row.alias || "新配置"}<small>{[...names,count+" 个 Agent"].join(" · ")}</small></summary>
        <div className="plugin-profile-edit">
          <label className="ui-field">配置别名
            <input value={row.alias} required maxLength={64} placeholder="调用时使用的唯一名称"
              onChange={event => update({ alias: event.target.value })}/>
          </label>
          {schema.fields.map(field=>{
            const value=row.values[field.name];
            const items=secrets.filter(item=>item.kind===field.secretKind);
            return <div key={field.name} className="plugin-profile-field">
              <label className={field.type==="boolean"?"plugin-check":"ui-field"}>
                {field.label}{!field.required && "（可选）"}
                {field.type==="boolean" ? <input type="checkbox" checked={value===true}
                  onChange={event=>setField(field.name,event.target.checked)}/> :
                  field.type==="text" ? <input maxLength={1024} required={field.required} value={String(value??"")}
                    onChange={event=>setField(field.name,event.target.value)}/> :
                  <select required={field.required} value={String(value??"")}
                    onChange={event=>setField(field.name,event.target.value)}>
                    <option value="">{field.type==="secret"?field.secretKind==="file"?"选择文件密钥":"选择文本变量或密钥":"请选择"}</option>
                    {field.type==="secret" ? <>
                      {typeof value==="string" && !items.some(item=>item.id===value) &&
                        <option value={value}>已失效，请重新绑定</option>}
                      {items.map(item=><option value={item.id} key={item.id}>{item.name} · {item.projectPath?"本项目":"全局"}</option>)}
                    </> : field.options?.map(option=><option key={option}>{option}</option>)}
                  </select>}
              </label>
              {field.hint && <small>{field.hint}</small>}
            </div>;
          })}
          <div>可用 Agent
            <div className="plugin-agent-list">
              {agents.map(agent => <label className="plugin-check" key={agent.id}>
                <input type="checkbox" checked={row.allowedWindows.includes(agent.id)}
                  onChange={event => update({ allowedWindows: event.target.checked
                    ? [...row.allowedWindows, agent.id] : row.allowedWindows.filter(id => id !== agent.id) })}/>
                {agent.name}{schema.fields.some(f=>f.type==="secret") && !agent.allowSecretAccess && <small>未开密钥访问</small>}
              </label>)}
            </div>
            {!count && <small>{agents.length ? "未勾选时没有 Agent 可以使用此配置。" : "请先在上方授权 MCP 窗口。"}</small>}
          </div>
          <button type="button" className="ui-button ui-button--compact ui-button--danger"
            onClick={() => change(rows.filter((_, i) => i !== index))}>移除配置</button>
        </div>
      </details>;
    })}
    <button type="button" className="ui-button ui-button--compact" disabled={rows.length >= 64}
      onClick={() => {
        adding.current = true;
        const values:PluginProfile["values"]={};
        for(const field of schema.fields) {
          if(field.type==="boolean") values[field.name]=false;
          if(field.type==="select" && field.required && field.options?.length) values[field.name]=field.options[0];
        }
        change([...rows, { alias:"", values, allowedWindows:[] }]);
      }}>新增配置</button>
  </fieldset>;
}
