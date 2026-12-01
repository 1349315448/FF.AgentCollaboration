import antigravity from "../assets/engines/antigravity.svg?raw";
import claude from "../assets/engines/claude.svg?raw";
import codebuddy from "../assets/engines/codebuddy.svg?raw";
import codex from "../assets/engines/codex.svg?raw";
import copilot from "../assets/engines/copilot.svg?raw";
import cursor from "../assets/engines/cursor.svg?raw";
import dsh from "../assets/engines/dsh.svg?raw";
import qwen from "../assets/engines/qwen.svg?raw";
import traecli from "../assets/engines/traecli.svg?raw";
import zcode from "../assets/engines/zcode.svg?raw";

const logos: Record<string, string> = {
  antigravity,
  claude,
  codebuddy,
  codex,
  copilot,
  cursor,
  dsh,
  qwen,
  traecli,
  zcode,
};

export function engineLogoSvg(engineId?: string): string | undefined {
  return engineId ? logos[engineId] : undefined;
}
