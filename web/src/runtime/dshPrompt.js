// @ts-check
// dsh 只在打印加粗状态行时证明原生交互状态。启动横幅、连接提示和空屏都没有状态行，
// 属于未知帧，交由后端在「开机中」阶段处理，不能当作正在运行。
const stateLine = /^(?:dsh >|DeepSeek 正在处理…|DeepSeek (?:工具|等待审批) ·)/;

/** @param {import("../services/promptScreen").PromptScreen} term @param {string[]} lines */
export function readDshPrompt(term, lines) {
  const buffer = term.buffer.active;
  const line = lines.findLast((text, offset) =>
    buffer.getLine(buffer.baseY + offset)?.getCell(0)?.isBold() && stateLine.test(text));
  if (!line) return null;
  if (line.startsWith("dsh >")) return "idle";
  if (line.startsWith("DeepSeek 等待审批")) return "blocked";
  return "running"; // 正在处理 与 工具调用 都是真实工作标记
}
