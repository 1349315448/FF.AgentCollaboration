import assert from "node:assert/strict";
import test from "node:test";
import { readProviderPrompt } from "../src/runtime/providerPrompt.js";

for (const [engine,prefix,footer] of [
  ["antigravity","❯ ","auto · Shift+Tab"],
  ["opencode","┃   ","tab agents  ctrl+p commands"],
]) {
  test(`${engine} recognizes the live editor, not earlier prompts or approval text in the draft`,()=>{
    const term = {buffer:{active:{cursorY:1,cursorX:prefix.length,baseY:0,
      getLine:()=>({getCell:()=>({isDim:()=>false})})}}};
    assert.equal(readProviderPrompt(engine,term,["old message",prefix.trimEnd(),footer]).empty,true);
    assert.equal(readProviderPrompt(engine,term,["old message",prefix.trimEnd(),"old output"]),null);
    assert.equal(readProviderPrompt(engine,term,["Permission required",prefix.trimEnd(),footer]).screen,"blocked");
    assert.equal(readProviderPrompt(engine,term,["esc interrupt",prefix.trimEnd(),footer]).screen,"running");
    const draft=readProviderPrompt(engine,term,["old message",prefix+"Allow once in a quoted example",footer]);
    assert.equal(draft.screen,"draft");
    assert.equal(draft.editableText,"Allow once in a quoted example");
  });

  test(`${engine} reports the approval and working state with the cursor outside the input`,()=>{
    const term={buffer:{active:{cursorY:2,cursorX:4,baseY:0}}};
    const approval=readProviderPrompt(engine,term,["Earlier output","╭─ Permission request","❯ Allow once","  Always allow"]);
    assert.equal(approval.screen,"blocked");
    assert.equal(approval.empty,false);
    const busy=readProviderPrompt(engine,term,["Earlier output","Generating…","  esc interrupt"]);
    assert.equal(busy.screen,"running");
    assert.equal(busy.empty,false);
    assert.equal(readProviderPrompt(engine,term,["Earlier output","Unrelated output","Progress 42%"]),null);
  });
}
