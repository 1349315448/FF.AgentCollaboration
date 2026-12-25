import { readFile } from 'node:fs/promises';
import { request } from 'node:https';
import { isIP } from 'node:net';
import { checkServerIdentity, connect } from 'node:tls';
import { assert, serve, tool, ToolError, versionNumber } from './stdio.mjs';

const sessionPath = '/api/signaling/v1';
const operationPattern = /^[0-9a-f]{32}$/;
const versionPattern = /^\d+(?:\.\d+){2,3}$/;
const phases = new Set(['idle', 'check_failed', 'downloading', 'verifying', 'installing',
  'waiting', 'restarting', 'failed', 'cancelled']);
const fingerprintPattern = /^[0-9a-f]{64}$/i;
const setupHint = '请一次性升级到支持托管更新的信令版本，使用受管启动器运行，并配置 Updates:AdminKeyHash、更新清单地址与验签公钥。';

async function client() {
  const base = new URL(process.env.SIGNALING_BASE_URL ?? '');
  assert(base.protocol === 'https:' && base.pathname === '/' && !base.username && !base.password &&
    !base.search && !base.hash, 'SIGNALING_BASE_URL 必须是信令 HTTPS 源地址');
  const key = process.env.SIGNALING_ADMIN_KEY;
  assert(fingerprintPattern.test(key ?? ''), '请通过密钥卡片绑定 64 位十六进制信令维护密钥');
  const suppliedPin = process.env.SIGNALING_TLS_SHA256?.trim();
  const pin = suppliedPin?.replace(/[:\s]/g, '').toLowerCase();
  assert(!suppliedPin || fingerprintPattern.test(pin), 'SIGNALING_TLS_SHA256 必须是 64 位十六进制证书指纹');
  const file = process.env.SIGNALING_TLS_CA;
  const ca = !pin && file ? await readFile(file).catch(() => {
    throw new ToolError('无法读取 SIGNALING_TLS_CA，请检查 PEM 公共证书路径');
  }) : undefined;
  assert(!ca || ca.includes('-----BEGIN CERTIFICATE-----'), 'SIGNALING_TLS_CA 应为 PEM 公共证书或 CA');
  return (route, method = 'GET', data, timeoutMs) => send(new URL(sessionPath + route, base), { ca, pin, key }, method, data, timeoutMs);
}

function pinnedConnection(pin, signal) {
  return ({ host, port }, ready) => {
    const socket = connect({ host, port, servername: isIP(host) ? undefined : host, signal, rejectUnauthorized: false });
    socket.once('error', ready);
    socket.once('secureConnect', () => {
      socket.removeListener('error', ready);
      const certificate = socket.getPeerCertificate();
      const now = Date.now();
      let failure;
      if (certificate.fingerprint256?.replace(/:/g, '').toLowerCase() !== pin)
        failure = '信令 TLS 证书指纹不匹配，请从服务器核对 SIGNALING_TLS_SHA256';
      else if (checkServerIdentity(host, certificate) ||
        !(Date.parse(certificate.valid_from) <= now && now <= Date.parse(certificate.valid_to)))
        failure = '信令 TLS 证书名称或有效期不匹配，请核对 HTTPS 地址及服务端证书';
      // 自签模式也必须先验证证书，再把连接交给 HTTP，避免提前发送维护密钥。
      if (failure) {
        socket.destroy();
        ready(new ToolError(failure));
        return;
      }
      ready(null, socket);
    });
  };
}

function send(url, { ca, pin, key }, method, data, timeoutMs = 18000) {
  const body = data === undefined ? null : Buffer.from(JSON.stringify(data));
  const headers = { accept: 'application/json' };
  if (url.pathname !== sessionPath + '/status') headers.authorization = 'Bearer ' + key;
  if (body) Object.assign(headers, { 'content-type': 'application/json', 'content-length': body.length });
  const signal = AbortSignal.timeout(Math.max(1, Math.min(18000, timeoutMs)));
  return new Promise((resolve, reject) => {
    const tlsOptions = pin ? { createConnection: pinnedConnection(pin, signal) } : { ca, rejectUnauthorized: true };
    const req = request(url, { ...tlsOptions, method, headers, signal }, async response => {
      try {
        if (response.statusCode === 204) {
          response.resume();
          resolve({ status: 204 });
          return;
        }
        if (![200, 202].includes(response.statusCode)) {
          response.resume();
          throw new ToolError('信令请求失败（HTTP ' + response.statusCode + '）');
        }
        const chunks = [];
        let size = 0;
        for await (const chunk of response) {
          size += chunk.length;
          assert(size <= 262144, '信令响应超过大小上限');
          chunks.push(chunk);
        }
        resolve({ status: response.statusCode, json: JSON.parse(Buffer.concat(chunks).toString('utf8')) });
      } catch (failure) { reject(failure); }
    });
    req.on('error', error => {
      if (error instanceof ToolError) {
        reject(error);
        return;
      }
      const tls = error.code?.startsWith('ERR_TLS_') || [
        'DEPTH_ZERO_SELF_SIGNED_CERT', 'SELF_SIGNED_CERT_IN_CHAIN', 'UNABLE_TO_VERIFY_LEAF_SIGNATURE',
        'UNABLE_TO_GET_ISSUER_CERT_LOCALLY', 'CERT_HAS_EXPIRED', 'CERT_NOT_YET_VALID',
      ].includes(error.code);
      reject(new ToolError(tls ? '信令 TLS 校验失败，请核对地址、证书有效期与信任链。自签证书请填写证书指纹' :
        '无法连接信令服务，请核对地址和网络'));
    });
    req.end(body);
  });
}

function state(data) {
  assert(versionPattern.test(data?.current ?? '') && typeof data.managed === 'boolean' &&
    typeof data.configured === 'boolean' && phases.has(data.progress?.phase), '信令更新状态格式无效');
  const { current, available, configured, managed, progress, last } = data;
  const notice = managed ? '信令服务尚未配置更新。' : '信令服务未通过受管启动器运行。';
  return {
    current, available: versionPattern.test(available ?? '') ? available : null,
    configured, managed,
    ...(!configured || !managed ? { setupHint: notice + setupHint } : {}),
    progress: {
      phase: progress.phase,
      downloadedBytes: Number.isSafeInteger(progress.downloadedBytes) ? progress.downloadedBytes : 0,
      totalBytes: Number.isSafeInteger(progress.totalBytes) ? progress.totalBytes : null,
      ...(['check_failed', 'failed'].includes(progress.phase) ? { error: '请检查信令进程日志中的更新失败原因' } : {}),
    },
    last: operationPattern.test(last?.id ?? '') && ['applied', 'failed'].includes(last.status) &&
      versionPattern.test(last.version ?? '') ? { id: last.id, status: last.status, version: last.version } : null,
  };
}

async function status(send, progress = false, timeoutMs) {
  const response = await send('/updates' + (progress ? '?progress=true' : ''), 'GET', undefined, timeoutMs);
  assert(response.status === 200, '信令未返回更新状态');
  return state(response.json);
}

async function apply({ action, version, dryRun = true }, budget) {
  if (action === 'apply') versionNumber(version);
  else assert(version === undefined, '重启不需要指定发布版本');
  const send = await client();
  const before = await status(send, action === 'restart', budget?.());
  assert(before.managed && (action === 'restart' || before.configured), before.setupHint);
  if (action === 'apply')
    assert(before.available === version && before.progress.phase !== 'check_failed',
      '信令未报告此版本为已验签的可用更新');
  assert(['idle', 'failed', 'cancelled', 'check_failed'].includes(before.progress.phase), '信令已有更新或重启正在执行');
  const target = action === 'apply' ? version : before.current;
  const result = { dryRun, action, target, current: before.current };
  if (before.setupHint) result.setupHint = before.setupHint;
  if (dryRun) return result;
  const response = await send('/updates', 'POST', { action, version, mode: 'now' }, budget?.());
  assert(response.status === 202 && operationPattern.test(response.json?.id ?? ''), '信令未确认已受理更新');
  return { ...result, id: response.json.id };
}

async function health({ expectedVersion, operationId }, budget) {
  if (expectedVersion !== undefined) versionNumber(expectedVersion);
  assert(operationId === undefined || operationPattern.test(operationId), '操作编号无效');
  const send = await client();
  assert((await send('/status', 'GET', undefined, budget?.())).status === 204, '信令健康端点异常');
  const result = await status(send, true, budget?.());
  const matchesVersion = expectedVersion === undefined || result.current === expectedVersion;
  const applied = operationId === undefined || (result.last?.id === operationId && result.last.status === 'applied');
  return { ...result, tlsVerified: true, healthy: matchesVersion && applied };
}

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

async function applyAndVerify({ action, version, timeoutSeconds = 90 }) {
  assert(Number.isInteger(timeoutSeconds) && timeoutSeconds >= 30 && timeoutSeconds <= 105,
    'timeoutSeconds 需为 30 到 105 之间的整数（预留宿主 120 秒单步超时余量）');
  const deadline = Date.now() + timeoutSeconds * 1000;
  let lastState;
  let submitted;
  const wrap = (reason) => new ToolError(
    `信令已受理（id=${submitted.id}，phase=${lastState?.progress.phase ?? 'unknown'}）：${reason}，请先核对服务状态，勿盲目重试`);
  const budget = () => {
    const left = deadline - Date.now();
    if (left <= 0) throw submitted ? wrap('等待完成超时') : new ToolError('信令预检超时，请先核对服务状态');
    return Math.min(18000, left);
  };
  submitted = await apply({ action, version, dryRun: false }, budget);
  const send = await client();
  while (Date.now() < deadline) {
    const remaining = deadline - Date.now();
    await sleep(Math.min(2000, remaining));
    if (Date.now() >= deadline) break;
    try {
      lastState = await status(send, true, budget());
    } catch {
      continue;
    }
    if (lastState.last?.id === submitted.id) {
      if (lastState.last.status === 'failed')
        throw wrap('操作已失败');
      if (lastState.last.status === 'applied') {
        let verified;
        try {
          verified = await health({ expectedVersion: submitted.target, operationId: submitted.id }, budget);
        } catch (err) {
          throw wrap(`健康核验异常（${err instanceof Error ? err.message : '未知错误'}）`);
        }
        if (!verified.healthy)
          throw wrap(`已切换但健康核验未通过（current=${verified.current}，expected=${submitted.target}）`);
        return { ok: true, action, target: submitted.target, id: submitted.id, ...verified };
      }
    }
    if (['failed', 'cancelled'].includes(lastState.progress.phase))
      throw wrap('操作未完成');
  }
  throw wrap('等待完成超时');
}

await serve('signaling-updater', '1.1.0', {
  check_signaling_update: tool('从受信信令查询当前版本与可用签名更新', {}, [], async () => status(await client())),
  get_update_progress: tool('查看当前更新阶段与最近一次切换结果', {}, [], async () => status(await client(), true)),
  apply_signaling_update: tool('预检已确认的更新或重启，或提交信令维护请求', {
    action: { type: 'string', enum: ['apply', 'restart'] },
    version: { type: 'string', description: 'apply 时填写已验证的目标版本' },
    dryRun: { type: 'boolean', description: '默认 true。收到用户批准以后才传 false' },
  }, ['action'], apply),
  apply_and_verify_update: tool('提交已授权的更新或重启，自动轮询进度并核对 TLS、版本与健康状态', {
    action: { type: 'string', enum: ['apply', 'restart'] },
    version: { type: 'string', description: 'apply 时填写已验证的目标版本' },
    timeoutSeconds: { type: 'number', description: '总超时秒数（30–105，默认 90，预留宿主 120 秒上限余量）' },
  }, ['action'], applyAndVerify),
  check_signaling_health: tool('核对 TLS、运行版本和最近一次已受理操作', {
    expectedVersion: { type: 'string' }, operationId: { type: 'string' },
  }, [], health),
});
