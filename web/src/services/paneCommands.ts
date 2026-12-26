// Commands belong to a concrete pane, never the last active terminal.
function paneCommand<T=void>(){
  const receivers=new WeakMap<Element,(payload:T)=>boolean>();
  return {
    bind(element:Element,receive:(payload:T)=>boolean){
      const owner=(value:T)=>receive(value);
      receivers.set(element,owner);
      return ()=>{if(receivers.get(element)===owner)receivers.delete(element);};
    },
    request(element:Element|null,payload:T){
      if(!element?.isConnected)return false;
      return receivers.get(element)?.(payload)??false;
    },
    release(element:Element){receivers.delete(element);}
  };
}
export const insertInPane=paneCommand<{text:string;kind:"text"|"mention"}>();
export const pickPaneFiles=paneCommand();
export const showPaneTerminal=paneCommand();
