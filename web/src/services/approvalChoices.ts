export const usesCodexPolicy = (engine?: string) => engine === "codex" || engine === "traecli";
export const cardHint = "需要授权时照常输出工作台确认卡。";
export const codexChoices = [
  ["auto", "自动审批（沙箱内）", "沙箱内自动执行，越界或提权时询问。" + cardHint],
  ["never", "禁止弹窗（越界直拒）", "仅供无人值守窗口使用。" + cardHint]
] as const;

export function codexChoice(approval?: string | null, mode?: string | null) {
  return (approval || mode) === "never" ? codexChoices[1] : codexChoices[0];
}
