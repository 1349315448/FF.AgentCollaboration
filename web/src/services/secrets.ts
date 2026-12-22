import { request } from "./api";
import { pageId } from "./workbenchPage";

export interface SecretMetadata {
  id:string; name:string; plain?:boolean; kind:SecretKind; scope:"global"|"project";
  projectPath?:string|null; description?:string|null; revision:string;
  fileName?:string|null; contentType?:string|null; byteSize?:number|null;
}

export type SecretKind = "text"|"file";
export const secretFileLimit=2*1024*1024;

export function secretFileSize(bytes: number) {
  if(bytes<1024) return bytes+" B";
  const unit=bytes<1048576 ? {size:1024,label:"KiB"} : {size:1048576,label:"MiB"};
  return new Intl.NumberFormat(undefined,{maximumFractionDigits:2}).format(bytes/unit.size)+" "+unit.label;
}

export function secretUpload(metadata:unknown,file:File|null) {
  if(!file) return metadata;
  const form=new FormData();
  form.set("metadata",JSON.stringify(metadata));
  form.set("file",file,file.name);
  return form;
}

export function secretCatalog(signal:AbortSignal) {
  return request<{secrets:SecretMetadata[];projects:string[];plainValues:Record<string,string>}>("/secrets",{signal,headers:{"X-FF-View":pageId}});
}
