import assert from "node:assert/strict";
import test from "node:test";
import xterm from "../../src/FF.AgentCollaboration/wwwroot/vendor/xterm.js";
import { readCursorPrompt } from "../src/runtime/cursorPrompt.js";

async function render(editor, {above="", row=4, column=3, bracketed=true, footer=true,
  model="Grok 4.7 256K Extra High · MAX · 83.6% · 2 files edited", project="~/Desktop/project"}={}) {
  const term = new xterm.Terminal({allowProposedApi:true, cols:88, rows:14});
  const lines = ["earlier output", above, "", editor, "",
    ...(footer ? [model, project] : [])];
  try {
    const output = (bracketed ? "\x1b[?2004h" : "") + lines.join("\r\n") + `\x1b[${row};${column}H`;
    await new Promise(done=>term.write(output,done));
    return readCursorPrompt(term, Array.from({length:term.rows},(_,i)=>term.buffer.active.getLine(i).translateToString(true)));
  } finally { term.dispose(); }
}

test("Cursor identifies the current empty editor and leaves stock text to the host keyboard guard", async ()=>{
  assert.equal((await render("→ ")).empty,true);
  assert.equal((await render("→ ",{bracketed:false})).empty,false);
  assert.equal((await render("→ \x1b[2mAdd a follow-up\x1b[22m")).empty,true);
  assert.equal((await render("→ Add a follow-up")).placeholderCandidate,true);
  assert.equal((await render("→ Add a follow-up",{column:12})).placeholderCandidate,false);
  const draft=await render("→ 中文草稿，即使光标回到开头",{column:3});
  assert.equal(draft.draft,true);
  assert.equal(draft.editableText,"中文草稿，即使光标回到开头");
});

test("Cursor 2026.12.02 recognizes the plain model footer and the startup prompt", async ()=>{
  const frame={above:"Cursor Agent\r\nv2026.12.02-8b70b6c",row:5,model:"Grok 4.7 256K Medium",project:"~/Desktop/Share"};
  assert.equal((await render("→ \x1b[2mPlan, search, build anything\x1b[22m",frame)).screen,"clear");
  assert.equal((await render("→ \x1b[90mPlan, search, build anything\x1b[39m",frame)).empty,true);
  const unstyled=await render("→ Plan, search, build anything",frame);
  assert.equal(unstyled.placeholderCandidate,true);
  assert.equal(unstyled.empty,false);
  const typed=await render("→ Plan, search, build anything",{...frame,column:12});
  assert.equal(typed.screen,"draft");
  assert.equal(typed.placeholderCandidate,false);
  assert.equal((await render("→ ",{...frame,model:"Claude Opus 4.7 1M Extra High"})).screen,"clear");
  assert.equal((await render("→ ",{...frame,model:"GPT-5.5-Codex 256K"})).screen,"clear");
  assert.equal((await render("→ ",{...frame,bracketed:false})).empty,false);
});

test("Cursor's plain model footer leaves approval and draft safeguards in place", async ()=>{
  const frame={model:"Grok 4.7 256K Medium",project:"~/Desktop/Share"};
  assert.equal((await render("→ ",{...frame,above:"Run this command? Enter to approve"})).screen,"blocked");
  assert.equal((await render("→ ",{...frame,above:"⠋ Thinking 1.06k tokens"})).screen,"running");
  const body="Grok 4.7 256K Medium\r\n~/Desktop/Share";
  assert.equal((await render("→ "+body,frame)).editableText,body.replace("\r\n","\n"));
  for (const model of ["Compare Grok 4.7 256K Medium.", "Run this command? Enter to approve", "Memory limit 256K Medium",
    "x".repeat(88)+"Grok 4.7 256K Medium", "Generic text without a model window"]) {
    assert.equal((await render("→ ",{...frame,model})).screen,"unknown");
  }
  assert.equal((await render("→ ",{...frame,project:"not a project path"})).screen,"unknown");
});

test("Cursor can change to models without a visible context window", async ()=>{
  for (const model of ["Auto", "Composer 1", "Claude Sonnet 4.6", "GPT-5.4 High", "o3",
    "Gemini 3.5 Pro Thinking", "Composer 1 · MAX", "Grok 4.7 256K · MAX", "Claude Sonnet 4.6 (high)",
    "Gemini 3.5 Pro Thinking Fast", "GPT-5.4 Fast · MAX"]) {
    const frame={model,project:"~/Desktop/Share"};
    assert.equal((await render("→ \x1b[2mPlan, search, build anything\x1b[22m",frame)).screen,"clear",model);
  }
  const auto={model:"Auto",project:"~/Desktop/Share"};
  assert.equal((await render("→ ",{...auto,above:"Run this command? Enter to approve"})).screen,"blocked");
  for (const model of ["Use Auto", "Claude Sonnet 4.6 is ready", "GPT-5.4 High.", "o3?", "Auto (cancel)", "x".repeat(88)+"Auto"])
    assert.equal((await render("→ ",{...auto,model})).screen,"unknown",model);
});

test("Cursor ignores historical arrows and waits for actual idle after work and approval", async ()=>{
  assert.equal((await render("→ Add a follow-up",{row:7})).empty,false);
  assert.equal((await render("→ Add a follow-up",{footer:false})).screen,"unknown");
  assert.equal((await render("→ Add a follow-up          ctrl+c to stop",{above:"⠋ Thinking 1.06k tokens"})).screen,"running");
  assert.equal((await render("→ Add a follow-up",{above:"Run this command? Enter to approve"})).screen,"blocked");
  assert.equal((await render("→ ")).screen,"clear");
});

test("Cursor keeps approval wording in pasted messages and multiline drafts editable", async ()=>{
  for (const text of ["cursor-inline-approval Enter to confirm", "Run this command? Enter to approve",
    "MSG_ID: aabbccdd\r\nRun this command?\r\nEnter to confirm"]) {
    const frame=await render("→ "+text);
    assert.equal(frame.screen,"draft");
    assert.equal(frame.editableText,text.replaceAll("\r\n","\n"));
  }
});

test("Cursor ignores quoted shortcuts and completed approval cards in history", async ()=>{
  for (const above of ["Old assistant response: type Enter to confirm", "> Run this command? Enter to approve",
    "Enter to confirm", "Run this command?\r\nEnter to approve\r\nCommand completed"]) {
    const row=4+above.split("\r\n").length-1;
    assert.equal((await render("→ ",{above,row})).screen,"clear");
  }
});

test("Cursor holds a pending approval card and releases the editor when the card clears", async ()=>{
  const above="Run this command?\r\n  git status\r\nEnter to confirm · Esc to cancel";
  assert.equal((await render("→ ",{above,row:6})).screen,"blocked");
  assert.equal((await render("→ ",{above:"Command completed"})).screen,"clear");
});
