import { memo, useLayoutEffect, useMemo, useRef } from "react";
import { highlightCode } from "../../services/codeHighlight";
export default memo(function CodeText({path,content,reveal}:{path:string;content:string;reveal?:{line?:number;sequence:number}}) {
  const scroll=useRef<HTMLDivElement>(null);
  const language=path.split(".").pop()??"";
  const html=useMemo(()=>highlightCode(content,language),[content,language]);
  const lines=useMemo(()=>Array.from({length:content.split(/\r\n|\r|\n/).length},(_,i)=>i+1).join("\n"),[content]);
  useLayoutEffect(()=>{
    const node=scroll.current, gutter=node?.querySelector("pre");
    if (node && gutter && reveal?.line) node.scrollTop=(reveal.line-1)*(parseFloat(getComputedStyle(gutter).lineHeight)||20);
  },[reveal,content]);
  return <div className="source-scroll" ref={scroll} tabIndex={0} aria-label="源代码"><pre aria-hidden="true" className="line-numbers">{lines}</pre>
    {html===null?<pre><code>{content}</code></pre>:<pre><code dangerouslySetInnerHTML={{__html:html}}/></pre>}</div>;
});
