import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { setSettingsActive } from "../../store/settingsActivity";
import { MobileSettingsIndex, settingsLabels, type SettingsCategory } from "./MobileSettings";
import { SettingsContent } from "./SettingsContent";

const desktopCategories: SettingsCategory[] = ["general","connection","devices","email","voice","engines","plugins","mcps","skills","secrets","shortcuts"];

export function SettingsDrawer({mobile,mobileActive,openMobile}:{
  mobile:boolean; mobileActive:boolean; openMobile:()=>void;
}) {
  const [category,select] = useState<SettingsCategory|null>(null);
  const [desktopOpen,setDesktopOpen] = useState(false);
  const [wide,setWide] = useState(false);
  const desktop = useRef<HTMLDialogElement>(null);
  const mobileSlot = useRef<HTMLDivElement>(null);
  const desktopSlot = useRef<HTMLDivElement>(null);
  const back = useRef<HTMLButtonElement>(null);
  // 旧设置控制器保存了输入和按钮的 DOM 引用。移动同一个 Portal 容器可保留这些节点。
  const [content] = useState(() => Object.assign(document.createElement("div"), {className:"settings-content"}));
  const active = mobile ? mobileActive : desktopOpen;
  const visibleCategory = mobile ? category : category ?? "general";

  useLayoutEffect(() => {
    (mobile ? mobileSlot.current : desktopSlot.current)?.append(content);
    return ()=>content.remove();
  },[mobile,content]);

  function dismiss() {
    setDesktopOpen(false);
    if (!mobile) select(null);
  }
  useEffect(() => {
    const open = (event:Event) => {
      const devices = (event as CustomEvent).detail === "devices";
      if (devices) select("devices");
      if (mobile) openMobile();
      else {
        if (!devices && !desktop.current?.open) select("general");
        if (desktopOpen && !desktop.current?.open) desktop.current?.showModal();
        setDesktopOpen(true);
      }
    };
    window.addEventListener("ff:open-settings",open);
    return ()=>window.removeEventListener("ff:open-settings",open);
  },[mobile,openMobile,desktopOpen]);

  useLayoutEffect(() => {
    const dialog = desktop.current;
    if (!dialog) return;
    if (desktopOpen && !mobile && !dialog.open) dialog.showModal();
    else if ((!desktopOpen || mobile) && dialog.open) dialog.close();
  },[desktopOpen,mobile]);

  useEffect(() => {
    setSettingsActive(active,visibleCategory);
    content.querySelector(".settings-scroll")?.scrollTo({top:0});
  },[active,visibleCategory,content]);
  useEffect(()=>()=>setSettingsActive(false,null),[]);

  useEffect(() => {
    if (mobileActive && mobile && category) {
      back.current?.focus({preventScroll:true});
    }
  },[mobileActive,mobile,category,content]);

  return <>
    <dialog ref={desktop} id="settings-dialog" data-wide={wide} className="ui-dialog ui-dialog--large" closedby="any"
      aria-labelledby="settings-title" onCancel={dismiss}
      onClose={event=>{if (!event.currentTarget.open) dismiss();}}
      onClick={event=>{
        if (event.target===event.currentTarget && event.clientX<event.currentTarget.getBoundingClientRect().left) dismiss();
      }}>
      <header className="dialog-header">
        <h2 id="settings-title">工作台设置</h2>
        <button type="button" className="ui-button ui-button--compact" id="settings-wide" aria-pressed={wide}
          onClick={()=>setWide(value=>!value)}>{wide?"恢复默认宽度":"宽屏"}</button>
        <button type="button" className="icon-button" id="close-settings" aria-label="关闭配置"
          onClick={dismiss}>×</button>
      </header>
      <div className="settings-layout">
        <nav className="settings-nav" aria-label="设置分类">
          {desktopCategories.map(id=><button key={id} id={"settings-category-"+id} type="button" className="ui-button ui-button--ghost"
            aria-pressed={visibleCategory===id} aria-controls={"settings-section-"+id} onClick={()=>select(id)}>
            {id==="general"?"常规":settingsLabels[id]}
          </button>)}
        </nav>
        <div ref={desktopSlot} className="settings-slot"/>
      </div>
    </dialog>
    <section className="mobile-settings" aria-label="设置" hidden={!mobile || !mobileActive}>
      {mobile && mobileActive && (category ? <header className="settings-page-header">
        <button ref={back} type="button" className="ui-button ui-button--ghost" onClick={()=>select(null)}>← 返回设置</button>
        <h1>{settingsLabels[category]}</h1>
      </header> : <MobileSettingsIndex select={select}/>)}
      <div ref={mobileSlot} className="settings-slot" hidden={!category}/>
    </section>
    {createPortal(<><SettingsContent active={active} category={visibleCategory}/>
      <small id="settings-feedback" role="status"></small></>,content)}
  </>;
}
