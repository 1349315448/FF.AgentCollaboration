const deviceKey="ff.voiceMic.v1",rawKey="ff.voiceMicRaw.v1";
export function microphoneOptions(){
  try{return {device:localStorage.getItem(deviceKey)??"",raw:localStorage.getItem(rawKey)==="true"};}
  catch{return {device:"",raw:false};}
}
export function saveMicrophone(device:string,raw:boolean){
  try{localStorage.setItem(deviceKey,device);localStorage.setItem(rawKey,String(raw));return true;}
  catch{return false;}
}

export async function openMicrophone(){
  const {device,raw}=microphoneOptions();
  const audio={echoCancellation:!raw,noiseSuppression:!raw,autoGainControl:true};
  const capture=(id:string)=>navigator.mediaDevices.getUserMedia({audio:id?{...audio,deviceId:{exact:id}}:audio});
  try{return await capture(device);}
  catch(error){
    if(!device||!["NotFoundError","OverconstrainedError"].includes((error as Error).name))throw error;
    const stream=await capture("");
    if(microphoneOptions().device===device)saveMicrophone("",raw);
    return stream;
  }
}
