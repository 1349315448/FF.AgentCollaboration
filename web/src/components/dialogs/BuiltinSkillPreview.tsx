import { useEffect, useRef, useState } from "react";
import { request } from "../../services/api";
import { MarkdownBody } from "../inspector/MarkdownBody";

interface SkillTopic { id:string; title:string }
export interface BuiltinSkillDocument { content:string; topics?:SkillTopic[] }

export function BuiltinSkillPreview({url,index}:{url:string;index:BuiltinSkillDocument}) {
  const [document,setDocument]=useState<{topic?:string;content:string}>(index);
  const [loading,setLoading]=useState(false);
  const [error,setError]=useState("");
  const requestInFlight=useRef<AbortController|null>(null);
  useEffect(()=>()=>requestInFlight.current?.abort(),[]);

  async function select(topic?:string) {
    requestInFlight.current?.abort();
    setError("");
    if (topic===document.topic || topic===undefined) {
      if (topic===undefined) setDocument(index);
      setLoading(false);
      return;
    }
    const control=new AbortController();
    requestInFlight.current=control;
    setLoading(true);
    try {
      const page=await request<BuiltinSkillDocument>(url+"?"+new URLSearchParams({topic}),{signal:control.signal});
      if (!control.signal.aborted) setDocument({topic,content:page.content});
    } catch(error) {
      if (!control.signal.aborted) setError((error as Error).message);
    } finally {
      if (!control.signal.aborted) setLoading(false);
    }
  }

  return <>
    {!!index.topics?.length && <nav className="builtin-skill-topics" aria-label="技能专题">
      <button type="button" className="ui-button ui-button--ghost ui-button--compact"
        aria-pressed={document.topic===undefined} onClick={()=>void select()}>主目录</button>
      {index.topics.map(topic=><button key={topic.id} type="button" className="ui-button ui-button--ghost ui-button--compact"
        aria-pressed={topic.id===document.topic} onClick={()=>void select(topic.id)}>{topic.title}</button>)}
    </nav>}
    {loading && <p role="status" className="skill-status">正在读取专题…</p>}
    {error && <p role="alert" className="form-error">{error}</p>}
    <article className="markdown-preview builtin-skill-content" aria-label="Skill 正文" aria-busy={loading}>
      <MarkdownBody content={document.content}/>
    </article>
  </>;
}
