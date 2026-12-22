import hljs from "highlight.js/lib/core";
import csharp from "highlight.js/lib/languages/csharp";
import typescript from "highlight.js/lib/languages/typescript";
import javascript from "highlight.js/lib/languages/javascript";
import json from "highlight.js/lib/languages/json";
import css from "highlight.js/lib/languages/css";
import xml from "highlight.js/lib/languages/xml";
import python from "highlight.js/lib/languages/python";
import bash from "highlight.js/lib/languages/bash";
import powershell from "highlight.js/lib/languages/powershell";

import sql from "highlight.js/lib/languages/sql";

const grammars={csharp,typescript,javascript,json,css,xml,python,bash,powershell,sql};
Object.entries(grammars).forEach(([id,language])=>hljs.registerLanguage(id,language));
const aliases:Record<string,string>={cs:"csharp",js:"javascript",jsx:"javascript",mjs:"javascript",ts:"typescript",tsx:"typescript",
  html:"xml",csproj:"xml",py:"python",sh:"bash",ps1:"powershell"};

export function highlightCode(content:string,tag:string,auto=false) {
  if (content.length>100000) return null;
  const key=tag.toLowerCase(), language=Object.hasOwn(aliases,key)?aliases[key]:key;
  return Object.hasOwn(grammars,language) ? hljs.highlight(content,{language,ignoreIllegals:true}).value :
    auto && !tag && content.length<=12000 ? hljs.highlightAuto(content).value : null;
}
