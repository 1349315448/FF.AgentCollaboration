// @ts-check
const promptPrefix = /^ {0,4}→(?: |$)/;
const projectFooter = /^ {0,4}(?:~\/|\/(?:[^/\s]+\/)*|[a-z]:[\\/])\S.*$/i;
const modelFooter = /(?:\s·\s*\d+(?:\.\d+)?%(?:\s|$)|\bRun Everything\s*$|\bAsk Every Time\s*$|\bReview Edits\s*$)/i;
const contextModelLabel = /^[\p{L}][\p{L}\p{N}._+-]*(?: +[\p{L}][\p{L}\p{N}._+-]*){0,3}[ -]\d+(?:\.\d+)*(?:[ -]+[\p{L}][\p{L}\p{N}._+-]*){0,2} +\d+(?:\.\d+)?[KM]$/iu;
// A footer without a context size needs a recognizable model label.
const compactModelLabel = /^(?:Auto|o\d+(?:-(?:mini|pro))?|(?:Composer|Claude|GPT|Gemini|Grok|DeepSeek|Kimi|Qwen)(?:[ -](?:Opus|Sonnet|Haiku)){0,2}[ -]\d+(?:\.\d+)*(?:[ -](?:Pro|Flash|Thinking|Codex|Mini|Preview|Turbo)){0,3})$/i;
const modelModifiers = /(?: +(?:Off|Minimal|Low|Medium|High|Extra High|Max|Fast)| +\((?:Off|Minimal|Low|Medium|High|Extra High|Max|Fast)\)| +· +(?:MAX|Fast))+$/i;
const working = /(?:\bctrl\s*\+\s*c\s+to stop\s*$|^\s*[^\p{L}\d]*Thinking\s+(?:[\d.]+k?\s+tokens|\.{3}|…))/imu;
const approvalHeading = /^(?:allow this (?:command|tool)|run this command|approval (?:request|required)|select (?:a model|a session)|trust this (?:folder|workspace))[?:]?$/i;
const approvalKeys = /^(?:(?:enter|return) (?:to )?(?:approve|confirm|select)(?:\s*[·•|,]\s*esc(?:ape)? (?:to )?(?:cancel|reject|go back))?|\(?y\)? (?:to )?approve\s*[·•|,/]\s*\(?n\)? (?:to )?reject|\[y\/n\])$/i;
const hint = /^(?:Add a follow[-‑–]up|Plan, search, build anything)$/i;

/** @param {string[]} lines @param {import("../services/promptScreen").ScreenBuffer} buffer @param {number} row */
function approvalBeforeEditor(lines, buffer, row) {
  // Only the control block touching the editor can suspend it. Draft continuations
  // are below the arrow, and a soft-wrapped history line is not a control heading.
  let end = row - 1;
  if (end >= 0 && !lines[end].trim()) end--;
  if (end < 0) return false;
  const wrapped = (/** @type {number} */ i) => buffer.getLine(buffer.baseY + i)?.isWrapped;
  const last = lines[end].trim();
  const inline = last.match(/^(.+?[?:])\s+(.+)$/);
  if (!wrapped(end) && (approvalHeading.test(last) ||
      (inline && approvalHeading.test(inline[1]) && approvalKeys.test(inline[2])))) return true;
  if (!approvalKeys.test(last) || wrapped(end)) return false;
  for (let i = end - 1; i >= 0 && lines[i].trim() && !promptPrefix.test(lines[i]); i--) {
    if (!wrapped(i) && approvalHeading.test(lines[i].trim())) return true;
  }
  return false;
}

/** @param {import("../services/promptScreen").PromptScreen} term @param {string[]} lines */
export function readCursorPrompt(term, lines) {
  const result = { empty:false, clear:false, draft:false, screen:"unknown" };
  const last = lines.findLastIndex(line => line.trim());
  if (last < 2 || !projectFooter.test(lines[last])) return result;
  const footer = last - 1;
  const buffer = term.buffer.active;
  const wrapped = (/** @type {number} */ i) => buffer.getLine(buffer.baseY + i)?.isWrapped;
  const label = lines[footer].trimEnd().replace(/^ {0,4}/,"").replace(modelModifiers,"");
  const compact = !wrapped(footer) && !wrapped(last) && (contextModelLabel.test(label) || compactModelLabel.test(label));
  if (!modelFooter.test(lines[footer]) && !compact) return result;
  const row = lines.findLastIndex((line, index) => index < footer && !wrapped(index) && promptPrefix.test(line));
  if (approvalBeforeEditor(lines, buffer, row < 0 ? footer : row)) return {...result, screen:"blocked"};
  if (row < 0) return result;
  const controls = lines.slice(Math.max(0, row - 7), footer).join("\n");
  if (working.test(controls)) return {...result, screen:"running"};

  const prefix = promptPrefix.exec(lines[row])?.[0];
  if (!prefix) return result;
  const start = prefix.endsWith(" ") ? prefix.length : prefix.length + 1;
  const text = [lines[row].slice(start), ...lines.slice(row + 1, footer)].join("\n").trim();
  const lastEditorLine = row + lines.slice(row, footer).findLastIndex(line => line.trim());
  if (buffer.cursorY < row || buffer.cursorY > lastEditorLine ||
      (buffer.cursorY === row && buffer.cursorX < start)) return result;
  const atStart = buffer.cursorY === row && buffer.cursorX === start;
  const stockHint = atStart && hint.test(text);
  const line = buffer.getLine(buffer.baseY + row);
  const styledHint = stockHint && [...text].every((char, index) => {
    const cell = line?.getCell(start + index);
    return char === " " || cell?.isDim() || (cell?.isFgPalette() && cell.getFgColor() === 8);
  });
  if (atStart && term.modes.bracketedPasteMode && (!text || styledHint))
    return {...result, empty:true, clear:true, screen:"clear"};
  // A stock hint at Home can look exactly like typed text. The host checks the
  // current frame and keyboard intent before treating it as unloaded input.
  if (text) return {...result, screen:"draft", draft:true, draftText:text, editableText:text,
    placeholderCandidate:stockHint};
  return result;
}
