import { useEffect, useId, useState } from "react";
import { request } from "../../services/api";
import { pageId } from "../../services/workbenchPage";

const path = "/settings/failed-turn-retry";
interface FailedTurnRetryPreference { enabled: boolean }

export function FailedTurnRetrySettings() {
  const hint = useId();
  const [enabled, setEnabled] = useState<boolean>();
  const [saving, setSaving] = useState(false);
  const [notice, setNotice] = useState("");
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    request<FailedTurnRetryPreference>(path, { signal: controller.signal, headers: { "X-FF-View": pageId } }).then(
      data => setEnabled(data.enabled),
      error => { if (!controller.signal.aborted) setNotice(error.message); }
    );
    return () => controller.abort();
  }, [attempt]);

  async function save(next: boolean) {
    setSaving(true);
    setNotice("");
    try {
      const data = await request<FailedTurnRetryPreference>(path, { method: "PUT", body: { enabled: next } });
      setEnabled(data.enabled);
      setNotice(data.enabled ? "失败续办已开启" : "失败续办已关闭");
    } catch (error) {
      setNotice((error as Error).message);
    } finally {
      setSaving(false);
    }
  }

  return <section className="ui-section" data-loading={enabled===undefined&&!notice}>
    <label className="checkbox ui-row">
      <input type="checkbox" role="switch" {...{ switch: "" }} aria-describedby={hint}
        checked={enabled ?? false} disabled={enabled === undefined || saving}
        onChange={event => void save(event.currentTarget.checked)} />
      失败后自动续办一次
    </label>
    <p id={hint}>默认关闭。开启后，平台终端只会对当前轮次中已关联原消息的失败续办一次，窗格需开启自动接收。</p>
    {enabled === undefined && notice && <button type="button" className="ui-button ui-button--secondary"
      onClick={() => { setNotice(""); setAttempt(value => value + 1); }}>重试</button>}
    <p role="status">{saving ? "正在保存…" : notice}</p>
  </section>;
}
