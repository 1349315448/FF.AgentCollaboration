// Test only the release plugin sources in isolation. Every fetch is a local function.
import { strict as assert } from 'node:assert';
import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { copyFileSync, mkdtempSync, mkdirSync, writeFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
const root=mkdtempSync(path.join(tmpdir(),'ff-release-test-'));
const before=process.cwd();
try {
  const plugin=path.join(root,'ff-workbench-release');
  mkdirSync(plugin);
  for(const name of ['github','manifest','stdio'])
    copyFileSync(new URL('../plugins/'+(name==='stdio'?'shared':'workbench-release/mcp')+'/'+name+'.mjs',import.meta.url),path.join(plugin,name+'.mjs'));
  process.chdir(root);
  Object.assign(process.env,{RELEASE_REPO:'sample/repo',GITHUB_TOKEN:'synthetic',PUBLIC_KEY_PATH:'pub.pem',PLATFORMS:'win-x64'});
  const {publish,commitPush}=await import(pathToFileURL(path.join(plugin,'github.mjs')));
  const hash=b=>createHash('sha256').update(b).digest('hex');
  const {privateKey,publicKey}=generateKeyPairSync('ec',{namedCurve:'prime256v1'});
  writeFileSync('pub.pem',publicKey.export({type:'spki',format:'pem'}));
  const commit='1'.repeat(40),other='2'.repeat(40),version='1.2.3',notes='验收样本';
  for(const product of ['workbench','signaling']){
    const signal=product==='signaling',tag=(signal?'signaling-v':'v')+version;
    const directory='output/'+(signal?'signal':'workbench')+'-release/'+version;
    mkdirSync(directory,{recursive:true});
    const name=signal?'FF.AgentCollaboration.Signaling-linux-x64.tar.gz':'FF.AgentCollaboration-win-x64.zip';
    writeFileSync(directory+'/'+name,'fixture');
    const url='https://github.com/sample/repo/releases/download/'+tag+'/'+name;
    const payload=Buffer.from(JSON.stringify({version,notes,assets:[{product,rid:signal?'linux-x64':'win-x64',url,sha256:hash('fixture')}]}));
    const envelope=JSON.stringify({payload:payload.toString('base64'),signature:sign('sha256',payload,privateKey).toString('base64')});
    writeFileSync(directory+'/ff-acp-update.json',envelope);
    const args={directory,product,version,notes,commit,manifestSha256:hash(envelope),dryRun:false};
    let main=other,existing=null,posted=[],assets=[],deny=false;
    const ref='refs/tags/'+tag;
    globalThis.fetch=async (uri,opts)=>{
      const u=new URL(uri),p=u.pathname.replace('/repos/sample/repo','');
      const json=(v,status=200)=>new Response(JSON.stringify(v),{status});
      if(opts.method)posted.push(p);
      if(!p)return json({permissions:{push:true}});
      if(p==='/git/ref/tags/'+tag)return !existing?json({},deny?403:404):json({ref,object:{type:'commit',sha:existing}});
      if(p==='/git/ref/heads/main')return json({ref:'refs/heads/main',object:{type:'commit',sha:main}});
      if(p==='/git/refs'){
        assert.deepEqual(JSON.parse(opts.body),{ref,sha:commit});
        assert.equal(existing,null);existing=commit;return json({ref},201);
      }
      if(p==='/releases')return opts.method?json({...JSON.parse(opts.body),id:42},201):json([]);
      if(p==='/releases/42/assets'){
        if(!opts.method)return json(assets);
        const body=[];for await (const b of opts.body)body.push(b);
        const bytes=Buffer.isBuffer(opts.body)?opts.body:Buffer.concat(body);
        const row={name:u.searchParams.get('name'),size:bytes.length,state:'uploaded',digest:'sha256:'+hash(bytes)};
        assets.push(row);return json(row,201);
      }
      if(p==='/releases/42'){
        const fields=JSON.parse(opts.body);
        assert.equal(fields.make_latest,signal?'false':'true');
        return json({...fields,id:42});
      }
      assert.fail(p);
    };
    await assert.rejects(publish(args),/main/);
    main=commit;deny=true;await assert.rejects(publish(args),/403/);deny=false;
    existing=other;await assert.rejects(publish(args),/覆盖/);existing=null;
    assert.ok((await publish({...args,dryRun:true})).dryRun);
    assert.deepEqual(posted,[]);
    assert.ok((await publish(args)).published);
    assert.equal(posted.filter(x=>x==='/git/refs').length,1);
    assert.equal(assets.length,2);
    console.log('PASS',product,'missing tag, wrong SHA, wrong main, 403, dry run, mock publish');
  }
  const file='docs/note.md',input='output/workbench-release/'+version+'/git-input.json';
  mkdirSync('docs');writeFileSync(file,'text');
  const body=JSON.stringify({base:commit,files:[{path:file,sha256:hash('text')}]});
  writeFileSync(input,body);
  let head=commit,writes=0;
  globalThis.fetch=async (uri,opts)=>{
    const p=new URL(uri).pathname.split('/git/')[1];
    if(opts.method)writes++;
    if(p==='refs/heads/main'){assert.deepEqual(JSON.parse(opts.body),{sha:other,force:false});head=other;}
    else assert.ok(['ref/heads/main','commits/'+commit,'blobs','trees','commits'].includes(p));
    return new Response(JSON.stringify({sha:other,object:{sha:head},tree:{sha:commit}}),{status:opts.method==='POST'?201:200});
  };
  const req={version,product:'workbench',inputSha256:hash(body),notes};
  writeFileSync(file,'changed');
  await assert.rejects(commitPush(req));assert.equal(writes,0);
  writeFileSync(file,'text');
  assert.equal((await commitPush(req)).sha,other);
  await assert.rejects(commitPush(req));assert.equal(writes,4);
  console.log('PASS synthetic git, no shell, drift and stale main denied');
} finally { process.chdir(before);assert.equal(path.dirname(path.resolve(root)),path.resolve(tmpdir()));rmSync(root,{recursive:true,force:true}); }
