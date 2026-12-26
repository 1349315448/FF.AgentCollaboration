import assert from "node:assert/strict";
import { test } from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { createServer } from "vite";

test("chat and confirmation links preserve their destination and the text that follows",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {findChatTextMarks,ChatMarkedText}=await server.ssrLoadModule("/src/components/chat/ChatMarkedText.tsx");
    const marks=text=>findChatTextMarks(text,["@甲"],["#乙"]);
    const render=text=>renderToStaticMarkup(createElement(ChatMarkedText,{text,marks:marks(text)}));
    const internal="/api/workspace/file?project=one&path=doc.md";
    assert.equal(marks("[预览]("+internal+")")[0].href,internal);
    assert.equal(marks("/api/topics/group/chat/post/attachments/0")[0].href,"/api/topics/group/chat/post/attachments/0");
    assert.ok(!marks("/api/settings").some(m=>m.href));
    const {relativeFile}=await server.ssrLoadModule("/src/services/projectReference.ts");
    for(const path of ["../key","C:\\private","//host/share","/etc","a/../../f","foo\nbar"])assert.equal(relativeFile(path),undefined);
    assert.equal(relativeFile("文 档\\清单.txt"),"文 档/清单.txt");
    const url="https://developer-cn.picoxr.com/document/unreal-openxr/seethrough/";
    const source="[PICO 官方]("+url+")标明 Neo 3";
    assert.deepEqual(marks(source).map(m=>m.href),[url]);
    assert.match(render(source),/>PICO 官方<\/a>标明 Neo 3/);
    assert.match(render(source),/target="_blank" rel="noopener noreferrer"/);
    const multi="@甲 [文档](https://host.test/a(b)?v=2#top)中文 [下一项](http://localhost:8000/page) #乙";
    assert.deepEqual(marks(multi).filter(m=>m.href).map(m=>m.href),
      ["https://host.test/a(b)?v=2#top","http://localhost:8000/page"]);
    for(const m of marks(multi)) assert.equal(multi.slice(m.start,m.start+m.text.length),m.text);
    assert.match(render(multi),/chat-address.*文档<\/a>中文 .*下一项<\/a>.*chat-reference/);
    assert.deepEqual(marks("链接（https://host.test/a(b)）。(https://host.test/path)中文").map(m=>m.href),
      ["https://host.test/a(b)","https://host.test/path"]);
    for(const text of ["[假](javascript:alert(1))","[假](file:///C:/test)","https://name@host.test/",
      "[假](https://user:pass@host.test/)","[假](https://host.test\\@evil.test/)"])
      assert.doesNotMatch(render(text),/<a /);
    const {UserConfirmationCard}=await server.ssrLoadModule("/src/components/chat/UserConfirmationCard.tsx");
    const action={kind:"approval",title:"网址核对",summary:source};
    const card=renderToStaticMarkup(createElement(UserConfirmationCard,{topic:"one",notice(){},
      confirmation:{id:"link",name:"测试",request:action,status:"pending",canDecide:true}}));
    assert.ok(card.includes('href="'+url+'"'));
    assert.ok(card.includes('>'+url+'</a>'));
    assert.doesNotMatch(card,/\)标明.*<\/a>/);
    const {MarkdownBody}=await server.ssrLoadModule("/src/components/inspector/MarkdownBody.tsx");
    const terminal=renderToStaticMarkup(createElement(MarkdownBody,{project:"D:/demo",
      content:source+" [源码](src/engine.ts#L23) [不可打开](https://test@host.test/)"}));
    assert.ok(terminal.includes('href="'+url+'"'));
    assert.match(terminal,/>PICO 官方<\/a>标明 Neo 3/);
    assert.match(terminal,/class="platform-file-link"/);
    assert.equal((terminal.match(/<a /g)??[]).length,1);
  } finally { await server.close(); }
});
