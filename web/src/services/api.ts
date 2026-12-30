import {pageId, remoteWorkbench, beforePrivacyLock, onPageRetired, lockWorkbenchPage} from "./workbenchPage";
import {portalAttachmentRoute,uploadPortalForm} from "./portalUpload";

const bufferedFormLimit = 50 * 1024 * 1024;
const maxReadCacheEntries = 80;
const cacheableReadPattern = /^\/(state|engines(?:\/capabilities)?|workspace\/(?:tree|tasks)|topics\/[a-f0-9]{32}\/chat(?:\/links)?)(?:\?|$)/i;
const readCache = new Map<string, { etag: string; data: unknown }>();
let cacheEpoch = 0;

function cloneValue<T>(value: T): T {
  if (typeof structuredClone === "function") return structuredClone(value);
  return JSON.parse(JSON.stringify(value)) as T;
}

export function clearRemoteReadCache() {
  cacheEpoch++;
  readCache.clear();
}

if (typeof window !== "undefined" && typeof window.addEventListener === "function") {
  beforePrivacyLock(clearRemoteReadCache);
  onPageRetired(clearRemoteReadCache);
}

function storeCachedRead(path: string, etag: string, data: unknown) {
  if (readCache.has(path)) readCache.delete(path);
  while (readCache.size >= maxReadCacheEntries) {
    const oldest = readCache.keys().next().value;
    if (oldest === undefined) break;
    readCache.delete(oldest);
  }
  readCache.set(path, { etag, data: cloneValue(data) });
}

function smallForm(form:FormData) {
  let size=0;
  for (const [name,value] of form) {
    // Reserve room for MIME headers and UTF-8 field names before buffering.
    size+=512+name.length*3+(typeof value==="string" ? value.length*3 : value.size+value.name.length*3);
    if (size>bufferedFormLimit) return false;
  }
  return true;
}

async function encodeForm(form:FormData) {
  const inMemory=new FormData();
  for (const [name,value] of form) {
    if (typeof value==="string") inMemory.append(name,value);
    else inMemory.append(name,new Blob([await value.arrayBuffer()],{type:value.type}),value.name);
  }
  return new Response(inMemory);
}

interface RequestOptions { method?: string; body?: unknown; signal?: AbortSignal; headers?:HeadersInit }
export async function request<T = unknown>(path: string, { method = "GET", body, signal, headers:extraHeaders }: RequestOptions = {}): Promise<T> {
  const headers = new Headers(extraHeaders);
  const options: RequestInit = { method, signal, headers };
  if (method !== "GET" && pageId) headers.set("X-FF-View", pageId);
  const url="/api"+path;
  const direct=remoteWorkbench && method==="POST" && body instanceof FormData && portalAttachmentRoute(url)
    && new URLSearchParams(window.location.search).get("upload")==="1";
  if (!direct && body instanceof FormData) {
    const controlled=!remoteWorkbench && typeof navigator!=="undefined" && navigator.serviceWorker?.controller;
    const encoded=(remoteWorkbench || controlled) && smallForm(body) ? await encodeForm(body) : null;
    const type=encoded?.headers.get("Content-Type");
    if (encoded && type) {
      headers.set("Content-Type",type);
      options.body=await encoded.arrayBuffer();
    } else options.body = body;
  } else if (!direct && body instanceof Blob) {
    headers.set("Content-Type","application/octet-stream");
    options.body=body;
  } else if (!direct && body != null) {
    headers.set("Content-Type", "application/json");
    options.body = JSON.stringify(body);
  }
  const syncRead = remoteWorkbench && method==="GET" && /^\/(state|topics\/[^/]+\/chat)(?:\?|$)/.test(path);
  const canEtag = method==="GET" && cacheableReadPattern.test(path) &&
    !headers.has("If-None-Match") && !/no-cache/i.test(headers.get("Cache-Control") ?? "");
  const requestEpoch = cacheEpoch;
  const cached = canEtag ? readCache.get(path) : undefined;
  if (cached) headers.set("If-None-Match", cached.etag);
  let response:Response;
  try {
    response = direct ? await uploadPortalForm(url,body,headers,signal) : await fetch(url,options);
  } catch (error) {
    if (!syncRead || signal?.aborted) throw error;
    throw Object.assign(new Error("暂未连上主电脑"),{transientRead:true});
  }
  if (canEtag && requestEpoch !== cacheEpoch) {
    throw Object.assign(new DOMException("缓存上下文已变更", "AbortError"), { staleCache: true });
  }
  if (response.status === 304) {
    if (cached && requestEpoch === cacheEpoch) {
      storeCachedRead(path, cached.etag, cached.data);
      return cloneValue(cached.data) as T;
    }
    const retryHeaders = new Headers(extraHeaders);
    retryHeaders.delete("If-None-Match");
    response = await fetch(url, { method, signal, headers: retryHeaders });
    if (canEtag && requestEpoch !== cacheEpoch) {
      throw Object.assign(new DOMException("缓存上下文已变更", "AbortError"), { staleCache: true });
    }
  }
  if(response.status===423){
    lockWorkbenchPage();
    throw Object.assign(new Error("工作台已锁定"),{status:423});
  }
  const result = response.status === 204 ? null : await response.json().catch(() => null);
  if (canEtag && requestEpoch !== cacheEpoch) {
    throw Object.assign(new DOMException("缓存上下文已变更", "AbortError"), { staleCache: true });
  }
  const transientRead = syncRead && !result?.error &&
    (response.ok ? result===null : response.status===408 || response.status>=500);
  if (transientRead || !response.ok) throw Object.assign(
    new Error(result?.error || (syncRead ? "暂时无法读取工作台数据" : "操作失败，请检查工作台连接")),
    {status:response.status,transientRead});
  if (canEtag && requestEpoch === cacheEpoch) {
    const etag = response.headers.get("ETag");
    if (etag && result !== null) storeCachedRead(path, etag, result);
  }
  return result;
}
