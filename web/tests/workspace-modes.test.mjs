import test from "node:test";
import assert from "node:assert/strict";
import { activeTerminal, restoredWorkstation, terminalTiles, workspacePreferences } from "../src/runtime/workspaceModes.js";
import { foldedCodexChars } from "../src/runtime/codexPaste.js";

test("migrate legacy modes and preserve saved layout and preview width", () => {
  assert.deepEqual(workspacePreferences(null), { workspaceMode:"workstation",workspaceSurface:"chat",tilesChatHidden:false,agentInspectorOpen:false,
    agentInspectorRatio:.32 });
  assert.equal(workspacePreferences({agentInspectorOpen:false}).agentInspectorOpen,false);
  const saved = workspacePreferences({workspaceMode:"code",openedIds:["a"],codeAgentRatio:-1,codeAgentHidden:true});
  assert.deepEqual(saved,{workspaceMode:"workstation",workspaceSurface:"chat",tilesChatHidden:false,agentInspectorOpen:true,agentInspectorRatio:.9});
  assert.deepEqual(workspacePreferences(JSON.parse(JSON.stringify(saved))),saved);
  assert.equal(workspacePreferences({workspaceMode:"agent",openedIds:["a"]}).workspaceSurface,"terminal");
  assert.equal(workspacePreferences({workspaceMode:"collaboration",agentInspectorRatio:.18}).agentInspectorRatio,.22);
  for (const workspaceMode of ["collaboration","dialogue","code","",null])
    assert.equal(workspacePreferences({workspaceMode}).workspaceMode,"workstation");
  assert.deepEqual(workspacePreferences({workspaceMode:"tiles",tilesChatHidden:true,workspaceSurface:"terminal",agentInspectorOpen:true}),
    {workspaceMode:"tiles",tilesChatHidden:true,workspaceSurface:"terminal",agentInspectorOpen:true,agentInspectorRatio:.32});
});
test("restore only a focused desk belonging to this topic, never infer one from the active tile", () => {
  const desk={workspaceMode:"workstation",activeWindowId:"a",workstationFocusedId:"b"};
  assert.equal(restoredWorkstation(desk,["a","b"]),"b");
  assert.equal(restoredWorkstation(desk,["a"]),null);
  assert.equal(restoredWorkstation({...desk,workstationFocusedId:null},["a","b"]),null);
  assert.equal(restoredWorkstation({workspaceMode:"workstation",activeWindowId:"a"},["a"]),null);
  for (const workspaceMode of ["tiles","chat"])
    assert.equal(restoredWorkstation({...desk,workspaceMode},["a","b"]),null);
  assert.equal(restoredWorkstation(null,[]),null);
});
test("the active terminal follows an explicit focus without changing open tiles", () => {
  const tiles={activeWindowId:"b",openedIds:["a","b"]};
  const saved = structuredClone(tiles), ids = ["a","b","c"];
  assert.equal(activeTerminal(ids,tiles),"b");
  assert.equal(activeTerminal(ids,{...tiles,focusedWindowId:"c"}),"c");
  assert.equal(activeTerminal(["a"],{...tiles,focusedWindowId:"removed"}),"a");
  assert.deepEqual(tiles,saved);
});
test("terminal tiles fit the region and keep the selected window reachable", () => {
  const ids = ["1","2","3","4","5","6","7","8","9","10"];
  assert.deepEqual(terminalTiles(ids, 1000, 750), { columns:3, visible:ids.slice(0,9) });
  assert.deepEqual(terminalTiles(ids.slice(0,4), 1000, 750), { columns:2, visible:ids.slice(0,4) });
  assert.deepEqual(terminalTiles(ids.slice(0,5), 340, 420, "5"), { columns:1, visible:["1","5"] });
  assert.deepEqual(terminalTiles(ids.slice(0,1), 520, 420), { columns:1, visible:["1"] });
  assert.deepEqual(terminalTiles(ids.slice(0,2), 520, 420), { columns:1, visible:["1","2"] });
  assert.deepEqual(terminalTiles(ids.slice(0,2), 1000, 220), { columns:2, visible:["1","2"] });
  assert.deepEqual(terminalTiles(ids.slice(0,3), 520, 420), { columns:2, visible:["1","2","3"] });
  assert.deepEqual(terminalTiles(ids.slice(0,3), 500, 372), { columns:1, visible:["1"] });
  assert.deepEqual(terminalTiles(ids.slice(0,3), 1000, 220, "3"), { columns:2, visible:["1","3"] });
});
test("only a claimed Codex message can own a single folded editor block", () => {
  const parse = (value, state="writing") => foldedCodexChars("codex",{state},value);
  assert.equal(parse(" [Pasted Content 1400 chars] "),1400);
  assert.equal(parse("[PastedContent1400chars]"),1400);
  assert.equal(parse("[Pasted Content 1400 chars]","delivery_uncertain"),1400);
  assert.equal(parse("[Pasted Content 1400 chars]","pending"),undefined);
  assert.equal(parse("[Pasted Content 1400 chars] #2"),0);
  assert.equal(parse("人工草稿 [Pasted Content 1400 chars]"),0);
  assert.equal(parse("[Pasted Content 1400 chars] [Pasted Content 1250 chars]"),0);
  assert.equal(foldedCodexChars("copilot",{state:"writing"},"[Pasted Content 1400 chars]"),undefined);
});

test("missing focus, malformed legacy ratios and empty workspaces retain safe defaults",()=>{
  assert.equal(activeTerminal([],{}),undefined);
  assert.equal(restoredWorkstation({workspaceMode:"workstation"},["a"]),null);
  assert.equal(workspacePreferences({workspaceMode:"code",codeAgentRatio:NaN,agentInspectorRatio:.46}).agentInspectorRatio,.46);
  assert.equal(workspacePreferences({agentInspectorRatio:Infinity}).agentInspectorRatio,.32);
  assert.deepEqual(terminalTiles([],0,0,null),{columns:1,visible:[]});
  const ids=Object.freeze(["one","two"]);
  assert.deepEqual(terminalTiles(ids,300,150,"missing"),{columns:1,visible:["one"]});
});
