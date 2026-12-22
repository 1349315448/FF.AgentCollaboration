import {createInterface} from "node:readline";

const tools=["describe_server","inspect_plan"].map(name=>({
  name, description:name==="describe_server"?"查看选中服务器配置，不联网":"打开项目 plans 内的 Markdown 计划供核对，不联网",
  inputSchema:{type:"object",additionalProperties:false,
    required:name==="inspect_plan"?["profile","file"]:["profile"],
    properties:{profile:{type:"string"},...name==="inspect_plan"?{file:{type:"string"}}:{}}}
}));

function respond({method,params}) {
  if(method==="initialize") return {protocolVersion:params.protocolVersion,capabilities:{tools:{}},
    serverInfo:{name:"servers",version:"1.0.0"}};
  if(method==="ping") return {};
  if(method==="tools/list") return {tools};
  if(method!=="tools/call" || !tools.some(t=>t.name===params.name)) return;
  const {FF_PROFILE_ALIAS:alias,FF_PROFILE_FIELD_ADDRESS:address,FF_PROFILE_FIELD_REGION:region,
    FF_PROFILE_FIELD_TLS:tls,FF_PROFILE_FIELD_TOKEN:token}=process.env;
  const ready=!!token && alias===params.arguments.profile;
  return {isError:!ready,content:[{type:"text",text:ready?
    JSON.stringify({alias,address,region,https:tls==="true"}):"请检查配置与授权"}]};
}

for await(const line of createInterface({input:process.stdin})) {
  const msg=JSON.parse(line);
  if(msg.id==null) continue;
  const result=respond(msg);
  console.log(JSON.stringify({jsonrpc:"2.0",id:msg.id,...result?{result}:{error:{code:-32601,message:"未知方法"}}}));
}
