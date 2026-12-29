// Feed a synthetic nonzero test buffer followed by silence into the input callback only.
async function fakeInput(p){
  await p.addInitScript(()=>{
    window.framesLeft=0;
    window.beeps=0;
    window.tracks=[];
    const audio=AudioContext.prototype;
    const get=navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
    navigator.mediaDevices.getUserMedia=async options=>{
      const stream=await get(options);
      window.tracks.push(...stream.getTracks());
      return stream;
    };
    const osc=audio.createOscillator;
    audio.createOscillator=function(){window.beeps++;return osc.call(this);};
    const create=audio.createScriptProcessor;
    audio.createScriptProcessor=function(...args){
      const node=create.apply(this,args);
      node.addEventListener("audioprocess",e=>{
        e.inputBuffer.getChannelData(0).fill(window.framesLeft>0?.1:0);
        if(window.framesLeft>0)window.framesLeft--;
      });
      return node;
    };
  });
}
async function speak(p){
  // The handset has dictation only. Rotate a running desktop assistant into the narrow viewport.
  const size=p.viewportSize(),rotate=size&&size.width<768;
  if(rotate)await p.setViewportSize({...size,width:844});
  await p.locator(".voice-command").waitFor();
  await p.keyboard.press("Alt+Space");
  await p.locator(".voice-state").filter({hasText:"聆听中"}).waitFor();
  if(rotate)await p.setViewportSize(size);
  await p.evaluate(()=>window.framesLeft=9);
}
async function feedback(p,text,timeout=9500){
  await p.locator(".voice-panel .voice-current").filter({hasText:text}).waitFor({timeout});
  const mic=await p.locator(".voice-island").innerText();
  if(mic.includes(text)||!["连接中","聆听中","已静音"].includes(mic.trim()))
    throw Error("Reply leaked into microphone state: "+mic);
}
module.exports={fakeInput,speak,feedback};
