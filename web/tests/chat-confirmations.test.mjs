import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { createServer } from "vite";

test("confirmation cards render safe command text, local actions and terminal results", async () => {
  const server = await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try {
    const {UserConfirmationCard} = await server.ssrLoadModule("/src/components/chat/UserConfirmationCard.tsx");
    const data={id:"card",name:"维护 Agent",status:"pending",canDecide:true,request:{
      kind:"local_command",title:"校验",summary:"运行一次",workingDirectory:"/project",command:"<b>literal</b>",
      confirmLabel:"确认并执行",rejectLabel:"拒绝"
    }};
    const render=confirmation=>renderToStaticMarkup(createElement(UserConfirmationCard,{topic:"topic",confirmation,notice(){}}));
    const local=render(data);
    assert.match(local, /&lt;b&gt;literal&lt;\/b&gt;/);
    assert.match(local, /确认并执行/);
    const remote=render({...data,canDecide:false});
    assert.match(remote,/请在本机工作台确认/);
    assert.doesNotMatch(remote,/确认并执行/);
    assert.doesNotMatch(render({...data,status:"running"}),/确认并执行/);
    const failed=render({...data,status:"failed",result:{summary:"已失败",exitCode:7,output:"红acted"}});
    assert.match(failed,/退出码 7/);
    assert.match(failed,/<details>/);
    assert.doesNotMatch(failed,/确认并执行/);
    const decision={...data,request:{kind:"approval",title:"发布方案",summary:"请选择范围",
      fields:[{label:"提交",value:"<tag>",code:true},{label:"环境",value:"测试"}],
      choices:[{id:"staging",label:"部署测试",style:"primary"},{id:"skip",label:"本次跳过",style:"danger"}]}};
    const options=render(decision);
    assert.match(options,/<dt>提交<\/dt><dd><code>&lt;tag&gt;<\/code><\/dd>/);
    assert.match(options,/<dt>环境<\/dt><dd>测试<\/dd>/);
    assert.match(options,/ui-button--primary[^>]*>部署测试/);
    assert.match(options,/ui-button--danger[^>]*>本次跳过/);
    assert.doesNotMatch(render({...decision,canDecide:false}),/部署测试|本次跳过/);
  } finally { await server.close(); }
});
