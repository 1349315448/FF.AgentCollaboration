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

export function previewCache(topic:string,days:number,signal:AbortSignal) {
  return request<CachePreview>(`/topics/${topic}/output-cache/preview`,{method:"POST",body:{days},signal});
}

export function cleanCache(topic:string,{days,token}:CachePreview) {
  return request<{count:number;bytes:number;failed:number}>(`/topics/${topic}/output-cache/clean`,{method:"POST",body:{days,token}});
}
