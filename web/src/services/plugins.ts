import { request } from "./api";
import type { SecretKind, SecretMetadata } from "./secrets";
import { pageId } from "./workbenchPage";

export interface PluginManifest {
  profiles?:ProfileSchema;
  id:string; name:string; version:string; description?:string;
  requiredSecrets: {name:string; kind:SecretKind; description?:string}[];
  requiredEnv: {name:string; description?:string; defaultValue?:string; optional?:boolean}[];
  skills: {path:string}[];
  mcps: {name:string; command:string; args:string[]; env:Record<string,string>}[];
}
export interface ProfileField {
  name:string; label:string; type:"text"|"select"|"boolean"|"secret"; required:boolean;
  options?:string[]; secretKind?:SecretKind; hint?:string;
}
export interface ProfileSchema {
  label:string; argument:string; listTool:string; fields:ProfileField[];
}
export interface PluginProfile {
  alias:string; values:Record<string,string|boolean>; allowedWindows:string[];
}
export interface PluginBinding {
  profiles?:PluginProfile[];
  scope:"global"|"project"; projectPath:string|null; enabled:boolean;
  secrets:Record<string,string>; environment:Record<string,string>; allowedWindows:string[]|null;
}
export interface PluginStatus { ready:boolean; missingSecrets:string[]; missingEnv:string[] }
export interface PluginSummary {
  manifest:PluginManifest; revision:string; sha256:string;
  bindings:{binding:PluginBinding; status:PluginStatus}[];
}
export interface PluginCatalog { plugins:PluginSummary[]; projects:string[]; secrets:SecretMetadata[] }
export interface PluginToolGrant {
  id:string; project:string; profile:string; enabled:boolean; windowId:string; windowName:string;
  pluginId:string; server:string; tool:string; description?:string;
}
export interface PluginPreview {previewId:string; sha256:string; manifest:PluginManifest; upgrade:boolean; skillNames:string[]; catalog:PluginSummary}
interface PluginChange {plugin:PluginSummary; issues:string[]}

const viewHeaders=()=>({"X-FF-View":pageId});
const projectQuery=(project?:string)=>project ? "?" + new URLSearchParams({project}) : "";
export const pluginCatalog=(project?:string,signal?:AbortSignal)=>request<PluginCatalog>("/plugins"+projectQuery(project),{
  headers:viewHeaders(),signal,
});
export function previewPlugin(file:File,project?:string) {
  const body=new FormData();
  body.append("file",file,file.name);
  return request<PluginPreview>("/plugins/preview"+projectQuery(project),{method:"POST",body});
}
export const installPlugin=(previewId:string,binding?:PluginBinding)=>request<PluginChange>("/plugins/install",{
  method:"POST",body:{previewId,binding},
});
export const configurePlugin=(id:string,revision:string,binding:PluginBinding)=>request<PluginChange>("/plugins/"+id+"/bindings",{
  method:"PUT",body:{revision,binding},
});
export const requestPluginSecret=(id:string,revision:string,topic:string,projectPath:string|null,name:string)=>
  request<{confirmationId:string}>("/plugins/"+id+"/request-missing",{
    method:"POST",body:{revision,topic,projectPath,name},
  });
export const uninstallPlugin=(id:string,revision:string,deleteData:boolean)=>
  request<{issues:string[]}>("/plugins/"+id+"?"+new URLSearchParams({revision,deleteData:String(deleteData)}),{method:"DELETE"});
export const pluginToolGrants=(signal?:AbortSignal)=>
  request<PluginToolGrant[]>("/plugins/tool-grants",{headers:viewHeaders(),signal});
export const revokePluginToolGrant=(id:string)=>
  request<void>("/plugins/tool-grants/"+encodeURIComponent(id),{method:"DELETE",headers:viewHeaders()});

export async function exportPlugin(id:string) {
  const response=await fetch("/api/plugins/"+id+"/export",{headers:viewHeaders()});
  if(!response.ok) {
    const result=await response.json().catch(()=>null);
    throw new Error(result?.error??"无法导出插件");
  }
  const url=URL.createObjectURL(await response.blob());
  const link=document.createElement("a");
  link.href=url;
  link.download=id+".zip";
  link.click();
  window.setTimeout(()=>URL.revokeObjectURL(url),1000);
}

export type Operation = {server:string;tool:string;description?:string;selected:string[]};
export interface OperationCatalog {
  version:string; enabled:boolean; tools:Operation[]; windows:{id:string;name:string}[];
}
export const discoverOperations=(id:string,project:string,profile:string,signal:AbortSignal)=>
  request<OperationCatalog>("/plugins/"+id+"/operations/discover",{method:"POST",body:{project,profile},headers:viewHeaders(),signal});
export const saveOperations=(id:string,project:string,profile:string,version:string,enabled:boolean,
  changes:{server:string;tool:string;allow:boolean;windows?:string[]}[])=>
  request<void>("/plugins/"+id+"/operations",{method:"PUT",headers:viewHeaders(),body:{project,profile,version,enabled,changes}});

export const editGrants=(project:string,ids:string[],plugin?:string,enabled?:boolean)=>
  request<void>("/plugins/tool-grants",{method:"PUT",body:{project,ids,plugin,enabled},headers:viewHeaders()});
