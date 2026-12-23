import {useEffect,useRef,useState} from "react";
import {microphoneOptions,openMicrophone,saveMicrophone} from "../../services/voiceMicrophone";
import {microphoneLevel} from "../../services/voiceSession";

export function VoiceMicrophone(){
  const [prefs,set]=useState(microphoneOptions);
  const [devices,list]=useState<MediaDeviceInfo[]>([]);
  // 仅在开始试音或用户主动更换配置时重开采集。回退只更新显示，保留已取得的默认流。
  const [testing,test]=useState<typeof prefs|null>(null),[note,message]=useState("");
  const meter=useRef<HTMLMeterElement>(null);
  const media=navigator.mediaDevices;
  useEffect(()=>{
    let active=true;
    async function scan(){
      try{
        const items=(await media?.enumerateDevices())?.filter(d=>d.kind==="audioinput"&&d.deviceId&&d.deviceId!=="default");
        if(active)list(items??[]);
      }catch{if(active)message("请允许麦克风权限后重试");}
    }
    function stop(){test(null);}
    void scan();
    media?.addEventListener?.("devicechange",scan);
    document.addEventListener("visibilitychange",stop);
    window.addEventListener("pagehide",stop);
    let context:AudioContext|undefined,stream:MediaStream|undefined,frame=0;
    if(!testing)return cleanup;
    async function start(){
      try{
        const audio=context=new AudioContext();
        const source=await openMicrophone();
        if(!active){source.getTracks().forEach(t=>t.stop());return;}
        stream=source;
        source.getTracks().forEach(t=>t.onended=stop);
        await audio.resume();
        if(!active)return;
        void scan();
        const current=microphoneOptions();
        if(current.device!==testing?.device){set(current);message("所选麦克风不可用，已切换到系统默认");}
        const analyser=audio.createAnalyser();
        audio.createMediaStreamSource(source).connect(analyser);
        const buffer=new Float32Array(analyser.fftSize);
        function draw(){
          if(!active)return;
          analyser.getFloatTimeDomainData(buffer);
          if(meter.current)meter.current.value=microphoneLevel(buffer);
          frame=requestAnimationFrame(draw);
        }
        draw();
      }catch{if(active){message("无法试音，请检查麦克风权限");stop();}}
    }
    function cleanup(){
      active=false;
      media?.removeEventListener?.("devicechange",scan);
      document.removeEventListener("visibilitychange",stop);
      window.removeEventListener("pagehide",stop);
      cancelAnimationFrame(frame);
      stream?.getTracks().forEach(t=>t.stop());
      if(context)void context.close();
      if(meter.current)meter.current.value=0;
    }
    void start();
    return cleanup;
  },[testing,media]);
  function change(device:string,raw:boolean){
    if(saveMicrophone(device,raw)){
      const next={device,raw};
      set(next);
      if(testing)test(next);
      message("");
    }
    else message("无法保存本设备的选择");
  }
  return <section className="ui-section voice-microphone">
    <strong>本设备麦克风</strong>
    <select aria-label="麦克风" value={prefs.device} onChange={e=>change(e.target.value,prefs.raw)}>
      <option value="">系统默认</option>
      {prefs.device&&!devices.some(d=>d.deviceId===prefs.device)&&<option value={prefs.device}>已选麦克风（试音检查）</option>}
      {devices.map((d,i)=><option key={d.deviceId} value={d.deviceId}>{d.label||"麦克风 "+(i+1)}</option>)}
    </select>
    <div className="voice-row">
      <button type="button" className="ui-button ui-button--secondary ui-button--compact"
        onClick={()=>{message("");test(testing?null:prefs);}}>{testing?"停止试音":"开始试音"}</button>
      <meter ref={meter} aria-label="本地音量" min="0" max="1" value={0}/>
    </div>
    <label><input type="checkbox" checked={prefs.raw} onChange={e=>change(prefs.device,e.target.checked)}/> 关闭回声消除和降噪</label>
    <small>{note||"试音仅在本机进行，不上传、不计费。允许权限后可查看设备名。"}</small>
  </section>;
}
