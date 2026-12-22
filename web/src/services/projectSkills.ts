import { request } from "./api";
import { pageId } from "./workbenchPage";

export interface ProjectSkill { key:string; name:string; origin:string; engines:string[]; title?:string }

export function projectSkills(topicId:string,signal?:AbortSignal) {
  return request<ProjectSkill[]>("/topics/"+encodeURIComponent(topicId)+"/project-skills",
    {signal,headers:{"X-FF-View":pageId}});
}
