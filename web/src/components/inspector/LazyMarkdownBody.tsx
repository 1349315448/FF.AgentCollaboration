import { lazy, Suspense } from "react";

const Inner = lazy(() => import("./MarkdownBody").then(m => ({ default: m.MarkdownBody })));

export function LazyMarkdownBody(props: { content: string; onTaskRecords?: () => void; project?: string }) {
  return <Suspense fallback={<div className="markdown-preview" style={{ whiteSpace: "pre-wrap" }}>{props.content}</div>}>
    <Inner {...props} />
  </Suspense>;
}
