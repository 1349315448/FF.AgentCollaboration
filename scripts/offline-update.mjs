// Prepare before signing the online manifest. No private keys or network access.
import {readFileSync,writeFileSync,mkdirSync,renameSync,existsSync} from "node:fs";
import {createHash,verify} from "node:crypto";
import {resolve,join} from "node:path";
import assert from "node:assert/strict";

const [command,version,dir="output",pem="docs/update-public.pem"]=process.argv.slice(2);
assert(["prepare","embed","verify"].includes(command) && /^\d+\.\d+\.\d+$/.test(version),
  "node scripts/offline-update.mjs prepare|embed|verify 1.1.1 [output] [public.pem]");
const root=resolve(dir),signing=join(root,".release-work","offline",version);
const rids=["win-x64","linux-x64","linux-arm64","osx-x64","osx-arm64"];
const hash=b=>createHash("sha256").update(b).digest("hex");
const path=rid=>join(root,"FF.AgentCollaboration-"+rid+(rid.startsWith("win-")?".zip":".tar.gz"));
const input=join(signing,"release-input.json"), signed=join(signing,"ff-acp-update.json");
const proof=command==="prepare"?null:readFileSync(signed);
if(proof){
  const envelope=JSON.parse(proof),payload=readFileSync(input);
  assert(proof.length<16384 && payload.equals(Buffer.from(envelope.payload,"base64")) &&
    verify("sha256",payload,readFileSync(pem),Buffer.from(envelope.signature,"base64")),"离线签名不匹配");
}

// ZIP comment / gzip FEXTRA subfield. Original archive bytes are restored before verification.
function embed(bytes,zip){
  if(zip){
    assert(bytes.readUInt32LE(bytes.length-22)===0x06054b50 && bytes.readUInt16LE(bytes.length-2)===0,"请使用无注释的标准 ZIP");
    const end=Buffer.alloc(6);
    end.writeUInt16LE(proof.length);end.write("FF01",2);
    const result=Buffer.concat([bytes,proof,end]);
    result.writeUInt16LE(proof.length+6,bytes.length-2);
    return result;
  }
  assert(bytes.readUIntLE(0,3)===0x088b1f && !(bytes[3]&6),"gzip 不支持已有额外字段或头校验");
  const header=Buffer.alloc(6);
  header.writeUInt16LE(proof.length+4);header.write("FF",2);header.writeUInt16LE(proof.length,4);
  const result=Buffer.concat([bytes.subarray(0,10),header,proof,bytes.subarray(10)]);
  result[3]|=4;
  return result;
}
function original(bytes,zip){
  if(zip){
    const end=bytes.length-6-proof.length;
    assert(bytes.subarray(end,-6).equals(proof) && bytes.readUInt16LE(bytes.length-6)===proof.length &&
      bytes.subarray(-4).toString()==="FF01" && bytes.readUInt16LE(end-2)===proof.length+6);
    const restored=bytes.subarray(0,end);
    restored.writeUInt16LE(0,end-2);
    return restored;
  }
  assert(bytes[3]&4 && bytes.readUInt16LE(10)===proof.length+4 && bytes.toString("ascii",12,14)==="FF" &&
    bytes.readUInt16LE(14)===proof.length && bytes.subarray(16,16+proof.length).equals(proof));
  const restored=Buffer.concat([bytes.subarray(0,10),bytes.subarray(16+proof.length)]);
  restored[3]&=~4;
  return restored;
}
const assets=rids.map(rid=>{
  const bytes=readFileSync(path(rid));
  const zip=rid==="win-x64";
  const embedded=zip?bytes.subarray(-4).toString()==="FF01":!!(bytes[3]&4);
  if(!proof)assert(!embedded,"请使用新构建的原始五包");
  if(command==="verify")assert(embedded,rid+" 未嵌入签名");
  return {product:"workbench",rid,sha256:hash(embedded?original(bytes,zip):bytes)};
});
const payload=Buffer.from(JSON.stringify({purpose:"ff-offline-v1",version,assets}));
if(!proof){
  mkdirSync(signing,{recursive:true});
  if(existsSync(signed))assert(readFileSync(input).equals(payload),"原包已变化，请先归档旧签名");
  writeFileSync(input,payload);
  console.log(JSON.stringify({payloadPath:input,expectedSha256:hash(payload),version}));
}else{
  assert(payload.equals(readFileSync(input)),"包与签署内容不匹配");
  if(command==="embed")for(const {rid,sha256} of assets){
    const file=path(rid),bytes=readFileSync(file),zip=rid==="win-x64";
    if(hash(bytes)!==sha256){assert(hash(original(bytes,zip))===sha256);continue;}
    const target=file+".offline.tmp";
    writeFileSync(target,embed(bytes,zip),{flag:"wx"});
    assert.equal(hash(original(readFileSync(target),zip)),sha256);
    renameSync(target,file);
  }
  console.log(command+" OK "+version+" "+assets.length);
}
