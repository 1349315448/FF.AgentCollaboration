import {useMediaUrl} from "../PortalMedia";
import { lazy, Suspense, useState, useCallback, useEffect, useRef, type PointerEvent } from "react";
import type { FileView } from "./workspaceFiles";

const OfficePreview=lazy(()=>import("./OfficePreview"));
export default function RichPreview({file,url}:{file:FileView;url:string}) {
  const media=useMediaUrl(url,["pdf","video"].includes(file.kind),file.kind==="pdf");
  if(file.kind==="image") return <RetryImage key={url} file={file} url={url}/>;
  if(!media)return <p className="inspector-empty">{media===""?"文件加载失败":"正在读取…"}</p>;
  if(file.kind==="pdf") return <iframe className="document-frame" title={"PDF · "+file.path} src={media}/>;
  if(file.kind==="excel" || file.kind==="ppt") return <Suspense fallback={<p className="inspector-empty">正在加载文档…</p>}><OfficePreview kind={file.kind} url={url} path={file.path}/></Suspense>;
  if(file.kind==="video") return <VideoPreview path={file.path} url={media}/>;
  return <p className="inspector-empty">{file.kind==="legacy-ppt"?"请将旧版 .ppt 另存为 .pptx 后预览":file.kind==="large"?"文件超过预览上限（文本 512 KiB，图片与办公文档 20 MiB，视频 100 MiB）":"此文件格式暂不支持预览"}</p>;
}

function VideoPreview({path,url}:{path:string;url:string}) {
  const [failed,setFailed]=useState(false);
  return failed ? <p className="inspector-empty">浏览器无法播放此视频，请检查文件编码。</p> :
    <video className="workspace-video" controls preload="metadata" src={url} aria-label={path} onError={()=>setFailed(true)}/>;
}
const centered = { x: 0, y: 0 };

function RetryImage({file,url}:{file:FileView;url:string}) {
  const [attempt,retry]=useState(0);
  return <ImagePreview key={attempt} file={file} source={url} retry={()=>retry(n=>n+1)}/>;
}

function ImagePreview({file,source,retry}:{file:FileView;source:string;retry:()=>void}) {
  const url=useMediaUrl(source);
  const [failed,setFailed]=useState(false);
  const error=failed || url==="";
  const image=useRef<HTMLImageElement>(null);
  const readSize=useCallback((img:HTMLImageElement)=>{
    if (img.naturalWidth && img.naturalHeight) measure([img.naturalWidth,img.naturalHeight]);
    else if (img.complete) setFailed(true);
  },[]);
  useEffect(()=>{
    if (image.current?.complete) readSize(image.current);
  },[url,readSize]);
  const [scale,setScale]=useState<number|null>(null),[turn,rotate]=useState(0),[dims,measure]=useState([0,0]);
  const [area,setArea]=useState([0,0]);
  const [dragging,setDragging]=useState(false);
  const [pan,setPan]=useState(centered);
  const canvasRef=useRef<HTMLDivElement|null>(null);
  const dragRef=useRef<{id:number;clientX:number;clientY:number;x:number;y:number}|null>(null);
  const [observer]=useState(()=>new ResizeObserver(([entry])=>setArea([entry.contentRect.width,entry.contentRect.height])));
  const watch=useCallback((el:HTMLDivElement|null)=>{
    canvasRef.current=el;
    if(el)observer.observe(el);
    return ()=>observer.disconnect();
  },[observer]);
  const [width,height]=dims, odd=turn%2===1, w=odd?height:width, h=odd?width:height;
  const zoom=scale??(w&&h&&area[0]&&area[1]?Math.min(1,area[0]/w,area[1]/h):1);
  const boxW=w*zoom, boxH=h*zoom;
  const maxX=Math.max(0,(boxW-area[0])/2), maxY=Math.max(0,(boxH-area[1])/2);
  const canPan=maxX>.5 || maxY>.5;
  const limit=(x:number,y:number)=>({x:Math.max(-maxX,Math.min(maxX,x)),y:Math.max(-maxY,Math.min(maxY,y))});
  const position=limit(pan.x,pan.y);
  const step=useCallback((factor:number)=>setScale(current=>Math.max(.05,Math.min(8,(current??zoom)*factor))),[zoom]);
  useEffect(()=>{
    const canvas=canvasRef.current!;
    function wheel(event:WheelEvent){
      if(!event.deltaY)return;
      event.preventDefault();
      if(!dragRef.current)step(event.deltaY<0?1.1:1/1.1);
    }
    canvas.addEventListener("wheel",wheel,{passive:false});
    return ()=>canvas.removeEventListener("wheel",wheel);
  },[step]);
  const resetFit=()=>{
    setScale(null);
    setPan(centered);
  };
  const onPointerDown=(e:PointerEvent<HTMLDivElement>)=>{
    if(e.button!==0 || !e.isPrimary || !canPan) return;
    e.preventDefault();
    e.currentTarget.setPointerCapture(e.pointerId);
    dragRef.current={id:e.pointerId,clientX:e.clientX,clientY:e.clientY,...position};
    setDragging(true);
  };
  const onPointerMove=(e:PointerEvent<HTMLDivElement>)=>{
    const drag=dragRef.current;
    if(drag?.id!==e.pointerId) return;
    setPan(limit(drag.x+e.clientX-drag.clientX,drag.y+e.clientY-drag.clientY));
  };
  const endDrag=(e:PointerEvent<HTMLDivElement>)=>{
    if(dragRef.current?.id!==e.pointerId) return;
    dragRef.current=null;
    setDragging(false);
  };
  return <section className="rich-preview">
    <div className="preview-tools"><button aria-label="缩小图片" onClick={()=>step(.8)}>−</button><button onClick={()=>setScale(1)}>100%</button>
    <button aria-label="放大图片" onClick={()=>step(1.25)}>＋</button><button onClick={resetFit}>适应窗口</button><button onClick={()=>rotate(n=>(n+1)%4)}>旋转 90°</button>
    <small>{width} × {height} · {Math.round(zoom*100)}% · {(file.size/1024).toFixed(1)} KiB</small></div>
    <div className="image-canvas" data-pannable={canPan||undefined} data-dragging={dragging||undefined}
      ref={watch} onPointerDown={onPointerDown} onPointerMove={onPointerMove} onLostPointerCapture={endDrag}>
      {error?<div className="image-status" role="alert">图片加载失败，请检查文件或网络。<button type="button" className="ui-button" onClick={retry}>重新加载</button></div>:
        !width && <div className="image-status" role="status">正在加载图片…</div>}
      {url && !error && <div hidden={!width} className="image-box" style={{width:boxW,height:boxH,translate:`calc(-50% + ${position.x}px) calc(-50% + ${position.y}px)`}}><img ref={image} src={url} alt={file.path} draggable={false}
        style={{width:width?width*zoom:undefined,height:height?height*zoom:undefined,transform:"translate(-50%, -50%) rotate("+turn*90+"deg)"}}
        onLoad={e=>readSize(e.currentTarget)} onError={()=>setFailed(true)}/></div>}
    </div></section>;
}
