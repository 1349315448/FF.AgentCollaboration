import { createReadStream } from 'node:fs';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { realpath, lstat, readFile } from 'node:fs/promises';
import { releaseDirectory, repository } from './manifest.mjs';
import { assert, versionNumber, ToolError } from './stdio.mjs';
import { manifestLimit, publicUrl, signedName, verifyEnvelope, verifyLocal, summary } from './manifest.mjs';

const api = 'https://api.github.com';
const uploads = 'https://uploads.github.com';
const shaPattern = /^[0-9a-f]{40}$/;

async function readBounded(response, limit) {
  const chunks = [];
  let count = 0;
  if (!response.body) return Buffer.alloc(0);
  for await (const chunk of response.body) {
    count += chunk.byteLength;
    assert(count <= limit, '远端响应超过大小上限');
    chunks.push(chunk);
  }
  return Buffer.concat(chunks, count);
}

export function github(repo) {
  const token = process.env.GITHUB_TOKEN;
  assert(typeof token === 'string' && token.trim() && !/[\s\x00-\x1f]/.test(token), '请通过密钥卡片绑定 GITHUB_TOKEN');
  const headers = {
    authorization: 'Bearer ' + token, accept: 'application/vnd.github+json',
    'x-github-api-version': '2022-11-28', 'user-agent': 'FF-AgentCollaboration-Release/1.0',
  };
  const path = '/repos/' + repo;
  async function send(url, options = {}, allowed = [200], timeout = 15000, page = false) {
    const response = await fetch(url, {
      ...options, headers: { ...headers, ...options.headers }, redirect: 'error', signal: AbortSignal.timeout(timeout),
    });
    if (response.status === 404 && allowed.includes(404)) {
      await response.body?.cancel();
      return null;
    }
    if (!allowed.includes(response.status)) {
      await response.body?.cancel();
      throw Object.assign(new ToolError('GitHub 请求失败（HTTP ' + response.status + '）'), {status:response.status});
    }
    if (response.status === 204) return;
    const data = JSON.parse((await readBounded(response, 4 * 1024 * 1024)).toString('utf8'));
    if (page) return { data, more: /rel="next"/i.test(response.headers.get('link') || '') };
    return data;
  }
  return {
    // Never follow a server-supplied pagination URL with the bound token.
    releases: page => send(api + path + '/releases?per_page=100&page=' + page, {}, [200], 15000, true),
    removeRelease: id => send(api + path + '/releases/' + id, {method:'DELETE'}, [204]),
    optional: route => send(api + path + route, {}, [200,404]),
    get: route => send(api + path + route),
    change: (route, method, body, status) => send(api + path + route, {
      method, headers: { 'content-type': 'application/json' }, body: JSON.stringify(body),
    }, [status]),
    upload: (id, asset) => {
      const url = new URL(path + '/releases/' + id + '/assets', uploads);
      url.searchParams.set('name', asset.name);
      return send(url, {
        method: 'POST', duplex: 'half',
        body: asset.content ?? createReadStream(asset.file),
        headers: { 'content-type': asset.content ? 'application/json' : 'application/octet-stream', 'content-length': String(asset.size) },
      }, [201], 600000);
    },
  };
}

async function tagCommit(client, tag, existing) {
  const ref = existing ?? await client.get('/git/ref/tags/' + tag);
  assert(ref?.ref === 'refs/tags/' + tag, '请先推送已确认的发布标签');
  let object = ref.object;
  for (let depth = 0; object?.type === 'tag' && depth < 5; depth++) {
    assert(shaPattern.test(object.sha ?? ''), '发布标签对象无效');
    object = (await client.get('/git/tags/' + object.sha))?.object;
  }
  assert(object?.type === 'commit' && shaPattern.test(object.sha ?? ''), '发布标签没有指向有效提交');
  return object.sha;
}

export async function releaseCommit(client,tag,expected,dryRun) {
  const route = '/git/ref/tags/' + tag;
  const found = await client.optional(route);
  if (found !== null) {
    const sha = await tagCommit(client,tag,found);
    assert(!expected || expected === sha, '已有标签指向其他提交，禁止覆盖');
    return sha;
  }
  assert(shaPattern.test(expected ?? ''), '缺少标签时必须提供已核实的提交');
  const head = await client.get('/git/ref/heads/main');
  assert(head?.ref === 'refs/heads/main' && head.object?.type === 'commit' && head.object.sha === expected,
    'main 与授权提交不符，不能创建新标签');
  if (!dryRun) {
    const ref = 'refs/tags/'+tag;
    const created = await client.change('/git/refs','POST',{ref,sha:expected},201);
    assert(created?.ref === ref && await tagCommit(client,tag) === expected,'未确认新标签，请人工核对');
  }
  return expected;
}

async function findRelease(client, tag) {
  for (let page = 1; ; page++) {
    const rows = await client.get('/releases?per_page=100&page=' + page);
    assert(Array.isArray(rows), 'GitHub 发布列表无效');
    const release = rows.find(item => item?.tag_name === tag);
    if (release || rows.length < 100) return release;
  }
}

async function knownAssets(client, id, expected) {
  const rows = await client.get('/releases/' + id + '/assets?per_page=100');
  assert(Array.isArray(rows), 'GitHub 资产清单无效');
  const present = new Set();
  for (const row of rows) {
    const asset = expected.find(item => item.name === row?.name);
    assert(asset && !present.has(asset.name) && matches(row, asset),
      '同一发布存在未核验的资产，请在 GitHub 核对草稿后重试');
    present.add(asset.name);
  }
  return present;
}

function matches(row, asset) {
  return row?.name === asset.name && row.state === 'uploaded' && row.size === asset.size &&
    row.digest === 'sha256:' + asset.digest;
}

export async function publish(args) {
  const { dryRun = true } = args;
  const local = await verifyLocal(args);
  const client = github(local.repo);
  const signaling = args.product === 'signaling';
  const tag = (signaling ? 'signaling-v' : 'v') + local.release.version;
  if (!dryRun) assert(local.manifestSha256 === args.manifestSha256?.toLowerCase() &&
    args.notes === local.release.notes && shaPattern.test(args.commit), '清单与计划不符');
  const repository = await client.get('');
  assert(repository?.permissions?.push === true, '当前令牌缺少发布仓库写权限');
  const commit = await releaseCommit(client,tag,args.commit,dryRun);
  if (!dryRun) assert(commit === args.commit, '标签与计划提交不符');
  let release = await findRelease(client, tag);
  const expected = local.files.map(item => ({ ...item, digest: item.asset.sha256 }));
  expected.push({ name: signedName, content: local.raw, size: local.raw.length, digest: local.manifestSha256 });

  if (release) assert(Number.isSafeInteger(release.id) && release.id > 0 &&
    release.prerelease === false && typeof release.draft === 'boolean', '已有发布状态不适用于工作台正式版本');
  const present = release ? await knownAssets(client, release.id, expected) : new Set();
  const result = {
    ...summary(local), tag, commit, dryRun, existingAssets: [...present],
    releaseUrl: 'https://github.com/' + local.repo + '/releases/tag/' + tag,
  };
  if (dryRun) return { ...result, pendingAssets: expected.map(item => item.name).filter(name => !present.has(name)) };
  if (release?.draft === false) {
    assert(present.size === expected.length, '已有公开发布的资产不完整，请在 GitHub 核对');
    return { ...result, published: true, reused: true };
  }
  if (!release) {
    release = await client.change('/releases', 'POST', {
      tag_name: tag, target_commitish: commit, name: (signaling ? '信令 ' : '工作台 ') + tag, body: local.release.notes, draft: true, prerelease: false,
    }, 201);
    assert(Number.isSafeInteger(release?.id) && release.id > 0 && release.tag_name === tag && release.draft === true,
      'GitHub 未返回匹配的发布草稿');
  }

  for (const asset of expected) {
    if (present.has(asset.name)) continue;
    const row = await client.upload(release.id, asset);
    assert(matches(row, asset), '远端资产摘要与待发布产物不符，已保留草稿供核对');
  }
  assert((await knownAssets(client, release.id, expected)).size === expected.length, '草稿资产不完整');
  assert(await tagCommit(client, tag) === commit, '发布标签在上传期间发生变化，已保留草稿供核对');
  const published = await client.change('/releases/' + release.id, 'PATCH', {
    tag_name: tag, target_commitish: commit, name: (signaling ? '信令 ' : '工作台 ') + tag, body: local.release.notes,
    draft: false, prerelease: false, make_latest: signaling ? 'false' : 'true',
  }, 200);
  assert(published?.id === release.id && published.tag_name === tag && published.draft === false, 'GitHub 未确认版本公开');
  return { ...result, published: true, reused: false };
}

async function download(url, headers = {}) {
  const signal = AbortSignal.timeout(20000);
  for (let i = 0; i <= 5; i++) {
    const response = await fetch(url, { headers, redirect: 'manual', signal });
    if (![301, 302, 303, 307, 308].includes(response.status)) return response;
    const location = response.headers.get('location');
    await response.body?.cancel();
    assert(location, '公开下载重定向无效');
    url = new URL(location, url);
    assert(url.protocol === 'https:' && !url.username && !url.password, '公开下载必须经过 HTTPS');
  }
  assert(false, '公开下载重定向次数过多');
}

export async function verifyUrls(args) {
  const local = await verifyLocal(args);
  const assets = await Promise.all(local.files.map(async ({ name, size, asset }) => {
    const res = await download(new URL(asset.url), { Range: 'bytes=0-0' });
    if (res.status !== 206 || res.headers.get('content-range') !== 'bytes 0-0/' + size) {
      await res.body?.cancel();
      assert(false, '公开资产 ' + name + ' 未返回匹配的 206 范围与长度');
    }
    assert((await readBounded(res, 1)).length === 1, '公开资产范围内容无效');
    return { name, status: res.status, size };
  }));
  const res = await download(publicUrl(local.repo, local.release.version, signedName));
  if (res.status !== 200) {
    await res.body?.cancel();
    assert(false, '公开签名清单不可读取（HTTP ' + res.status + '）');
  }
  const bytes = await readBounded(res, manifestLimit);
  verifyEnvelope(bytes, local.key);
  assert(bytes.equals(local.raw), '公开签名清单与本地清单的字节不一致');
  return { ...summary(local), ranges: assets, manifestVerified: true };
}

// No local Git hooks, shell, caller URLs, arbitrary refs, force push or deletion.
export async function commitPush({ product, version, inputSha256, notes }) {
  versionNumber(version);
  const project = await realpath(process.cwd());
  const root = await releaseDirectory(planDirectory(product, version));
  const hash = bytes => createHash('sha256').update(bytes).digest('hex');
  let budget = 16 * 1024 * 1024;
  async function load(file, digest, limit) {
    const stat = await lstat(file);
    assert(stat.isFile() && stat.size <= Math.min(limit, budget) && await realpath(file) === file, '仅允许计划中的常规文件');
    const bytes = await readFile(file);
    assert(bytes.length === stat.size && hash(bytes) === digest.toLowerCase(), '计划中的文件已变化');
    budget -= bytes.length;
    return bytes;
  }
  const input = JSON.parse(await load(path.join(root, 'git-input.json'), inputSha256, 128 * 1024));
  assert(shaPattern.test(input.base) && Array.isArray(input.files) && input.files.length && input.files.length <= 256,
    '请指定 main 基线与 1–256 个文件');
  const names = new Set();
  const files = [];
  for (const { path: name, sha256 } of input.files) {
    assert(typeof name === 'string' && /^(src|web|docs|tests|plugins)\/[^\\:\0]+$/.test(name) &&
      /\.(cs|csproj|tsx?|jsx?|mjs|css|md|html|py|svg)$/.test(name) && name.split('/').every(p => p && !p.startsWith('.') &&
        !/[\x00-\x1f. ]$/.test(p) && !['bin','obj','node_modules'].includes(p)) && !names.has(name.toLowerCase()),
      'Git 计划仅支持项目内明确列出的源码、文档和测试文件');
    names.add(name.toLowerCase());
    files.push({ name, data: await load(path.join(project,name),sha256,2*1024*1024) });
  }
  const client = github(repository());
  const main = async () => (await client.get('/git/ref/heads/main')).object?.sha;
  assert(await main() === input.base, 'main 已变化，请重新预检');
  const base = (await client.get('/git/commits/'+input.base)).tree?.sha;
  assert(shaPattern.test(base), '基线树无效');
  async function create(route, args) {
    const { sha } = await client.change('/git/'+route,'POST',args,201);
    assert(shaPattern.test(sha), 'Git 数据响应异常');
    return sha;
  }
  const entries = [];
  for (const { name, data } of files) {
    const sha = await create('blobs',{ content:data.toString('base64'),encoding:'base64' });
    entries.push({ path:name, mode:'100644', type:'blob', sha });
  }
  const tree = await create('trees',{base_tree:base,tree:entries});
  assert(tree !== base, '没有文件变化');
  const sha = await create('commits',{message:notes,tree,parents:[input.base]});
  assert(await main() === input.base,'main 已变化，已停止');
  await client.change('/git/refs/heads/main','PATCH',{sha,force:false},200);
  assert(await main() === sha,'未核实 main，勿自动重试');
  return { sha, count:files.length };
}

export function planDirectory(product,version) {
  assert(['workbench','signaling'].includes(product),'无效产品');
  versionNumber(version);
  return 'output/'+(product==='signaling'?'signal':'workbench')+'-release/'+version;
}
