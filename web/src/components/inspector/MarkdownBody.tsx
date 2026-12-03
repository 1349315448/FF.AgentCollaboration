import Markdown, {defaultUrlTransform} from "react-markdown";
import remarkGfm from "remark-gfm";
import { isValidElement, memo, useMemo, useState, type ReactNode } from "react";
import { highlightCode } from "../../services/codeHighlight";
import { projectMarkdownLink } from "../../services/projectMarkdownLink";
import { copyText } from "../../services/clipboard";
import { toast } from "../../services/feedback";

function CodeBlock({children}:{children:ReactNode}) {
  const code=isValidElement<{children?:ReactNode;className?:string}>(children) ? children.props : null;
  const language=/\blanguage-([a-z0-9_+-]+)/i.exec(code?.className??"")?.[1]??"";
  const text=String(code?.children??"").replace(/\n$/,"");
  const html=useMemo(()=>highlightCode(text,language,true),[text,language]);
  const [copied,setCopied]=useState(false);
  return <div className="platform-code-block">
    <div className="platform-code-head"><span>{language||"代码"}</span>
      <button className="text-button" type="button" onClick={async()=>{
        try { await copyText(text); setCopied(true); } catch { toast("复制失败","error"); }
      }}>{copied?"已复制":"复制"}</button>
    </div>
    <pre>{html===null?<code>{text}</code>:<code className="hljs" dangerouslySetInnerHTML={{__html:html}}/>}</pre>
  </div>;
}

export const MarkdownBody=memo(function MarkdownBody({content,onTaskRecords,project}:{content:string;onTaskRecords?:()=>void;project?:string}) {
  return <Markdown skipHtml remarkPlugins={[remarkGfm]}
    urlTransform={(url,key)=>key==="href" && project && projectMarkdownLink(url,project)?url:defaultUrlTransform(url)}
    components={{
      a:({href,children})=>{
        if (href==="records/" && onTaskRecords)
          return <a href="#topic-task-records" onClick={event=>{event.preventDefault();onTaskRecords();}}>{children}</a>;
        if (href && /^https?:\/\//i.test(href))
          return <a href={href} target="_blank" rel="noopener noreferrer">{children}</a>;
        const file=href && project ? projectMarkdownLink(href,project) : undefined;
        return file ? <button className="platform-file-link" type="button" title={file.path}
          onClick={()=>window.dispatchEvent(new CustomEvent("ff:locate-file",{detail:{project,path:file.path,line:file.line}}))}>
          {file.name}{file.line?":"+file.line:""}
        </button> : <span>{children}</span>;
      },
      ...(project?{
        pre:({children}:{children?:ReactNode})=><CodeBlock>{children}</CodeBlock>,
        table:({children}:{children?:ReactNode})=><div className="platform-table-scroll"><table>{children}</table></div>
      }:{}),
      img:({alt})=><span>{alt}</span>
    }}>{content}</Markdown>;
});
