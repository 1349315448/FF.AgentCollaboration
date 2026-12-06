import { useId,type RefObject } from "react";
import { secretFileLimit,secretFileSize } from "../../services/secrets";

export function SecretFileField({input,file,update,required,disabled}:{
  input:RefObject<HTMLInputElement|null>; file:File|null; update:(file:File|null)=>void;
  required:boolean; disabled:boolean;
}) {
  const id=useId();
  const error=file && (file.size===0 ? "请选择非空文件" : file.size>secretFileLimit ? "密钥文件最多 2 MiB" : "");
  return <div className="ui-field secret-file-field">
    <label htmlFor={id}>选择密钥文件</label>
    <input id={id} ref={input} name="file" type="file" required={required} disabled={disabled}
      aria-describedby={id+"-help"} aria-invalid={error?true:undefined} onChange={event=>{
        const field=event.currentTarget, next=field.files?.[0]??null;
        field.setCustomValidity(next?.size===0?"请选择非空文件":next&&next.size>secretFileLimit?"密钥文件最多 2 MiB":"");
        update(next);
      }}/>
    <small id={id+"-help"} aria-live="polite">{error || (file?`${file.name} · ${secretFileSize(file.size)}`:
      required?"单个非空文件，最多 2 MiB":"不重选文件会保留原件，最多 2 MiB")}</small>
  </div>;
}
