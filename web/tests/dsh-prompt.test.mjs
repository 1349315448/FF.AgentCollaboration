import assert from "node:assert/strict";
import test from "node:test";
import xterm from "../../src/FF.AgentCollaboration/wwwroot/vendor/xterm.js";
import { readDshPrompt } from "../src/runtime/dshPrompt.js";

const bold = text => "\x1b[1m" + text + "\x1b[0m";

async function read(lines, cols = 100) {
  const term = new xterm.Terminal({ allowProposedApi: true, cols, rows: Math.max(8, lines.length) });
  try {
    await new Promise(done => term.write(lines.join("\r\n"), done));
    const buffer = term.buffer.active;
    const visible = Array.from({ length: term.rows }, (_, i) => buffer.getLine(buffer.baseY + i)?.translateToString(true).trimEnd() || "");
    return readDshPrompt(term, visible);
  } finally { term.dispose(); }
}

test("dsh startup output is unknown, not running", async () => {
  // 真实启动横幅先于第一条状态行打印，不能被当成正在工作。
  assert.equal(await read(["DeepSeek Harness 已连接。可以从下方输入框发送消息。"]), null);
  assert.equal(await read([""]), null);
  assert.equal(await read(["DeepSeek Harness 在「连接 ACP」阶段中断（HttpRequestException），请核对 dsh 安装、凭据和会话来源。"]), null);
});

test("dsh state lines distinguish idle, work and approval", async () => {
  assert.equal(await read([bold("dsh >")]), "idle");
  assert.equal(await read([bold("DeepSeek 正在处理…")]), "running");
  assert.equal(await read([bold("DeepSeek 工具 · read_file")]), "running");
  assert.equal(await read([bold("DeepSeek 等待审批 · git push")]), "blocked");
});

test("dsh only trusts the last bold state line", async () => {
  assert.equal(await read([bold("DeepSeek 正在处理…"), "输出正文", bold("dsh >")]), "idle");
  // 历史状态被普通正文覆盖后，仍按最近一次真实状态动作，而不是显示成运行中。
  assert.equal(await read([bold("dsh >"), "MSG_ID: aabbccdd", "工具输出"]), "idle");
  // 引用在正文里的同名文本不是状态行。
  assert.equal(await read(["我输入了 dsh > 和 DeepSeek 正在处理…"]), null);
  assert.equal(await read(["回答：DeepSeek 工具 · read_file"]), null);
});

test("dsh pane cards and wrapped colored usage retain the native state marker", async () => {
  const footer = ["\x1b[32m●\x1b[0m DeepSeek-V4.1-Flash · 上下文 8,400/10,000 (84.0%)",
    "本次 ¥0.02 · 余额 \x1b[33m¥48.50 CNY\x1b[0m"];
  assert.equal(await read(["╭─ DeepSeek Harness (dsh) ─╮", ...footer], 40), null);
  assert.equal(await read([...footer, bold("dsh >") + " "], 40), "idle");
  assert.equal(await read([bold("DeepSeek 正在处理…"), "│ first", "└────────",
    bold("DeepSeek 工具 · read_file"), "  ✓ 完成 (0.1s)"]), "running");
  assert.equal(await read([bold("DeepSeek 等待审批 · read_file"), "│ [y] 允许本次   [Enter/n] 拒绝",
    "╰──────────────────╯"], 40), "blocked");
});
