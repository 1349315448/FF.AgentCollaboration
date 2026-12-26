import { openInspectorView } from "../../store/layoutActivity";
import { PreviewLink } from "../inspector/PreviewLink";
import Markdown, {defaultUrlTransform} from "react-markdown";
import remarkGfm from "remark-gfm";
import { isValidElement, memo, useMemo, useRef, useState, type ReactNode } from "react";
import { highlightCode } from "../../services/codeHighlight";
import { projectMarkdownLink } from "../../services/projectMarkdownLink";
import { webHref } from "../../services/webLinks";
import { copyText } from "../../services/clipboard";
import { toast } from "../../services/feedback";
import { DataChart } from "../common/DataReport";
import { parseChartSpec } from "../common/chatReportParser";

function CodeBlock({children,plain}:{children:ReactNode;plain?:boolean}) {
  const code=isValidElement<{children?:ReactNode;className?:string}>(children) ? children.props : null;
  const language=/\blanguage-([a-z0-9_+-]+)/i.exec(code?.className??"")?.[1]?.toLowerCase()??"";
  const text=String(code?.children??"").replace(/\n$/,"");
  const chartSpec=useMemo(()=>language==="chart"||language==="ff-chart"?parseChartSpec(text):null,[text,language]);
  const html=useMemo(()=>chartSpec||plain?null:highlightCode(text,language,true),[text,language,chartSpec,plain]);
  const [copied,setCopied]=useState(false);
  if (chartSpec) return <DataChart spec={chartSpec} raw={text}/>;
  if (plain) return <pre>{children}</pre>;
  return <div className="platform-code-block">
    <div className="platform-code-head"><span>{language||"代码"}</span>
      <button className="text-button" type="button" onClick={async()=>{
        try { await copyText(text); setCopied(true); } catch { toast("复制失败","error"); }
      }}>{copied?"已复制":"复制"}</button>
    </div>
    <pre>{html===null?<code>{text}</code>:<code className="hljs" dangerouslySetInnerHTML={{__html:html}}/>}</pre>
  </div>;
}

function MarkdownTable({children}:{children?:ReactNode}) {
  const ref=useRef<HTMLTableElement>(null);
  const [copied,setCopied]=useState(false);
  function copyTsv() {
    const table=ref.current;
    if (!table) return;
    const tsv=Array.from(table.querySelectorAll("tr")).map(tr=>
      Array.from(tr.children).map(cell=>(cell.textContent??"").replace(/[\r\n\t]+/g," ")).join("\t")
    ).join("\n");
    void copyText(tsv).then(()=>{setCopied(true);setTimeout(()=>setCopied(false),1500);},()=>toast("复制失败","error"));
  }
  return <div className="data-table-card">
    <div className="data-table-toolbar">
      <span>表格</span>
      <button type="button" className="text-button" onClick={copyTsv}>{copied?"已复制":"复制表格"}</button>
    </div>
    <div className="platform-table-scroll data-table-scroll"><table ref={ref} className="data-table">{children}</table></div>
  </div>;
}

export const MarkdownBody=memo(function MarkdownBody({content,onTaskRecords,project}:{content:string;onTaskRecords?:()=>void;project?:string}) {
  return <Markdown skipHtml remarkPlugins={[remarkGfm]}
    urlTransform={(url,key)=>key==="href" && project && projectMarkdownLink(url,project)?url:defaultUrlTransform(url)}
    components={{
      a:({href,children})=>{
        if (href==="records/" && onTaskRecords)
          return <a href="#topic-task-records" onClick={event=>{event.preventDefault();onTaskRecords();}}>{children}</a>;
        const external=href && (href.startsWith("/api/")?href:webHref(href));
        if (external)
          return <PreviewLink href={external}>{children}</PreviewLink>;
        const file=href && project ? projectMarkdownLink(href,project) : undefined;
        return file && project ? <button className="platform-file-link" type="button" title={file.path}
          onClick={()=>openInspectorView({kind:"file",project,path:file.path,line:file.line})}>
          {file.name}{file.line?":"+file.line:""}
        </button> : <span>{children}</span>;
      },
      pre:({children}:{children?:ReactNode})=><CodeBlock plain={!project}>{children}</CodeBlock>,
      table:({children}:{children?:ReactNode})=><MarkdownTable>{children}</MarkdownTable>,
      img:({alt})=><span>{alt}</span>
    }}>{content}</Markdown>;
});
