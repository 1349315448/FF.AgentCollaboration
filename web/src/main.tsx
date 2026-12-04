import { createRoot } from "react-dom/client";
import { flushSync } from "react-dom";
import { App } from "./App";
import { openWorkbenchPage,remoteWorkbench } from "./services/workbenchPage";
import { PrivacyScreen } from "./components/dialogs/PrivacyScreen";
import "./styles/workbench.css";
import "./styles/tokens.css";
import "./styles/primitives.css";
import "./styles/workstation.css";
import "./styles/mobile.css";

const root = createRoot(document.getElementById("root")!);
let locked=false, started=false;
window.addEventListener("ff:privacy-locked",()=>{
  if(locked)return;
  locked=true;
  document.body.removeAttribute("data-starting");
  flushSync(()=>root.render(<PrivacyScreen/>));
});
window.addEventListener("ff:privacy-unlocked",()=>{
  if(!locked)return;
  locked=false;
  // 浏览器先前已运行的终端模块需随卸载后页面重新初始化。
  if(started)location.reload();
});
void openWorkbenchPage(() => {
  started=true;
  flushSync(() => root.render(<App />));
  void import("./runtime/start");
  if(!remoteWorkbench && "serviceWorker" in navigator && window.isSecureContext)
    void navigator.serviceWorker.register("/workbench-sw.js").catch(()=>{});
}).catch(() => {
  document.body.removeAttribute("data-starting");
  root.render(<p>无法连接工作台，请刷新页面重试。</p>);
});
