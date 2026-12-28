import { Component, type RefObject, type ReactNode } from "react";
import type { ChatPost, UserConfirmation } from "./chatModel";

type Props={
  list:RefObject<HTMLDivElement|null>; rows:ChatPost[]; groups:Map<string,UserConfirmation[]>; anchors:Map<string,string>;
  header:ReactNode; follow:RefObject<boolean>; busy:boolean; onScroll:()=>void;
  visible:boolean; receipt?:string; children:(post:ChatPost)=>ReactNode;
};
type Anchor={id:string;top:number};
type State={center?:string; keep:string[]};
type Action=(element:HTMLElement)=>void;
const windows=new WeakMap<Element,ChatWindow>();
const rowSelector=":scope > article[data-message]";
const edge=14;

function messageElement(list:Element,id:string){
  const token=CSS.escape(id);
  return list.querySelector<HTMLElement>('[data-message="'+token+'"],[data-card="'+token+'"]') ??
    list.querySelector<HTMLElement>('[data-cards~="'+token+'"]');
}

// 所有定位入口先找实际节点。未挂载的历史行先进入窗口，再滚动或聚焦，批量审批定位到对应子项。
export function findMessage(list:Element|null,id:string,action:Action){
  if(!list)return false;
  const node=messageElement(list,id);
  if(node){action(node);return true;}
  return windows.get(list)?.reveal(id,action)??false;
}

// 以消息 ID 而非页码固定阅读位置。滚动期间只替换窗口两端，保留已打开的交互行。
export class ChatWindow extends Component<Props,State,Anchor|null>{
  state:State={keep:[]};
  private heights=new Map<string,number>();
  private frame=0;
  private observer?:ResizeObserver;
  private list?:HTMLDivElement;
  private target?:Anchor;
  private watch(){
    const list=this.list;
    if(!list || !this.observer)return;
    this.observer.disconnect();
    this.observer.observe(list);
    list.querySelectorAll(rowSelector).forEach(row=>this.observer!.observe(row));
  }
  private measure(){
    this.list?.querySelectorAll<HTMLElement>(rowSelector).forEach(row=>{
      const h=row.getBoundingClientRect().height;
      if(h)this.heights.set(row.dataset.message!,h+parseFloat(getComputedStyle(row).marginBottom));
    });
  }

  componentDidMount(){
    const list=this.props.list.current;
    if(!list)return;
    this.list=list;
    windows.set(list,this);
    list.addEventListener("scroll",this.schedule,{passive:true});
    this.observer=new ResizeObserver(()=>{
      if(!list.clientHeight || !this.props.visible)return;
      // 图片、异步正文或输入区改变高度时，只对仍在跟随尾部的读者补滚。
      if(this.props.follow.current && !this.state.center)list.scrollTop=list.scrollHeight;
      this.measure();
      this.schedule();
    });
    this.watch();
    this.measure();
    this.schedule();
  }
  componentWillUnmount(){
    if(this.list){
      windows.delete(this.list);
      this.list.removeEventListener("scroll",this.schedule);
    }
    this.observer?.disconnect();
    cancelAnimationFrame(this.frame);
  }
  reveal(id:string,action:Action){
    const {rows,anchors,groups}=this.props;
    const card=groups.has(id)?id:[...anchors].find(([,post])=>post===id)?.[0];
    const head=card && groups.get(card)?.[0].id;
    const row=rows.find(p=>p.id===id || p.confirmation && p.confirmation.id===(head||id));
    if(!row)return false;
    this.setState({center:row.id,keep:this.keep()},()=>{
      const el=this.list && messageElement(this.list,id);
      if(el)action(el);
    });
    return true;
  }
  private keep(){
    const keep:string[]=[];
    this.list?.querySelectorAll<HTMLElement>(rowSelector).forEach(row=>{
      // 批量勾选由 useBatchSelection 按 ID 保存，默认选中项也不需要常驻 DOM。
      const editing=Array.from(row.querySelectorAll<HTMLInputElement|HTMLTextAreaElement>("input,textarea"))
        .some(field=>field.type==="checkbox" || field.type==="radio"
          ? !field.closest(".confirmation-batch") && field.matches(":checked")
          : !!field.value);
      if(editing || row.matches(":focus-within") ||
          row.querySelector('details[open]:not(.chat-plugin-commands),[aria-expanded=true],[aria-busy=true],[role=menu]:not([hidden])'))
        keep.push(row.dataset.message!);
    });
    return keep;
  }
  private schedule=()=>{
    if(this.frame || !this.props.visible || this.props.rows.length<=40)return;
    this.frame=requestAnimationFrame(()=>{
      this.frame=0;
      const list=this.list;
      if(!list || !list.clientHeight)return;
      const {top,height}=list.getBoundingClientRect();
      const {rows}=this.props;
      let center:string|undefined;
      if(list.scrollHeight-list.scrollTop-list.clientHeight>=48){
        let gap:HTMLElement|undefined;
        for(const child of list.querySelectorAll<HTMLElement>(rowSelector+",:scope > [data-gap]")){
          const box=child.getBoundingClientRect();
          if(box.bottom<=top)continue;
          if(box.top>=top+height)break;
          if(child.dataset.message){center=child.dataset.message;break;}
          gap=child;
        }
        // 有真实可见行时始终按它补距。仅在滚动条整屏跳进占位区时才反推目标。
        if(!center && gap){
          let i=Number(gap.dataset.gap),offset=gap.getBoundingClientRect().top;
          while(i<rows.length-1 && offset+this.size(rows[i])<=top)offset+=this.size(rows[i++]);
          center=rows[i]?.id;
          if(center)this.target={id:center,top:offset-top};
        }
      }
      const next=center?rows.findIndex(p=>p.id===center):rows.length-1;
      const old=this.state.center?rows.findIndex(p=>p.id===this.state.center):rows.length-1;
      if(this.target || (center && !this.state.center) || Math.abs(next-old)>5 || (!center && this.state.center)){
        this.measure();
        this.setState({center,keep:this.keep()});
      }
    });
  };
  private size(post:ChatPost){return this.heights.get(post.id)??105;}

  getSnapshotBeforeUpdate(){
    if(this.target)return this.target;
    const list=this.list;
    if(!list?.clientHeight)return null;
    const top=list.getBoundingClientRect().top;
    for(const row of list.querySelectorAll<HTMLElement>(rowSelector)){
      const box=row.getBoundingClientRect();
      if(box.top>=top+list.clientHeight)break;
      if(box.bottom>top)return {id:row.dataset.message!,top:box.top-top};
    }
    return null;
  }
  componentDidUpdate(previous:Props,_state:State,anchor:Anchor|null){
    this.target=undefined;
    const list=this.list;
    if(!list)return;
    if(previous.rows!==this.props.rows && this.heights.size){
      const ids=new Set(this.props.rows.map(p=>p.id));
      for(const id of this.heights.keys())if(!ids.has(id))this.heights.delete(id);
    }
    if(list.clientHeight && anchor){
      const row=list.querySelector<HTMLElement>(':scope > [data-message="'+CSS.escape(anchor.id)+'"]');
      if(row)list.scrollTop+=row.getBoundingClientRect().top-list.getBoundingClientRect().top-anchor.top;
      else if(previous.rows!==this.props.rows && this.props.rows.some(p=>p.id===anchor.id)){
        // 接口可能一次补入多页。首帧绘制前重新挂载旧锚点，再按其真实偏移补偿。
        this.target=anchor;
        this.setState({center:anchor.id});
        return;
      }
    }
    this.watch();
    this.measure();
    this.schedule();
  }
  render(){
    const {list,onScroll,busy,header}=this.props;
    return <div className="chat-thread" aria-label="群聊消息" ref={list} onScroll={onScroll} aria-busy={busy}>
      {header}
      {this.messages()}
    </div>;
  }
  private messages(){
    const {rows,receipt,children}=this.props;
    const {center,keep}=this.state;
    if(rows.length<=40)return rows.map(children);
    const index=center?rows.findIndex(p=>p.id===center):-1;
    // 刚从首个 40 条切入窗口时，首行也必须在本次提交内保留。
    const start=Math.max(0,index<0?rows.length-40:index-edge);
    const end=index<0?rows.length:Math.min(rows.length,start+edge*2+1);
    const result:ReactNode[]=[];
    let height=0,first=0;
    const gap=()=>{
      if(height)result.push(<div key={"gap-"+first} data-gap={first} aria-hidden="true" style={{height}}/>);
      height=0;
    };
    rows.forEach((post,i)=>{
      if(i>=start&&i<end || post.id===receipt || keep.includes(post.id)){
        gap();
        result.push(children(post));
      }else{
        if(!height)first=i;
        height+=this.size(post);
      }
    });
    gap();
    return result;
  }
}
