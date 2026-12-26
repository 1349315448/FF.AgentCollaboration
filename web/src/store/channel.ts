// One typed endpoint per operation. There is no string registry or fallback dispatch.
export function command<T=void>(){
  let current:((value:T)=>boolean)|undefined;
  return {
    bind(receive:(value:T)=>boolean){
      const owner=(value:T)=>receive(value);
      current=owner;
      return ()=>{if(current===owner)current=undefined;};
    },
    request(value:T){return current?.(value)??false;}
  };
}

// A fact can have several observers. In particular, one failing observer must
// never prevent microphone shutdown or invalidation of a retired page.
export function fact<T=void>(){
  const observers=new Set<(value:T)=>void>();
  return {
    subscribe(receive:(value:T)=>void,signal?:AbortSignal){
      const observer=(value:T)=>receive(value);
      const release=()=>{
        observers.delete(observer);
        signal?.removeEventListener("abort",release);
      };
      if(!signal?.aborted){
        observers.add(observer);
        signal?.addEventListener("abort",release,{once:true});
      }
      return release;
    },
    publish(value:T){
      for(const observer of [...observers]){
        if(!observers.has(observer))continue;
        try{observer(value);}catch(error){reportError(error);}
      }
    }
  };
}
