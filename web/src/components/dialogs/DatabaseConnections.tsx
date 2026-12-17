import { useLayoutEffect, useRef } from "react";
import type { DatabaseConnection } from "../../services/plugins";
import type { SecretMetadata } from "../../services/secrets";
import type { Agent } from "../../store/workbenchStore";

const examples = {
  PGSQL: "PGSQL_DIAL_LAN、PGSQL_COLLECT_LAN",
  MSSQL: "MSSQL_FLOWER_TEST",
  MYSQL: "MYSQL_ORDERS_TEST",
  SQLITE: "SQLITE_DEMO_LOCAL",
};

export function DatabaseConnections({ rows, secrets, agents, change }: {
  rows: DatabaseConnection[];
  secrets: SecretMetadata[];
  agents: Agent[];
  change: (next: DatabaseConnection[]) => void;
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
    <legend>数据库连接 · {rows.length}/64</legend>
    <small className="plugin-subtitle">先在密钥管理器保存完整连接串，再为各连接勾选可用的 Agent。请在 Agent 设置开启「允许访问密钥管理器」。</small>
    {rows.map((row, index) => {
      const update = (patch: Partial<DatabaseConnection>) =>
        change(rows.map((item, i) => i === index ? { ...item, ...patch } : item));
      const selected = secrets.find(item => item.id === row.secretId);
      const count = agents.filter(agent => row.allowedWindows.includes(agent.id)).length;
      return <details key={index} className="db-connection">
        <summary>{row.alias || "新连接"}<small>{row.driver} · {selected ? selected.name : "待绑定"} · {count} 个 Agent</small></summary>
        <div className="db-connection-edit">
          <div className="plugin-field-row">
            <label className="ui-field">连接别名
              <input value={row.alias} required maxLength={64} placeholder="例如 拨打测试库"
                onChange={event => update({ alias: event.target.value })}/>
            </label>
            <label className="ui-field">数据库类型
              <select value={row.driver} onChange={event => update({ driver: event.target.value as DatabaseConnection["driver"] })}>
                {Object.keys(examples).map(driver => <option key={driver}>{driver}</option>)}
              </select>
            </label>
          </div>
          <label className="ui-field">连接串密钥
            <select required value={row.secretId} onChange={event => update({ secretId: event.target.value })}>
              <option value="">选择已保存的文本密钥</option>
              {row.secretId && !selected && <option value={row.secretId}>密钥已失效，请重新绑定</option>}
              {secrets.map(key => <option value={key.id} key={key.id}>{key.name} · {key.projectPath ? "本项目" : "全局"}</option>)}
            </select>
          </label>
          <small>推荐密钥名「数据库类型_数据库名_自定义标签」，例如 {examples[row.driver]}。
            标签可区分环境、用途或机房。也可选旧名或自定义名（1–64 位字母、数字、下划线或短横线）。</small>
          <div>可用 Agent
            <div className="plugin-agent-list">
              {agents.map(agent => <label className="plugin-check" key={agent.id}>
                <input type="checkbox" checked={row.allowedWindows.includes(agent.id)}
                  onChange={event => update({ allowedWindows: event.target.checked
                    ? [...row.allowedWindows, agent.id] : row.allowedWindows.filter(id => id !== agent.id) })}/>
                {agent.name}{!agent.allowSecretAccess && <small>未开密钥访问</small>}
              </label>)}
            </div>
            {!count && <small>{agents.length ? "未勾选时没有 Agent 可以使用此连接。" : "请先在上方授权 MCP 窗口。"}</small>}
          </div>
          <button type="button" className="ui-button ui-button--compact ui-button--danger"
            onClick={() => change(rows.filter((_, i) => i !== index))}>移除连接</button>
        </div>
      </details>;
    })}
    <button type="button" className="ui-button ui-button--compact" disabled={rows.length >= 64}
      onClick={() => {
        adding.current = true;
        change([...rows, { alias: "", driver: "PGSQL", secretId: "", allowedWindows: [] }]);
      }}>新增连接</button>
  </fieldset>;
}
