import type { ChatPost } from "./chatModel";

// 只逐字段核对本次收到的 JSON 行。服务端新增字段、回执、撤权与附件过期同样参与比较。
export function stablePage(previous:ChatPost[], incoming:ChatPost[]){
  if(!incoming.length || !previous.length)return incoming;
  const byId=new Map(previous.map(post=>[post.id,post]));
  return incoming.map(post=>{
    const old=byId.get(post.id);
    return old && JSON.stringify(old)===JSON.stringify(post)?old:post;
  });
}

export function sameRows(previous:ChatPost[], next:ChatPost[]){
  return previous.length===next.length && previous.every((row,i)=>row===next[i])?previous:next;
}
