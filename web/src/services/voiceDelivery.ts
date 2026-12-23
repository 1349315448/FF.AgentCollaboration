import type { Draft } from "./voiceSession";
import { request } from "./api";

export const autoKey="ff.voiceAutoSend.v1";
export function autoEnabled(){
  try{return localStorage.getItem(autoKey)==="true";}catch{return false;}
}

// A free-form instruction is not proof of a safe operation. Only routine
// acknowledgements and simple coordination messages may skip the manual card.
export function routineMessage(body:string){
  return /^(?:好的?|收到|明白|谢谢|辛苦了|(?:请)?(?:确认|核对|同步|告知|回复)(?:一下)?(?:研发|开发|测试|会议|项目|工作|今日|今天|明天|本周)?(?:安排|进度|排期|时间|计划)|(?:请)?(?:今天|明天|后天)?(?:上午|下午|晚上)?[一二三四五六七八九十两\d]{1,3}点半?(?:开会|碰面|见面))[。！!？?]?$/u.test(body.trim());
}
interface Member {topicId:string;topicName:string;recipientId:string;name:string}
export async function uniqueRecipient(draft:Draft,signal:AbortSignal){
  const members=await request<Member[]>("/voice/tools/voice_members",{method:"POST",body:{},signal});
  const key=(s:string)=>s.normalize("NFKC").replace(/\s+/g,"").toLowerCase();
  const matches=members.filter(m=>key(m.name)===key(draft.recipient));
  return !!key(draft.recipient)&&matches.length===1&&matches[0].recipientId===draft.card.recipientId&&
    matches[0].topicId===draft.card.topicId&&matches[0].topicName===draft.topic&&
    !members.some(m=>key(m.topicName)===key(draft.topic)&&m.topicId!==draft.card.topicId);
}
