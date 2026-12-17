import assert from "node:assert/strict";
import test from "node:test";
import { createServer } from "vite";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";

test("SQL preview and scoped confirmation batches",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {confirmationGroups,ConfirmationBatch,reconcileSelection}=await server.ssrLoadModule("/src/components/chat/ConfirmationBatch.tsx");
    const {scriptPath}=await server.ssrLoadModule("/src/components/chat/UserConfirmationCard.tsx");
    const {highlightCode}=await server.ssrLoadModule("/src/services/codeHighlight.ts");
    const html=highlightCode("SELECT 1, '<script>' FROM demo -- note","SQL");
    for(const token of ["keyword","number","string","comment"]) assert.match(html,new RegExp("hljs-"+token));
    assert.doesNotMatch(html,/<script>/);
    const a={id:"1",topic:"t",project:"project",name:"test",requester:"a",status:"pending",canDecide:true,
      request:{kind:"plugin_call",title:"插件",summary:"确认一次",fields:[{label:"工具",value:"database-tools / execute_script"},{label:"参数",value:JSON.stringify({file:"测试.sql"})}]}};
    assert.equal(scriptPath(a),".project-knowledge/db-scripts/测试.sql");
    assert.equal(scriptPath({...a,request:{...a.request,fields:[a.request.fields[0],{label:"参数",value:JSON.stringify({file:"../private.sql"})}]}}),undefined);
    const cs=[a,...[{}, {requester:"b"},{topic:"x"},{project:"b"},{canDecide:false},{status:"completed"},
      {request:{kind:"secret_create"}},{request:{kind:"approval",choices:[{}]}}].map((c,i)=>({...a,id:String(i+2),...c}))];
    assert.equal(confirmationGroups(cs.map(confirmation=>({confirmation}))).size,0);
    const plugin=(id,tool="query",alias="DB_SQLITE_TEST",hash="a")=>({confirmation:{...a,id,request:{...a.request,
      fields:[{label:"工具",value:"database-tools / "+tool},{label:"插件 SHA-256",value:hash},
        {label:"参数",value:JSON.stringify({alias,file:"test.sql"})}]}}});
    const posts=[plugin("1"),plugin("2"),plugin("3"),plugin("4","preview_script"),plugin("5","execute_script"),
      plugin("6","execute_script"),plugin("7","query","DB_SQLITE_OTHER"),plugin("8","query","DB_SQLITE_TEST","b")];
    const groups=confirmationGroups(posts);
    assert.deepEqual([...groups.keys()],["1","2","3"]);
    const initial=reconcileSelection(new Map(),posts,groups);
    assert.deepEqual([...initial.values()],[true,true,true]);
    initial.set("2",false); initial.set("3",false);
    posts[0].confirmation.status="completed";
    posts.push(plugin("9"));
    const next=reconcileSelection(initial,posts,confirmationGroups(posts));
    assert.deepEqual([...next],[["2",false],["3",false],["9","new"]]);
    const batch=renderToStaticMarkup(createElement(ConfirmationBatch,{cards:groups.get("1"),anchors:new Map([["2","second"]]),
      selection:new Map([["1",true],["2",true],["3",true]]),select(){}}));
    assert.match(batch,/确认选中 3 项/);
    assert.match(batch,/清空选择/);
    assert.match(batch,/data-message="second"/);
  } finally {await server.close();}
});

test("same-kind approval batches stay separate across actions and omit input cards",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {confirmationGroups,reconcileSelection}=await server.ssrLoadModule("/src/components/chat/ConfirmationBatch.tsx");
    const kinds=["approval","local_command","release_sign","schedule_create","plugin_install","plugin_uninstall","plugin_grant"];
    const posts=[...kinds,"secret_create"].flatMap(kind=>[1,2].map(n=>({confirmation:{
      id:kind+n,project:"project",topic:"t",requester:"a",canDecide:true,status:"pending",request:{kind,pluginId:"p"+n}
    }})));
    const groups=confirmationGroups(posts);
    assert.equal(groups.size,kinds.length*2);
    for(const kind of kinds)
      assert.deepEqual(groups.get(kind+"1").map(c=>c.id),[kind+"1",kind+"2"]);
    const selection=reconcileSelection(new Map(),posts,groups);
    for(const kind of kinds) assert.equal(selection.get(kind+"1"),!["local_command","release_sign","plugin_uninstall"].includes(kind));
  } finally {await server.close();}
});

test("batch separates verified readers, plugin identities and risk, and never preselects a destructive tool",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {confirmationGroups,ConfirmationBatch,reconcileSelection}=await server.ssrLoadModule("/src/components/chat/ConfirmationBatch.tsx");
    const card=(id,canRemember,pluginId="foo",riskNote="",tool="list")=>({confirmation:{
      id,project:"p",topic:"t",requester:"w",canDecide:true,status:"pending",
      request:{kind:"plugin_call",pluginId,canRemember,riskNote,fields:[
        {label:"工具",value:"server / "+tool},{label:"插件 SHA-256",value:"hash"},{label:"参数",value:"{}"}]}
    }});
    const posts=[card("a",true),card("b",true,"foo","","search"),card("c",false),card("d",false),
      card("e",true,"other"),card("f",false,"foo","风险"),card("g",false,"foo","风险"),
      card("h",false,"foo","","row_delete"),card("i",false,"foo","","row_delete")];
    const groups=confirmationGroups(posts);
    const selection=reconcileSelection(new Map(),posts,groups);
    assert.deepEqual([...selection],[["a",true],["b",true],["c",true],["d",true],["f",false],["g",false],["h",false],["i",false]]);
    const render=id=>renderToStaticMarkup(createElement(ConfirmationBatch,{cards:groups.get(id),anchors:new Map(),selection}));
    assert.match(render("a"),/允许并始终允许所选只读工具/);
    assert.doesNotMatch(render("c"),/始终允许/);
    assert.match(render("h"),/确认选中 0 项/);
  } finally {await server.close();}
});
