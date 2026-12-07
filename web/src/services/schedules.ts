import { request } from "./api";
import { pageId } from "./workbenchPage";

export interface ScheduleRule {
  kind:"once"|"interval"|"cron";
  intervalSeconds?:number|null;
  activeWindow?:{start:string;end:string}|null;
  cron?:string|null;
  maxRuns?:number|null;
}

export interface Schedule {
  id:string;
  name:string;
  targetName?:string|null;
  message:string;
  status:"enabled"|"paused"|"completed";
  rule:ScheduleRule;
  nextRunUtc?:number|null;
  lastRunUtc?:number|null;
  lastOutcome?:string|null;
  runCount:number;
}

export const scheduleOutcomes:Record<string,string>={
  queued:"已在群聊派单",
  skipped_busy:"上一轮尚未结案，已跳过",
  skipped_offline:"目标 Agent 离线，已跳过",
  skipped_window:"当前不在生效时间区间，已跳过",
  skipped_interval:"距离上次派单不足 60 秒，已跳过",
  stopped_archived:"小组已归档，已暂停",
  stopped_target:"目标 Agent 已移除或不可接收，已暂停"
};

export const schedulePresets=[
  {label:"＋ 单次提醒",example:"请创建一个 10 分钟后执行的单次提醒定时任务："},
  {label:"＋ 每小时巡检",example:"请创建一个每小时整点执行的定时任务："},
  {label:"＋ 每日定时",example:"请创建一个每天 09:00 执行的定时任务："},
  {label:"＋ 每周定时",example:"请创建一个每周一 09:00 执行的定时任务："}
];

export function scheduleTime(value:number,timeZone?:string) {
  return new Date(value*1000).toLocaleString("zh-CN",{year:"numeric",month:"2-digit",day:"2-digit",
    hour:"2-digit",minute:"2-digit",second:"2-digit",hour12:false,timeZone});
}

const route=(topic:string)=>`/topics/${topic}/schedules`;
export const readSchedules=(topic:string,signal:AbortSignal)=>
  request<{timeZone:string;tasks:Schedule[]}>(route(topic),{signal,headers:{"X-FF-View":pageId}});
export const toggleSchedule=(topic:string,id:string,enabled:boolean)=>
  request(route(topic)+"/"+id,{method:"PUT",body:{enabled}});
export const triggerSchedule=(topic:string,id:string)=>
  request<{outcome:string}>(route(topic)+"/"+id+"/trigger",{method:"POST"});
export const deleteSchedule=(topic:string,id:string)=>
  request(route(topic)+"/"+id,{method:"DELETE"});
