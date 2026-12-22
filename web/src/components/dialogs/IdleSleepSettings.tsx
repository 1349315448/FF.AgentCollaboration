import { useEffect, useState, type FormEvent } from "react";
import { request } from "../../services/api";
import { pageId } from "../../services/workbenchPage";

interface IdleSleepPreference {
  idleSleepMinutes: number;
}

export function IdleSleepSettings() {
  const [value, setValue] = useState("");
  const [saved, setSaved] = useState<number>();
  const [saving, setSaving] = useState(false);
  const [invalid, setInvalid] = useState(false);
  const [notice, setNotice] = useState("");
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    request<IdleSleepPreference>("/settings/idle-sleep", { signal: controller.signal, headers: { "X-FF-View": pageId } }).then(data => {
      setSaved(data.idleSleepMinutes);
      setValue(String(data.idleSleepMinutes));
      setNotice("");
    }, error => {
      if (!controller.signal.aborted) setNotice(error.message);
    });
    return () => controller.abort();
  }, [attempt]);

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const minutes = Number(value);
    if (value === "" || !Number.isInteger(minutes) || minutes !== 0 && (minutes < 5 || minutes > 1440)) {
      setInvalid(true);
      setNotice("请输入 0 或 5–1440 之间的整数");
      return;
    }
    setSaving(true);
    setNotice("");
    try {
      const data = await request<IdleSleepPreference>("/settings/idle-sleep", { method: "PUT", body: { idleSleepMinutes: minutes } });
      setSaved(data.idleSleepMinutes);
      setValue(String(data.idleSleepMinutes));
      setNotice("休眠设置已保存");
    } catch (error) {
      setNotice((error as Error).message);
    } finally {
      setSaving(false);
    }
  }

  return <section className="ui-section" data-loading={saved===undefined&&!notice}>
    <h3 id="idle-sleep-heading">Agent 休眠</h3>
    <form aria-labelledby="idle-sleep-heading" onSubmit={save} noValidate>
      <label className="ui-row" htmlFor="idle-sleep-minutes">空闲自动休眠（分钟）
        <input className="ui-input" id="idle-sleep-minutes" type="number" min={0} max={1440} step={1} required
          aria-describedby="idle-sleep-hint idle-sleep-feedback" aria-invalid={invalid || undefined}
          value={value} disabled={saved === undefined || saving}
          onChange={event => { setValue(event.target.value); setInvalid(false); setNotice(""); }} />
      </label>
      <p id="idle-sleep-hint">连续空闲 5–1440 分钟后关闭进程以释放资源。开启自动接收的 Agent 来信时会恢复原会话。填 0 关闭。</p>
      {saved === undefined && notice ?
        <button className="ui-button ui-button--secondary" type="button"
          onClick={() => { setNotice(""); setAttempt(count => count + 1); }}>重试</button> :
        <button className="ui-button ui-button--secondary" type="submit"
          disabled={saved === undefined || saving || value === String(saved)}>{saving ? "正在保存…" : "保存休眠设置"}</button>}
      <p id="idle-sleep-feedback" role="status">{notice}</p>
    </form>
  </section>;
}
