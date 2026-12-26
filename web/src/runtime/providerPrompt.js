// @ts-check
// A live editor follows the cursor. During approval or execution the cursor
// can move to a menu or the status line, so check nearby controls first.
/** @param {string} engine @param {import("../services/promptScreen").PromptScreen} term @param {string[]} lines */
export function readProviderPrompt(engine, term, lines) {
  if (engine !== "antigravity" && engine !== "opencode") return null;
  const buffer = term.buffer.active;
  const row = buffer.cursorY;
  const line = (lines[row] ?? "").padEnd(buffer.cursorX," ");
  const footer = lines.slice(row + 1, row + 6).join(" ");
  const editor = engine === "antigravity" ? line.match(/^(\s*❯\s)(.*)$/)
    : line.match(/^(\s*[┃│]\s+)(.*)$/);
  const liveFooter = engine === "antigravity" ? /\b(?:auto|default|accept.edits|plan)\b.*(?:shift\s*\+\s*tab|\? for shortcuts)|shift\s*\+\s*tab/i
    : /\btab\s+agents\b.*\bctrl\+p\s+commands\b/i;
  const editing=!!editor && liveFooter.test(footer);
  const controls=lines.slice(Math.max(0,row-4),row+6).filter((_,index)=>!editing || Math.max(0,row-4)+index!==row);
  const blocked = controls.some(line=>/^\s*(?:[┃│❯›→]\s*|╭─+\s*)?(?:Permission (?:required|request)|Allow once|Always allow|Select a model|Trust this folder)\b/i.test(line));
  const busy = controls.some(line=>/^\s*(?:[┃│]\s*)?(?:esc interrupt|esc to (?:interrupt|cancel)|ctrl\+c to interrupt)\b/i.test(line));
  if (blocked || busy) return {clear:false,empty:false,draft:false,screen:blocked?"blocked":"running"};
  if (!editing) return null;
  const atStart = buffer.cursorX === editor[1].length;
  const text = editor[2].trim();
  const cells = buffer.getLine(buffer.baseY + row);
  const placeholder = text && /^(?:Ask anything|Type a message)\b/i.test(text) &&
    Array.from({length:text.length}, (_, i)=>cells?.getCell(editor[1].length + i)?.isDim()).every(Boolean);
  const clear = atStart && (!text || placeholder);
  const draft = !!text && !placeholder;
  return { clear, empty:clear, draft, draftText:draft ? text : null, editableText:draft ? text : null,
    screen:draft ? "draft" : clear ? "clear" : "unknown" };
}
