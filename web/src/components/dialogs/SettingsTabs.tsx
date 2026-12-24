import {useId,type ReactNode} from "react";
import "./settingsTabs.css";

export function SettingsTabs({label,titles,index,onSelect,children}:{label:string;titles:string[];index:number;onSelect:(i:number)=>void;children:ReactNode[]}){
  const id=useId();
  return <>
    <div className="settings-tab-list" role="tablist" aria-label={label}>
      {titles.map((text,i)=><button type="button" key={i} role="tab" id={id+"-tab"+i}
        aria-controls={id+"-panel"+i} aria-selected={index===i} tabIndex={index===i?0:-1}
        onClick={()=>onSelect(i)} onKeyDown={event=>{
          const next=({Home:0,End:titles.length-1,ArrowLeft:(i+titles.length-1)%titles.length,
            ArrowRight:(i+1)%titles.length} as Record<string,number>)[event.key];
          if(next===undefined)return;
          event.preventDefault();onSelect(next);document.getElementById(id+"-tab"+next)?.focus();
        }}>{text}</button>)}
    </div>
    {children.map((content,i)=><div key={i} role="tabpanel" id={id+"-panel"+i} className="settings-tab-panel"
      aria-labelledby={id+"-tab"+i} tabIndex={0} hidden={index!==i}>{content}</div>)}
  </>;
}
