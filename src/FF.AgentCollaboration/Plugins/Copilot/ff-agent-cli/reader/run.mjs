import {execFile} from "node:child_process";
import {fileURLToPath} from "node:url";

const executable = fileURLToPath(new URL("../../../../" + (process.platform==="win32" ? "FF.AgentCollaboration.exe" : "FF.AgentCollaboration"), import.meta.url));

export async function runCommand({command,input={}}) {
  if (command !== "--help" && !/^[a-z]+(?:-[a-z]+)*$/.test(command)) throw new Error("Invalid Agent command");
  const args = command==="--help" ? ["agent","--help"] : ["agent",command,"--stdin"];
  return new Promise((resolve,reject)=>{
    const child = execFile(executable,args,{windowsHide:true,timeout:120000,maxBuffer:8*1024*1024},(error,stdout,stderr)=>{
      if (error && !stderr) reject(error);
      else resolve(error ? stderr : stdout);
    });
    child.stdin.on("error",error=>{ if (error.code!=="EPIPE") reject(error); });
    child.stdin.end(JSON.stringify(input));
  });
}
