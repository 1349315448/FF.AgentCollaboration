import { createHash, createPublicKey, randomUUID, verify } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { lstat, readFile, readdir, realpath, rename, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { assert, versionNumber } from './stdio.mjs';

const supported = ['win-x64', 'linux-x64', 'linux-arm64'];
const platforms = (process.env.PLATFORMS?.trim() || supported.join(',')).split(',').map(x => x.trim());
assert(platforms.every(x => supported.includes(x)) && new Set(platforms).size === platforms.length, '发布平台为空、重复或不受支持');
const inputName = 'release-input.json';
export const signedName = 'ff-acp-update.json';
export const manifestLimit = 256 * 1024;
const assetLimit = 512 * 1024 * 1024;
const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const archiveName = rid => 'FF.AgentCollaboration-' + rid + (rid === 'win-x64' ? '.zip' : '.tar.gz');
const legacyArchive = /^FF\.AgentCollaboration-v?(\d+\.\d+\.\d+(?:\.\d+)?)-(?:windows-x64|win-x64|linux-x64|linux-arm64|osx-x64|osx-arm64|macos-x64|macos-arm64)\.(?:zip|tar\.gz)$/i;

export function repository() {
  const repo = process.env.RELEASE_REPO;
  assert(typeof repo === 'string' && /^[a-z0-9][a-z0-9-]{0,38}\/[a-z0-9_.-]{1,100}$/i.test(repo) &&
    !['.', '..'].includes(repo.split('/')[1]), 'RELEASE_REPO 必须是 GitHub 的 owner/repo');
  return repo;
}

export function publicUrl(repo, version, name) {
  return new URL('/' + repo + '/releases/download/v' + version + '/' + name, 'https://github.com');
}

function inside(root, target) {
  const rel = path.relative(root, target);
  return !path.isAbsolute(rel) && rel !== '..' && !rel.startsWith('..' + path.sep);
}

export async function releaseDirectory(input = 'output') {
  const project = await realpath(process.cwd());
  const output = path.join(project, 'output');
  const selected = path.resolve(project, input);
  assert(inside(output, selected), '发布目录必须在当前项目的 output 下');
  const outputReal = await realpath(output);
  const directory = await realpath(selected);
  assert(path.relative(output, outputReal) === '' && path.relative(selected, directory) === '', '发布目录不能经过链接或重解析点');
  assert((await lstat(directory)).isDirectory(), '发布目录无效');
  return directory;
}

async function inspectFile(file, limit) {
  const info = await lstat(file);
  assert(info.isFile() && !info.isSymbolicLink() && info.size > 0 && info.size <= limit, '发布文件缺失、超限或为链接');
  return info.size;
}

async function readSmall(file, limit = manifestLimit) {
  await inspectFile(file, limit);
  const bytes = await readFile(file);
  assert(bytes.length <= limit, '发布文件超过大小上限');
  return bytes;
}

async function optionallyRead(file) {
  try { return await readSmall(file); }
  catch (error) {
    if (error?.code === 'ENOENT') return null;
    throw error;
  }
}

async function packageFiles(directory, repo, version, product = 'workbench') {
  const signal = product === 'signaling';
  return Promise.all((signal ? ['linux-x64'] : platforms).map(async rid => {
    const name = signal ? 'FF.AgentCollaboration.Signaling-linux-x64.tar.gz' : archiveName(rid);
    const file = path.join(directory, name);
    const size = await inspectFile(file, assetLimit);
    const digest = createHash('sha256');
    let bytes = 0;
    for await (const chunk of createReadStream(file)) {
      bytes += chunk.length;
      assert(bytes <= size, '发布包在校验期间有变更，请重新准备');
      digest.update(chunk);
    }
    assert(bytes === size, '发布包在校验期间有变更，请重新准备');
    return { file, name, size, asset: {
      product, rid, url: publicUrl(repo, version, name).href.replace('/download/v', signal ? '/download/signaling-v' : '/download/v'), sha256: digest.digest('hex'),
    } };
  }));
}

const RELEASE_NOTES_MAX = 1000;
const RELEASE_NOTES_MIN_HAN = 2;

function notesText(notes) {
  assert(typeof notes === 'string' && notes.length > 0 && !/^[\s\ufeff]|[\s\ufeff]$/.test(notes) && !/[\x00-\x1f\x7f-\x9f]/.test(notes),
    `[RELEASE_NOTES_INVALID] notes：发布说明为空、含首尾空白或控制字符。修复：填写不含控制字符与首尾空白的中文发布说明（1–${RELEASE_NOTES_MAX} 字符，至少 ${RELEASE_NOTES_MIN_HAN} 个汉字）；未生成清单。`);
  assert(notes.length <= RELEASE_NOTES_MAX,
    `[RELEASE_NOTES_INVALID] notes：当前 ${notes.length}/${RELEASE_NOTES_MAX} 字符。修复：精简至 ${RELEASE_NOTES_MAX} 字符以内且保留至少 ${RELEASE_NOTES_MIN_HAN} 个汉字；未生成清单。`);
  const hanCount = (notes.match(/[\u3400-\u4dbf\u4e00-\u9fff]/g) || []).length;
  assert(hanCount >= RELEASE_NOTES_MIN_HAN,
    `[RELEASE_NOTES_INVALID] notes：当前仅含 ${hanCount}/${RELEASE_NOTES_MIN_HAN} 个汉字。修复：补充简洁可读的中文发布说明（至少 ${RELEASE_NOTES_MIN_HAN} 个汉字）；未生成清单。`);
  return notes;
}

function decodeEnvelope(raw) {
  const envelope = JSON.parse(raw.toString('utf8'));
  const parse = value => {
    assert(typeof value === 'string', '签名清单格式无效');
    const data = Buffer.from(value, 'base64');
    assert(data.length !== 0 && data.toString('base64') === value, '签名清单编码无效');
    return data;
  };
  return { payload: parse(envelope?.payload), signature: parse(envelope?.signature) };
}

async function publicKey() {
  const file = path.resolve(process.cwd(), process.env.PUBLIC_KEY_PATH || 'docs/update-public.pem');
  const pem = await readSmall(await realpath(file), 32 * 1024);
  assert(pem.toString('utf8').trimStart().startsWith('-----BEGIN PUBLIC KEY-----'), '请选择发布验签公钥 PEM');
  const key = createPublicKey(pem);
  assert(key.asymmetricKeyType === 'ec' && key.asymmetricKeyDetails?.namedCurve === 'prime256v1', '验签公钥必须是 P-256');
  return key;
}

export function verifyEnvelope(raw, key) {
  const { payload, signature } = decodeEnvelope(raw);
  assert(verify('sha256', payload, key, signature), '发布清单签名无效');
  return { payload, release: JSON.parse(payload.toString('utf8')) };
}

async function replaceInput(file, bytes) {
  const temp = file + '.' + randomUUID() + '.tmp';
  try {
    await writeFile(temp, bytes, { flag: 'wx', mode: 0o600 });
    await rename(temp, file);
  } finally {
    try { await unlink(temp); }
    catch (error) { if (error?.code !== 'ENOENT') throw error; }
  }
}

function older(left, right) {
  const a = left.split('.').map(Number), b = right.split('.').map(Number);
  for (let i = 0; i < 4; i++) {
    const x = a[i] ?? 0, y = b[i] ?? 0;
    if (x !== y) return x < y;
  }
  return false;
}

async function cleanArchives(directory, version) {
  const removed = [];
  for (const entry of await readdir(directory, { withFileTypes: true })) {
    const match = legacyArchive.exec(entry.name);
    if (entry.isFile() && match && older(match[1], version)) {
      await unlink(path.join(directory, entry.name));
      removed.push(entry.name);
    }
  }
  return removed.sort();
}

export async function prepare({ directory: input, version, notes, cleanOldArchives = false }) {
  versionNumber(version);
  const message = notesText(notes);
  const repo = repository(), directory = await releaseDirectory(input);
  const files = await packageFiles(directory, repo, version);
  const assets = files.map(item => item.asset);
  const payload = Buffer.from(JSON.stringify({ version, notes: message, assets }));
  const target = path.join(directory, inputName);
  const signed = path.join(directory, signedName);
  const currentInput = await optionallyRead(target), currentManifest = await optionallyRead(signed);
  // Keep an identical signature on retry. A previous payload must not occupy the fixed signing output.
  const stale = currentManifest !== null && !decodeEnvelope(currentManifest).payload.equals(payload);
  if (!currentInput?.equals(payload)) await replaceInput(target, payload);
  if (stale) await unlink(signed);
  const removedArchives = cleanOldArchives ? await cleanArchives(directory, version) : [];
  return {
    version, repo, payloadPath: path.relative(process.cwd(), target).split(path.sep).join('/'),
    expectedSha256: hash(payload), assets, removedArchives, removedStaleManifest: stale,
  };
}

export async function verifyLocal({ directory: input, version, product }) {
  if (version !== undefined) versionNumber(version);
  const directory = await releaseDirectory(input), repo = repository(), key = await publicKey();
  const manifestFile = path.join(directory, signedName);
  const raw = await readSmall(manifestFile);
  const { payload, release } = verifyEnvelope(raw, key);
  const prepared = await optionallyRead(path.join(directory, inputName));
  assert(!prepared || payload.equals(prepared), '签名载荷和当前工作目录的发布输入不同，请重新签署');
  versionNumber(release?.version);
  assert(version === undefined || release.version === version, '签名清单版本与指定版本不一致');
  notesText(release.notes);
  const files = await packageFiles(directory, repo, release.version, product);
  assert(Array.isArray(release.assets) && release.assets.length === files.length &&
    files.every(({ asset }) => release.assets.some(row => row?.product === asset.product && row.rid === asset.rid &&
      row.url === asset.url && typeof row.sha256 === 'string' && row.sha256.toLowerCase() === asset.sha256)),
    '签名清单的指定平台下载地址或 SHA-256 与本地产物不一致');
  return {
    repo, key, raw, release, files, manifestFile, manifestSha256: hash(raw), payloadSha256: hash(payload),
  };
}

export function summary(local) {
  return {
    version: local.release.version, repo: local.repo, manifestSha256: local.manifestSha256,
    payloadSha256: local.payloadSha256, assets: local.files.map(({ asset }) => asset),
  };
}
