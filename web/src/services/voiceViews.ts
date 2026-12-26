import { openInspectorView, mobileSurfaceCommand } from "../store/layoutActivity";
import { openSettings } from "../store/settingsActivity";
import {attachmentRoute} from "./chatAttachment";
import {navigation} from "./navigation";
import {selectedTopicId} from "../store/workbenchStore";
import {remoteWorkbench} from "./workbenchPage";
import {request} from "./api";
import {webHref} from "./webLinks";

interface Command {
  topicId:string;view?:string;
  item?:{post:string;key?:string;name:string;link?:string};
}
function visible(sel:string){
  const el=document.querySelector<HTMLElement>(sel);
  return el?.getClientRects().length?el:null;
}

// Establish an isolated empty tab before navigating. A bare noopener open returns null even on success.
function openLink(value:string|undefined,manual:(href:string)=>void){
  const href=value&&webHref(value);
  if(!href)return false;
  const tab=window.open("about:blank","_blank");
  if(!tab){manual(href);return false;}
  try{
    tab.opener=null;
    const link=tab.document.createElement("a");
    link.rel="noopener noreferrer";link.referrerPolicy="no-referrer";
    link.href=href;
    tab.document.body.append(link);
    link.click();
    return true;
  }catch{tab.close();manual(href);return false;}
}

export async function openVoiceView({topicId,view,item}:Command,signal:AbortSignal,manual:(href:string)=>void){
  const active=()=>!signal.aborted&&!document.hidden&&selectedTopicId===topicId;
  async function shown(selector:string){
    const limit=performance.now()+2500;
    while(active()&&performance.now()<limit){
      await new Promise(requestAnimationFrame);
      if(visible(selector))return active();
    }
    return false;
  }
  if(document.querySelector("dialog:modal")||!await navigation.voiceTopic(topicId,signal)||!active())return false;
  if(!view)return true;
  switch(view){
    case "settings":
      if (!openSettings()) return false;
      return shown("#settings-dialog[open],.mobile-settings:not([hidden])");
    case "chat":case "workstation":case "tiles":{
      const chat=view==="chat";
      navigation.setWorkspaceMode(view);
      if(!chat)navigation.returnToWorkstations();
      navigation.showWorkspaceSurface(chat?"chat":"terminal");
      if(!mobileSurfaceCommand.request(chat?"chat":"terminal"))return false;
      return shown('#workspace-stage[data-mode="'+view+'"] '+(chat?"#group-chat-input":view==="tiles"?":is(#collaboration,#tiles-empty)":"#workstation-overview"));
    }
    case "inspector":navigation.openInspector();return shown("#inspector-shell");
    case "files":case "kb":{
      const section=view==="kb"?"knowledge":"files";
      if(!document.querySelector("#inspector-tab-"+section+":not([disabled]):not([hidden])"))return false;
      if(!openInspectorView({kind:"section",section}))return false;
      return shown('#inspector-tab-'+section+'[aria-selected=true]');
    }
    case "collab":case "schedules":{
      const button=visible('.chat-header button[data-voice-view="'+view+'"]:not(:disabled)');
      if(!button)return false;
      button.click();
      return shown(view==="collab"?"#group-collaboration-dialog:modal":".schedule-dialog:modal");
    }
    case "link":return openLink(item?.link,manual);
    case "folder":case "preview":{
      if(!item?.key||!item.post)return false;
      const route=attachmentRoute(topicId,item.post,item.key);
      if(view==="folder"){
        if(remoteWorkbench)return false;
        await request(route+"/open-folder",{method:"POST",signal});
        return active();
      }
      if(!openInspectorView({kind:"attachments",selection:{selected:item.key,files:[{name:item.name,key:item.key,route}]}}))return false;
      return shown('#inspector-shell [data-voice-preview="'+CSS.escape(route)+'"]');
    }
    default:return false;
  }
}
