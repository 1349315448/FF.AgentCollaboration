import { readFile } from 'node:fs/promises';
import { request } from 'node:https';
import { assert, serve, tool, ToolError, versionNumber } from './stdio.mjs';

const sessionPath = '/api/signaling/v1';
const operationPattern = /^[0-9a-f]{32}$/;
const versionPattern = /^\d+(?:\.\d+){2,3}$/;
const phases = new Set(['idle', 'check_failed', 'downloading', 'verifying', 'installing',
  'waiting', 'restarting', 'failed', 'cancelled']);

async function client() {
  const base = new URL(process.env.SIGNALING_BASE_URL ?? '');
  assert(base.protocol === 'https:' && base.pathname === '/' && !base.username && !base.password &&
    !base.search && !base.hash, 'SIGNALING_BASE_URL 必须是信令 HTTPS 源地址');
  const key = process.env.SIGNALING_ADMIN_KEY;
  assert(/^[0-9a-f]{64}$/i.test(key ?? ''), '请通过密钥卡片绑定 64 位十六进制信令维护密钥');
  const file = process.env.SIGNALING_TLS_CA;
  assert(file, '请通过文件密钥卡片绑定 TLS 公共证书或 CA');
  const ca = await readFile(file);
  assert(ca.includes('-----BEGIN CERTIFICATE-----'), 'TLS 文件密钥应为 PEM 公共证书或 CA');
  return (route, method = 'GET', data) => send(new URL(sessionPath + route, base), ca, key, method, data);
}

function send(url, ca, key, method, data) {
  const body = data === undefined ? null : Buffer.from(JSON.stringify(data));
  const headers = { accept: 'application/json' };
  if (url.pathname !== sessionPath + '/status') headers.authorization = 'Bearer ' + key;
  if (body) Object.assign(headers, { 'content-type': 'application/json', 'content-length': body.length });
  const signal = AbortSignal.timeout(18000);
  return new Promise((resolve, reject) => {
    const req = request(url, { ca, rejectUnauthorized: true, method, headers, signal }, async response => {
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
      const tls = error.code?.startsWith('ERR_TLS_') || [
        'DEPTH_ZERO_SELF_SIGNED_CERT', 'SELF_SIGNED_CERT_IN_CHAIN', 'UNABLE_TO_VERIFY_LEAF_SIGNATURE',
        'UNABLE_TO_GET_ISSUER_CERT_LOCALLY', 'CERT_HAS_EXPIRED',
      ].includes(error.code);
      reject(new ToolError(tls ? '信令 TLS 校验失败，请核对地址、证书有效期和绑定的 CA' :
        '无法连接信令服务，请核对地址和网络'));
    });
    req.end(body);
  });
}

function state(data) {
  assert(versionPattern.test(data?.current ?? '') && typeof data.managed === 'boolean' &&
    typeof data.configured === 'boolean' && phases.has(data.progress?.phase), '信令更新状态格式无效');
  const { current, available, configured, managed, progress, last } = data;
  return {
    current, available: versionPattern.test(available ?? '') ? available : null,
    configured, managed,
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

async function status(send, progress = false) {
  const response = await send('/updates' + (progress ? '?progress=true' : ''));
  assert(response.status === 200, '信令未返回更新状态');
  return state(response.json);
}

async function apply({ action, version, dryRun = true }) {
  if (action === 'apply') versionNumber(version);
  else assert(version === undefined, '重启不需要指定发布版本');
  const send = await client();
  const before = await status(send, action === 'restart');
  assert(before.managed, '请使用受管启动器运行信令服务');
  if (action === 'apply')
    assert(before.configured && before.available === version && before.progress.phase !== 'check_failed',
      '信令未报告此版本为已验签的可用更新');
  assert(['idle', 'failed', 'cancelled', 'check_failed'].includes(before.progress.phase), '信令已有更新或重启正在执行');
  const target = action === 'apply' ? version : before.current;
  if (dryRun) return { dryRun: true, action, target, current: before.current };
  const response = await send('/updates', 'POST', { action, version, mode: 'now' });
  assert(response.status === 202 && operationPattern.test(response.json?.id ?? ''), '信令未确认已受理更新');
  return { dryRun: false, action, target, current: before.current, id: response.json.id };
}

async function health({ expectedVersion, operationId }) {
  if (expectedVersion !== undefined) versionNumber(expectedVersion);
  assert(operationId === undefined || operationPattern.test(operationId), '操作编号无效');
  const send = await client();
  assert((await send('/status')).status === 204, '信令健康端点异常');
  const result = await status(send, true);
  const matchesVersion = expectedVersion === undefined || result.current === expectedVersion;
  const applied = operationId === undefined || (result.last?.id === operationId && result.last.status === 'applied');
  return { ...result, tlsVerified: true, healthy: matchesVersion && applied };
}

await serve('signaling-updater', {
  check_signaling_update: tool('从受信信令查询当前版本与可用签名更新', {}, [], async () => status(await client())),
  get_update_progress: tool('查看当前更新阶段与最近一次切换结果', {}, [], async () => status(await client(), true)),
  apply_signaling_update: tool('预检已确认的更新或重启，或提交信令维护请求', {
    action: { type: 'string', enum: ['apply', 'restart'] },
    version: { type: 'string', description: 'apply 时填写已验证的目标版本' },
    dryRun: { type: 'boolean', description: '默认 true。收到用户批准以后才传 false' },
  }, ['action'], apply),
  check_signaling_health: tool('核对 TLS、运行版本和最近一次已受理操作', {
    expectedVersion: { type: 'string' }, operationId: { type: 'string' },
  }, [], health),
});
