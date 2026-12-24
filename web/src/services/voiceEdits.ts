import {mentionText,replaceText,type ChatDraft} from "../components/chat/chatDraft";
import type {Composition} from "./voiceEditor";

type Entry={before:ChatDraft;after:ChatDraft;addition:boolean};
export class VoiceEdits {
  private entries:Entry[]=[];
  get count(){return this.entries.length;}
  reset(){this.entries=[];}
  record(before:ChatDraft,after:ChatDraft,op:string){
    if(op==="undo"){this.entries.pop();return;}
    if(before===after)return;
    if(this.entries.at(-1)?.after!==before)this.reset();
    if(before.text===after.text)return;
    this.entries.push({before,after,addition:op==="append"||op==="write"||op==="talk"});
    if(this.count>5)this.entries.shift();
  }
  apply(edit:Composition,draft:ChatDraft,field:HTMLTextAreaElement){
    const mark=draft.mentions[0],op=edit.operation;
    if(!mark||mark.start!==0||draft.mentions.length!==1||mark.target.key!==edit.choices[0].id)
      throw Error("收件人已变更，请手动检查");
    const start=mentionText(mark).length;
    const body=start+(draft.text[start]===" "?1:0);
    if(op==="undo"||op==="remove_last"){
      const last=this.entries.at(-1);
      if(!last||last.after!==draft||op==="remove_last"&&!last.addition)
        throw Error("没有可定位的语音片段");
      return last.before;
    }
    if(op==="remove_selection"){
      const a=field.selectionStart,b=field.selectionEnd;
      if(a<body||b<=a)throw Error("请只选中正文");
      return replaceText(draft,a,b,"");
    }
    if(op==="clear"||op==="revise"){
      if(!window.confirm("将"+(op==="clear"?"清空":"替换")+" @"+edit.choices[0].name+" 的全部正文，保留收件人。继续吗？"))
        throw Error("已保留原稿");
      return replaceText(draft,body,draft.text.length,edit.body);
    }
    if(op==="edit"&&edit.original){
      const indexes:number[]=[];
      for(let i=draft.text.indexOf(edit.original,body);i>=0;i=draft.text.indexOf(edit.original,i+1))indexes.push(i);
      if(!indexes.length)throw Error("没找到原词，草稿已保留");
      const choice=indexes.length===1?1:Number(window.prompt("请选择要修改的序号\n"+indexes.slice(0,10)
        .map((i,n)=>(n+1)+" · "+draft.text.slice(Math.max(body,i-6),i+edit.original!.length+6)).join("\n")));
      const i=indexes[choice-1];
      if(i===undefined||choice>10)throw Error("未指定位置，草稿已保留");
      if(!window.confirm("将第 "+choice+" 处「"+edit.original+"」"+(edit.body?"改为「"+edit.body+"」":"删除")+"？"))
        throw Error("已保留原稿");
      return replaceText(draft,i,i+edit.original.length,edit.body);
    }
    if(op==="review")return draft;
    throw Error("请明确修改范围");
  }
}
