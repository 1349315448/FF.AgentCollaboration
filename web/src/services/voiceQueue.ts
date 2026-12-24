// One chain per microphone. Only local functions can be steps. A step with no
// action waits for user input. Later steps depend on every previous receipt.
export type VoiceStep={label:string;run?:(signal:AbortSignal)=>Promise<void>};
export type StepStatus={label:string;running:boolean};
export class VoiceQueue{
  private pending:VoiceStep[]=[];
  private operation=new AbortController();
  constructor(private publish:(steps:StepStatus[])=>void,private fail:(reason:string)=>void){}
  private refresh(){this.publish(this.pending.map(({label,run},index)=>({label,running:index===0 && !!run})));}
  clear(){
    this.operation.abort();
    this.pending=[];
    this.refresh();
  }
  switchTo(...steps:VoiceStep[]){
    this.clear();
    this.operation=new AbortController();
    this.pending=steps;
    void this.run(this.operation.signal);
  }
  private async run(signal:AbortSignal){
    while(!signal.aborted){
      this.refresh();
      const step=this.pending[0];
      if(!step?.run)return;
      try{await step.run(signal);}
      catch(error){
        if(!signal.aborted)this.fail(error instanceof Error?error.message:"该步未完成");
        return;
      }
      if(signal.aborted)return;
      this.pending.shift();
    }
  }
}
