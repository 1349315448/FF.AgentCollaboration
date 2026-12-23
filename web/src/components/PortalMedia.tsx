import type {ReactNode} from "react";

export function ApiImage({src,alt,lazy}:{src:string;alt:string;lazy?:boolean}) {
  return <img loading={lazy?"lazy":undefined} src={src} alt={alt}/>;
}

export function ApiDownload({href,download,className,children}:{href:string;download:string;className?:string;children:ReactNode}) {
  return <a className={className} href={href} download={download}>{children}</a>;
}
