import { type ComponentProps, lazy, Suspense, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { request } from "../../services/api";
import { useMobileViewport } from "../../services/mobileViewport";
import { ChatActivity } from "./ChatActivity";
import { ChatRecentNav } from "./ChatRecentNav";
import { fullControlWorkbench, pageId, remoteWorkbench, onStateChange, beforePrivacyLock, onPrivacyUnlocked } from "../../services/workbenchPage";
import { flushSync } from "react-dom";
import { chatReads, navigation, peerAgentPresence, remoteOnline } from "../../services/navigation";
import { useWorkbench, type Topic } from "../../store/workbenchStore";
import { approvedGroupRecipients, openGroupCollaboration } from "../../services/permanentGroups";
import { ChatComposer, emptyDraft, type ChatDraft } from "./ChatComposer";
import { findMessage } from "./ChatWindow";
import { stablePage, sameRows } from "./chatHistory";
import { ChatThread } from "./ChatThread";
import { replaceText } from "./chatDraft";
const ScheduleDialog = lazy(() => import("./ScheduleDialog").then(m => ({ default: m.ScheduleDialog })));
import { TopicCacheDialog } from "./TopicCacheDialog";
import { TopicActions } from "../layout/TopicActions";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { chatArrivals, chatTargets, groupLinks, mergePosts, position, recentRecipientKeys, type ChatArrival, type ChatFlight, type ChatPost, type ChatPresence } from "./chatModel";
import { agentActivity } from "../workspace/agentSupervision";
import { animateWorkstationArrivals } from "../workspace/workstationFx";
import "../../styles/chat.css";

// 只比较聊天使用的小型 JSON 投影，不能按成员 ID 猜测授权或状态是否变化。
function useChatValue<T>(value:T, key=JSON.stringify(value)){
  const last=useRef({value,key});
  const same=last.current.key===key ? last.current.value : value;
  useLayoutEffect(()=>{last.current={value:same,key};},[same,key]);
  return same;
}
function useChatMap<T>(value:Map<string,T>){
  return useChatValue(value,JSON.stringify([...value]));
}

type Destination={topic:string;id:string};
interface Jump { target?:Destination; clearTarget: (value:undefined)=>void }
export function GroupChat({sentApplication,visible,target,clearTarget}:Jump & {visible:boolean;sentApplication?:{topic:string;id:string}}) {
  const {topic} = useWorkbench(), drafts=useRef(new Map<string,ChatDraft>());
  // The request belongs to its originating topic, even if its composer is remounted before the ACK.
  const listener=useRef<(()=>void)|null>(null);
  const changed=useCallback(()=>listener.current?.(),[]);
  const wasVisible=useRef(visible);
  useLayoutEffect(()=>{
    if (remoteWorkbench && visible && !wasVisible.current && topic)
      void chatReads.get(topic.id)?.refresh(true);
    wasVisible.current=visible;
  },[visible,topic]);
  return topic ? <Group target={target?.topic===topic.id?target:undefined} clearTarget={clearTarget} key={topic.id} topic={topic} visible={visible} drafts={drafts.current} listener={listener} changed={changed} sentApplication={sentApplication?.topic===topic.id?sentApplication.id:undefined}/> : null;
}

type Listener={current:(()=>void)|null};
type DraftStore={drafts:Map<string,ChatDraft>; listener:Listener};
// Keep the shared drafts alive across topic changes, but subscribe only the editor to typing.
function DraftComposer({drafts,listener,displayed,...props}:DraftStore & {
  displayed:ChatPost[];
} & Omit<ComponentProps<typeof ChatComposer>,"draft"|"storedDraft"|"rendered">){
  const [,redraw]=useState(0);
  useLayoutEffect(()=>{
    listener.current=()=>redraw(v=>v+1);
    return ()=>{listener.current=null;};
  },[listener]);
  const topic=props.topic.id;
  const draft=drafts.get(topic)??emptyDraft();
  const id=draft.delivery?.id;
  return <ChatComposer {...props} draft={draft} storedDraft={()=>drafts.get(topic)}
    rendered={!!id&&displayed.some(p=>p.id===id&&p.topic===topic&&p.source==="workbench-user")}/>;
}

function Group({topic,visible,drafts,listener,changed,sentApplication,target,clearTarget}:Jump & {topic:Topic;visible:boolean;drafts:Map<string,ChatDraft>;listener:Listener;changed:()=>void;sentApplication?:string}) {
  const [collapsed,setCollapsed]=useState(false);
  const [recentDrawer,setRecentDrawer]=useState(false);
  const [drawer,setDrawer]=useState(false);
  const {snapshot,rosters,selectedTopicId,switchingTopic,workspaceMode} = useWorkbench();
  const updateDraft=(value:ChatDraft,finish=false)=>{
    const current=drafts.get(topic.id);
    if(current?.delivery && current.requestId!==value.requestId)return;
    drafts.set(topic.id,finish?emptyDraft():value);changed();
  };
  const [posts,setPosts]=useState<ChatPost[]>([]), [history,setHistory]=useState<ChatPost[]>([]);
  const [more,setMore]=useState(true), [loading,setLoading]=useState(false);
  const [syncError,setSyncError]=useState("");
  const [syncRetrying,setSyncRetrying]=useState(false);
  const [syncing,setSyncing]=useState(true), [syncedOnce,setSyncedOnce]=useState(false);
  const [notice,setNotice]=useState(""), [unread,setUnread]=useState(0);
  const [cacheOpen,setCacheOpen]=useState(false);
  const [schedules,setSchedules]=useState(false);
  const list = useRef<HTMLDivElement>(null), atBottom=useRef(true);
  const known=useRef<Set<string>|null>(null);
  const previousFloor=useRef(""),pendingFlights=useRef<ChatFlight[]>([]);
  const pendingArrivals=useRef<ChatArrival[]>([]);
  const displayedRef=useRef<ChatPost[]>([]);
  const route="/topics/"+topic.id+"/chat";
  const viewHeaders=()=>pageId ? {"X-FF-View":pageId} : undefined;
  const sync=useCallback(async(signal?:AbortSignal)=>{
    const data = stablePage(displayedRef.current,await request<ChatPost[]>(route,{headers:viewHeaders(),signal}));
    const earliest=data.at(-1);
    const older=data.length===40 && earliest ? displayedRef.current.filter(post=>position(post)<position(earliest)):[];
    const refresh=older.filter(post=>post.confirmation?.status==="pending" || post.confirmation?.status==="running" ||
      post.authorizations?.some(item=>["pending","scheduling","scheduled"].includes(item.status)) || post.receipts.some(r=>!r.acknowledged &&
      (["pending","writing","sending","accepted","offered","cli_queued","pointer_sent","delivery_uncertain"].includes(r.delivery)||
       ["queued","received","working","replying","need_info"].includes(r.work??"")))).map(post=>post.id);
    // A busy group may already have pushed the acknowledged post off the newest page.
    const receipt=drafts.get(topic.id)?.delivery?.id;
    if(receipt && data.length===40 && !data.some(p=>p.id===receipt) && !refresh.includes(receipt))
      refresh.push(receipt);
    if(signal?.aborted)return;
    // Render the newest page before waiting on any older receipts. The existing
    // per-topic reader still serializes refreshes and rejects cancelled reads.
    const previous=displayedRef.current;
    const publish=()=>{
      setHistory(current=>sameRows(current,data.length<40 ? [] :
        [...new Map([...older,...current].map(post=>[post.id,post])).values()]));
      setPosts(current=>sameRows(current,data));if(data.length<40)setMore(false);
    };
    if(refresh.length)publish();
    const batches:Promise<ChatPost[]>[]=[];
    for(let offset=0;offset<refresh.length;offset+=40)
      batches.push(request<ChatPost[]>(route+"?refresh="+encodeURIComponent(refresh.slice(offset,offset+40).join(",")),{headers:viewHeaders(),signal}));
    const changed=new Map(stablePage(older,(await Promise.all(batches)).flat()).map(post=>[post.id,post]));
    if(signal?.aborted) return;
    if(receipt && changed.has(receipt) && !older.some(p=>p.id===receipt))
      older.push(changed.get(receipt)!);
    if(known.current){
      const recent=new Map([...data,...changed.values()].map(post=>[post.id,post]));
      pendingArrivals.current.push(...chatArrivals(previous,recent.values()));
      // 同一秒内来自不同队列的新消息可能排在已显示消息之前。满页时排除删除消息后补入的旧记录。
      const newPosts=data.filter(post=>!known.current!.has(post.id) && position(post)>=previousFloor.current);
      if(newPosts.length && !atBottom.current) setUnread(count=>count+newPosts.length);
      if (newPosts.length) {
        const alreadyReplied=new Set(previous.flatMap(post=>post.receipts
          .filter(receipt=>receipt.work==="replied").map(receipt=>receipt.id)));
        const flights=newPosts.map(post=>{
          // 本机回给用户的结果用原任务的最终回执标识。按新到旧，同一任务只选最新一条。
          const parent=post.kind==="post" && !post.replyTopic && post.replyTo ? recent.get(post.replyTo) : undefined;
          const result=parent?.source==="workbench-user" && parent.receipts.find(receipt=>
            receipt.target===post.source && receipt.work==="replied" && !receipt.acknowledged && !alreadyReplied.has(receipt.id));
          if (!result) return post;
          alreadyReplied.add(result.id);
          return {...post,finalResult:true};
        });
        pendingFlights.current.push(...flights.reverse());
      }
    }
    known.current=new Set(data.map(item=>item.id));
    previousFloor.current=data.length===40 && earliest?position(earliest):"";
    const refreshed=new Set(refresh);
    const commit=()=>{
      if(!refresh.length){publish();return;}
      setHistory(current=>sameRows(current,[...new Map([...older,...current].map(post=>[post.id,post])).values()]
        .filter(post=>!refreshed.has(post.id)||changed.has(post.id)).map(post=>changed.get(post.id)??post)));
    };
    if (remoteWorkbench || document.body.hasAttribute("data-starting")) flushSync(commit);
    else commit();
  },[route]);
  useLayoutEffect(()=>{
    const control = new AbortController();
    let task:Promise<boolean>|undefined, pending=false, scheduled:number|undefined;
    let lastSuccess=false, lastSuccessAt=0, failures=0, manualPending=false, waiting=false;
    let trailing:number|undefined;
    let retry:number|undefined;
    let retryable=false, showFailure=false;
    const scheduleRetry=()=>{
      if(retryable && !control.signal.aborted && retry===undefined){
        const delay=Math.min(12000,3000*2**Math.min(2,Math.max(0,failures-1)));
        retry=window.setTimeout(()=>{retry=undefined;void read(true);},delay);
      }
    };
    const read=(showIndicator=false,manual=false)=>{
      window.clearTimeout(retry);retry=undefined;
      manualPending ||= manual;
      if(manual) failures=0;
      if(control.signal.aborted)return Promise.resolve(false);
      if(showIndicator) setSyncing(true);
      if(task){pending=true;return task;}
      window.clearTimeout(scheduled);scheduled=undefined;
      task=(async()=>{
        let success=false;
        do {
          pending=false;
          const userRetry=manualPending;
          manualPending=false;
          try {
            await sync(control.signal);
            failures=0;
            lastSuccessAt=Date.now();
            window.clearTimeout(trailing);trailing=undefined;
            waiting=retryable=showFailure=false;
            if(!control.signal.aborted){setSyncError("");setSyncRetrying(false);}
            success=true;
          } catch(error) {
            success=false;
            if(control.signal.aborted) break;
            const failure=error as Error & {transientRead?:boolean;status?:number};
            retryable=remoteWorkbench && (!!failure.transientRead || (failure.status??0)>=500);
            failures=retryable ? failures+1 : 0;
            showFailure=userRetry || !retryable || failures>=3;
            waiting=!!failure.transientRead && !showFailure;
            setSyncRetrying(retryable);
            setSyncError(waiting ? "" : failure.transientRead ? (retryable ? "暂时无法同步，正在自动重试" : "暂时无法同步") : (retryable ? failure.message+"，正在自动重试" : failure.message));
          }
        } while(pending&&!control.signal.aborted);
        return success&&!control.signal.aborted;
      })().then(success=>{
        lastSuccess=success;
        if(!control.signal.aborted){
          // Startup retries are owned by syncPortal until the loading mask is released.
          if(!document.body.hasAttribute("data-starting")) scheduleRetry();
          const finish=()=>{setSyncing(waiting);if(success)setSyncedOnce(true);};
          if(document.body.hasAttribute("data-starting"))flushSync(finish);
          else finish();
        }
        return success;
      }).finally(()=>{
        task=undefined;
      });
      return task;
    };
    const releaseState=onStateChange(change=>{
      if(change?.scope==="state" || (change?.topic && change.topic!==topic.id))return;
      if(task){pending=true;return;}
      if(scheduled==null)scheduled=window.setTimeout(()=>{void read();},160);
    });
    const scheduleTrailing=()=>{
      const elapsed=Date.now()-lastSuccessAt;
      if(elapsed>=1000){void read(true);return;}
      if(trailing===undefined)trailing=window.setTimeout(()=>{trailing=undefined;void read(true);},1000-elapsed);
    };
    const onResume=()=>{if(document.visibilityState==="visible")scheduleTrailing();};
    const onOnline=scheduleTrailing;
    let privacyLocked=false;
    const onLocked=()=>{privacyLocked=true;};
    const onUnlocked=()=>{
      if(!privacyLocked)return;
      privacyLocked=false;
      failures=0;window.clearTimeout(retry);retry=undefined;void read(true);
    };
    const settle=async()=>{
      while(!control.signal.aborted && (task || scheduled!=null)){
        if(!await (task ?? read(true)))return false;
      }
      return lastSuccess && !control.signal.aborted;
    };
    const reads={initial:read(true),refresh:read,settle,get showFailure(){return showFailure;},scheduleRetry};
    chatReads.set(topic.id,reads);
    document.addEventListener("visibilitychange",onResume);
    window.addEventListener("online",onOnline);
    const releaseBeforeLock=beforePrivacyLock(onLocked);
    const releaseOnPrivacyUnlocked=onPrivacyUnlocked(onUnlocked);
    return ()=>{
      control.abort();window.clearTimeout(scheduled);window.clearTimeout(retry);window.clearTimeout(trailing);
      if(chatReads.get(topic.id)===reads)chatReads.delete(topic.id);
      releaseState();
      document.removeEventListener("visibilitychange",onResume);
      window.removeEventListener("online",onOnline);
      releaseBeforeLock();
      releaseOnPrivacyUnlocked();
    };
  },[sync,topic.id]);
  const bottom=useCallback(()=>{if(list.current)list.current.scrollTop=list.current.scrollHeight;atBottom.current=true;setUnread(0);},[]);
  useLayoutEffect(()=>{
    if(!sentApplication)return;
    bottom();
    void chatReads.get(topic.id)?.refresh();
  },[sentApplication,topic.id,bottom]);
  const displayed=useMemo(()=>mergePosts(history,posts),[history,posts]);
  displayedRef.current=displayed;
  useLayoutEffect(()=>{
    if(!list.current)return;
    if(atBottom.current)list.current.scrollTop=list.current.scrollHeight;
    for(const post of pendingFlights.current.splice(0))
      navigation.playChatFlight(post);
    animateWorkstationArrivals(pendingArrivals.current.splice(0));
  },[posts,history]);
  useEffect(()=>{
    if(!target || !syncedOnce || !visible) return;
    const id=target.id;
    if(jumpToPost(id)) {
      atBottom.current=false;
      clearTarget(undefined);
      return;
    }
    const ctrl=new AbortController();
    void request<ChatPost[]>(route+"?refresh="+encodeURIComponent(id),{headers:viewHeaders(),signal:ctrl.signal})
      .then(rows=>{
        if(ctrl.signal.aborted)return;
        if(rows.length && !displayed.some(p=>p.id===id))setHistory(prev=>[...prev.filter(p=>p.id!==id),...rows]);
        else {setNotice("原消息已清理或不可见"); clearTarget(undefined);}
      }).catch(e=>{if(!ctrl.signal.aborted){setNotice(e.message);clearTarget(undefined);}});
    return ()=>ctrl.abort();
  },[target,visible,syncedOnce,displayed,clearTarget]);
  const loadOlder=useCallback(async()=>{
    if(loading||!displayed[0])return;
    setLoading(true);
    try {
      const data=await request<ChatPost[]>(route+"?before="+encodeURIComponent(position(displayed[0])),{headers:viewHeaders()});
      setHistory(old=>[...old,...data]);setMore(data.length===40);
    } catch(e){setNotice((e as Error).message);}
    finally{setLoading(false);}
  },[loading,displayed,route]);
  const onScroll=useCallback(()=>{
    const el=list.current;
    if(!el)return;
    atBottom.current=el.scrollHeight-el.scrollTop-el.clientHeight<48;
    if(atBottom.current)setUnread(0);
  },[]);
  const roster=rosters.get(topic.id)?.members??[];
  const targets=useChatValue(useMemo(()=>chatTargets(snapshot,topic,groupLinks(snapshot,topic)),[snapshot,topic]));
  const agents=new Map<string,ChatPresence>(snapshot?.windows.map(view=>[view.agent.id,{activity:agentActivity(view)}]));
  for (const remote of snapshot?.federation?.remotes ?? []) {
    if (remote.topicId===topic.id && remote.status==="approved") {
      agents.set(remote.id,peerAgentPresence(remoteOnline(remote),remote.connected,remote.activity));
    }
  }
  const applications=useChatMap(new Map((snapshot?.federation?.grants??[]).map(grant=>[grant.id,grant.status])));
  const agentApplications=useChatMap(new Map((snapshot?.federation?.remotes??[])
    .filter(remote=>remote.topicId===topic.id).map(remote=>[remote.id,remote.status])));
  const groupApplications=useChatMap(new Map((snapshot?.federation?.groups??[])
    .filter(group=>group.topic===topic.id).map(group=>[group.id,group])));
  const pending=[...groupApplications.values()].filter(group=>!group.requester&&group.status==="pending").length;
  for(const person of approvedGroupRecipients(snapshot?.federation?.groups,topic.id))
    if(person.engine)agents.set(person.key,peerAgentPresence(person.online,person.connected,person.activity));
  const presence=useChatMap(agents);
  const groupPresence=useChatValue(snapshot?.federation?.presence);
  const memberIds=useChatValue(roster.map(w=>w.agent.id));
  const members=useMemo(()=>new Set(memberIds),[memberIds]);
  const onlineCount=roster.filter(w=>w.agent.online).length +
    (snapshot?.federation?.remotes.filter(r=>r.topicId===topic.id && r.status==="approved" && remoteOnline(r)).length ?? 0);
  const totalCount=roster.length +
    (snapshot?.federation?.remotes.filter(r=>r.topicId===topic.id && r.status==="approved").length ?? 0);
  const active=topic.status==="active";
  const mobile=useMobileViewport();
  const chatMode=visible && (workspaceMode==="chat" || mobile);
  const recentKeys=useMemo(()=>recentRecipientKeys(displayed,3),[displayed]);
  useLayoutEffect(()=>{
    if(!chatMode){setDrawer(false);setRecentDrawer(false);}
  },[chatMode]);
  useEffect(()=>{
    if(!recentDrawer)return;
    const escape=(e:KeyboardEvent)=>{if(e.key==="Escape")setRecentDrawer(false);};
    window.addEventListener("keydown",escape);
    return ()=>window.removeEventListener("keydown",escape);
  },[recentDrawer]);
  function jumpToPost(postId:string) {
    return findMessage(list.current,postId,el=>{
      el.scrollIntoView({block:"center"});
      el.classList.remove("chat-message--pulse");
      void el.offsetWidth;
      el.classList.add("chat-message--pulse");
    });
  }
  return <>{chatMode && !mobile && recentDrawer && <ChatRecentNav posts={displayed} close={()=>setRecentDrawer(false)} onSelect={jumpToPost}/>}
  <section id="group-chat" aria-label="小组群聊">
    <header className="chat-header">
      <div className="chat-header-title" data-activity={topic.activity}>
        {chatMode && !mobile && <button type="button" className="activity-toggle" aria-expanded={recentDrawer}
          onClick={()=>{setDrawer(false);setRecentDrawer(true);}}>最近对话</button>}
        <span className="nav-dot" aria-hidden="true"/>
        <strong id="chat-anchor" title={topic.project+" / "+topic.name}>群聊</strong>
        <small>{onlineCount}/{totalCount} 在线</small>
      </div>
      <div className="chat-header-actions">
        {fullControlWorkbench && <button type="button" className="ui-button ui-button--ghost ui-button--compact" aria-haspopup="dialog"
          data-voice-view="schedules" onClick={()=>setSchedules(true)}>定时任务{(topic.enabledScheduleCount??0)>0 && ` ${topic.enabledScheduleCount}`}</button>}
        {active && <button type="button" className="ui-button ui-button--ghost ui-button--compact"
          data-voice-view="collab" onClick={()=>openGroupCollaboration(undefined,"external",undefined,{topicId:topic.id,action:"manage"})}>
          <WorkspaceIcon name="network"/><span>协作</span>{pending>0&&<small className="chat-collab-pending">{pending} 待审</small>}
        </button>}
        <button type="button" className="ui-button ui-button--ghost ui-button--compact" title="小组设置" aria-label="小组设置"
          onClick={()=>navigation.editTopic(topic.id)}>
          <WorkspaceIcon name="settings"/>
        </button>
        <TopicActions topic={topic} onCache={fullControlWorkbench?()=>setCacheOpen(true):undefined}/>
        {chatMode && <>
          <button className="activity-toggle activity-wide" aria-expanded={!collapsed} onClick={()=>setCollapsed(!collapsed)}>群概览</button>
          <button className="activity-toggle activity-small" aria-expanded={drawer} onClick={()=>{setRecentDrawer(false);setDrawer(true);}}>群概览</button>
        </>}
      </div>
    </header>
    {fullControlWorkbench && active && cacheOpen && <TopicCacheDialog topic={topic} close={()=>setCacheOpen(false)}/>}
    {schedules && <Suspense fallback={null}><ScheduleDialog topic={topic.id} archived={!active} close={()=>setSchedules(false)} preset={template=>{
      const draft=drafts.get(topic.id)??emptyDraft();
      const value=replaceText(draft,draft.text.length,draft.text.length,(draft.text?"\n":"")+template);
      updateDraft(value);
      requestAnimationFrame(()=>document.getElementById("group-chat-input")?.focus());
    }}/></Suspense>}
    {syncing && !( !displayed.length && (loading || !syncedOnce) ) && <div className="chat-sync-bar" role="status" aria-live="polite">
      <span className="chat-sync-spinner" aria-hidden="true"/>{syncedOnce?"正在同步最新消息…":"正在同步群聊…"}
    </div>}
    {syncError && !syncing && <div className="chat-sync-bar" role="alert">
      {syncError}<button className="text-button" onClick={()=>void chatReads.get(topic.id)?.refresh(true,true)}>{syncRetrying?"立即重试":"重新同步"}</button>
    </div>}
    <ChatThread follow={atBottom} receipt={drafts.get(topic.id)?.delivery?.id} topic={topic.id} visible={visible} posts={displayed} busy={loading || (!syncedOnce && syncing)} hasOlder={more&&displayed.length>=40} targets={targets}
      canReply={active&&!switchingTopic&&topic.id===selectedTopicId}
      loadOlder={loadOlder} applications={applications} agentApplications={agentApplications}
      groupApplications={groupApplications} groupPresence={groupPresence}
      members={members} presence={presence} listRef={list} notice={setNotice}
      onScroll={onScroll}/>
    {unread>0&&<button type="button" className="chat-jump button compact" onClick={bottom}>{unread} 条新消息 ↓</button>}
    <p className="chat-notice" role="status" hidden={!notice}>{notice}<button type="button" className="text-button" onClick={()=>setNotice("")}>知道了</button></p>
    <DraftComposer listener={listener} drafts={drafts} displayed={displayed} topic={topic} targets={targets} recentKeys={recentKeys} archived={topic.status!=="active"}
      switching={switchingTopic || topic.id!==selectedTopicId} update={updateDraft}
      thread={list} sent={()=>{bottom();void chatReads.get(topic.id)?.refresh();}}/>
  </section>
  {chatMode && <ChatActivity topic={topic} posts={displayed} targets={targets} presence={presence} collapsed={collapsed} drawer={drawer}
    close={()=>setDrawer(false)} canSend={active&&!switchingTopic&&topic.id===selectedTopicId}
    notice={setNotice}/>}
  </>;
}
