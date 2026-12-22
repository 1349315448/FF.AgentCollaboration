import {pageId, remoteWorkbench} from "./workbenchPage";
import {portalAttachmentRoute,uploadPortalForm} from "./portalUpload";

const bufferedFormLimit = 50 * 1024 * 1024;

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
  const response = direct ? await uploadPortalForm(url,body,headers,signal) : await fetch(url,options);
  const result = response.status === 204 ? null : await response.json().catch(() => null);
  if (!response.ok) throw Object.assign(new Error(result?.error || "操作失败，请检查工作台连接"), { status:response.status });
  return result;
}
