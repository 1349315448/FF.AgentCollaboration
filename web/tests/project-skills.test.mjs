import assert from "node:assert/strict";
import test from "node:test";
import {readFileSync} from "node:fs";
import {runInNewContext} from "node:vm";
import ts from "typescript";

const source=readFileSync(new URL("../src/components/chat/projectSkillQuery.ts",import.meta.url),"utf8");
const exports={};
runInNewContext(ts.transpileModule(source,{compilerOptions:{module:ts.ModuleKind.CommonJS}}).outputText,{exports});
const {skillQuery,skillMarks,matchingSkills}=exports;
const query=text=>skillQuery(text,text.length);

test("slash references recognize words, avoid commands, URLs, paths and addresses",()=>{
  assert.equal(query("/").start,0);
  assert.equal(query("@甲 /校对").term,"校对");
  assert.equal(query("#乙\n/test-case").term,"test-case");
  for (const text of ["https://ffacp.cn/test","x/abc","D:/data","./file","/usr/bin","/model","/effort","/approval","/reconnect","@组/成员","/help","/session","/status","/trace","//"])
    assert.equal(query(text),null,text);
  assert.equal(skillQuery("/work/dir",5),null);
  assert.equal(skillQuery("请 /ui 继续",5).term,"ui");
});

test("references retain exact origin, Unicode and offsets",()=>{
  const text="甲 【项目技能：.agents/检查】 和 【项目技能：project/ui】";
  const rows=skillMarks(text);
  assert.equal(rows.length,2);
  assert.equal(rows[0].key,".agents/检查");
  assert.equal(rows[1].key,"project/ui");
  for(const mark of rows) assert.equal(text.slice(mark.start,mark.start+mark.text.length),mark.text);
  assert.equal(skillMarks("【项目技能：.agents/../../secret】").length,0);
});

test("only skills shared by all recipient engines are offered",()=>{
  const list=[
    {key:".codex/ui",origin:".codex",name:"ui",engines:["codex"]},
    {key:".agents/ui",origin:".agents",name:"ui",engines:["codex","copilot"]},
    {key:"project/shared",origin:"项目托管",name:"shared",engines:[]}
  ];
  assert.equal(matchingSkills(list,[],"UI").length,2);
  assert.equal(matchingSkills(list,["codex","copilot"],"ui")[0].key,".agents/ui");
  assert.equal(matchingSkills(list,["claude","codex"],"").length,1);
  assert.equal(matchingSkills(list,["codex"],"项目")[0].key,"project/shared");
});
