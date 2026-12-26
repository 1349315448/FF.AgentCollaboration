import { request } from "./api";

export interface CachePreview {
  group:string;
  folder:string;
  days:number;
  token:string;
  count:number;
  bytes:number;
  files:{name:string;bytes:number;modifiedUtc:string}[];
  skipped:{reason:string;count:number}[];
}

export type OutputCleanupCategory = "clean" | "confirm" | "keep";

export interface OutputCleanupEntry {
  path:string;
  name:string;
  isDirectory:boolean;
  bytes:number;
  fileCount:number;
  modifiedUtc:string;
  category:OutputCleanupCategory;
  reason:string;
  defaultSelected:boolean;
  group:string;
  historicalPackage:boolean;
  attachmentCount:number;
}

export interface OutputCleanupPreview {
  token:string;
  project:string;
  folder:string;
  days:number;
  totalBytes:number;
  cleanCount:number;
  cleanBytes:number;
  confirmCount:number;
  confirmBytes:number;
  keepCount:number;
  keepBytes:number;
  items:OutputCleanupEntry[];
  truncated:boolean;
}

export interface OutputCleanupResult {
  deleted:number;
  freedBytes:number;
  failed:number;
  errors:string[];
}

export function previewCache(topic:string,days:number,signal:AbortSignal) {
  return request<CachePreview>(`/topics/${topic}/output-cache/preview`,{method:"POST",body:{days},signal});
}

export function cleanCache(topic:string,{days,token}:CachePreview) {
  return request<{count:number;bytes:number;failed:number}>(`/topics/${topic}/output-cache/clean`,{method:"POST",body:{days,token}});
}

export function previewOutputCleanup(project:string,days:number,signal:AbortSignal) {
  return request<OutputCleanupPreview>("/projects/output-cleanup/preview",{method:"POST",body:{project,days},signal});
}

export function cleanOutputCleanup(project:string,days:number,token:string,paths:string[],confirmAttachments:boolean) {
  return request<OutputCleanupResult>("/projects/output-cleanup/clean",{method:"POST",body:{project,days,token,paths,confirmAttachments}});
}
