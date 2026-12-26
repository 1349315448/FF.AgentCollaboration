import { createHash } from 'node:crypto';
import { github } from './github.mjs';
import { repository } from './manifest.mjs';
import { assert, ToolError, versionNumber } from './stdio.mjs';

const digest = value => createHash('sha256').update(JSON.stringify(value)).digest('hex');
const validId = id => Number.isSafeInteger(id) && id > 0;
const compare = (a, b) => {
  for (let i = 0; i < 4; i++) {
    const difference = (a[i] ?? 0) - (b[i] ?? 0);
    if (difference) return difference;
  }
  return 0;
};

// Only exact stable product tags. Protect all ties at the maximum.
function productOf(r) {
  if (r.draft !== false || r.prerelease !== false || !r.published_at) return;
  const m = /^(signaling-)?v((?:0|[1-9]\d{0,8})(?:\.(?:0|[1-9]\d{0,8})){2,3})$/.exec(r.tag_name);
  if (m) return { product: m[1] ? 'signaling' : 'workbench', version: m[2].split('.').map(Number) };
}

function snapshot(r) {
  assert(validId(r?.id) && typeof r.tag_name === 'string' && typeof r.draft === 'boolean' &&
    typeof r.prerelease === 'boolean' && Array.isArray(r.assets), '发布记录不完整');
  let bytes = 0, mac = 0;
  const assets = r.assets.map(a => {
    assert(validId(a?.id) && typeof a.name === 'string' && Number.isSafeInteger(a.size) && a.size >= 0, '附件信息不完整');
    bytes += a.size;
    if (/osx|macos|darwin/i.test(a.name)) mac++;
    // Download counters fluctuate independently of the published content.
    return [a.id,a.name,a.size,a.digest,a.label,a.state,a.created_at,a.updated_at];
  }).sort((a,b) => a[0]-b[0]);
  assert(Number.isSafeInteger(bytes) && new Set(assets.map(a => a[0])).size === assets.length, '附件数据异常');
  const hash = digest([r.id,r.tag_name,r.target_commitish,r.draft,r.prerelease,r.immutable,r.name,r.body,
    r.created_at,r.published_at,r.updated_at,assets]);
  return { id:r.id, tag:r.tag_name, hash, count:assets.length, bytes, mac,
    locked:!!r.immutable || assets.some(a => a[5] !== 'uploaded'), ...productOf(r) };
}

async function scan(client, checkTime) {
  const rows = new Map();
  for (let page = 1; ; page++) {
    checkTime();
    const { data, more } = await client.releases(page);
    assert(Array.isArray(data) && data.length <= 100 && (!more || data.length), '发布分页异常');
    for (const r of data) {
      const row = snapshot(r);
      assert(!rows.has(row.id), '发布分页发生变化，请重新预览');
      rows.set(row.id, row);
    }
    if (!more && data.length < 100) break;
  }
  checkTime();
  const latest = snapshot(await client.get('/releases/latest'));
  assert(rows.get(latest.id)?.hash === latest.hash, 'Latest 与清单不一致，请重新预览');
  return { latest:latest.id, rows:[...rows.values()].sort((a,b) => a.id-b.id) };
}

function select(rows, latest, floors) {
  const maxima = {};
  for (const r of rows) {
    if (r.product && (!maxima[r.product] || compare(r.version, maxima[r.product]) > 0))
      maxima[r.product] = r.version;
  }
  return rows.filter(r => r.product && floors[r.product] && !r.locked && r.id !== latest &&
    compare(r.version, maxima[r.product]) < 0 && compare(r.version, floors[r.product]) < 0);
}

export async function cleanHistory({ workbenchMin, signalingMin, planId }) {
  const repo = repository();
  const client = github(repo);
  const floors = {};
  for (const [product, min] of Object.entries({workbench:workbenchMin, signaling:signalingMin}))
    if (min !== undefined) floors[product] = versionNumber(min).split('.').map(Number);
  assert(Object.keys(floors).length, '请指定工作台或信令最低保留版本');
  // Only the gateway starts a one-shot process with the reviewed inventory digest.
  const approval = process.env.FF_APPROVED_CLEANUP;
  delete process.env.FF_APPROVED_CLEANUP;
  if (planId !== undefined)
    assert(/^[a-f0-9]{32}$/.test(planId) && approval?.startsWith(planId + ':'), '请通过工作台确认清理');
  const end = Date.now() + (planId ? 540000 : 39000);
  const checkTime = () => assert(Date.now() < end, '已到安全时限');
  let deleted = 0, uncertain = null;
  try {
    let state = await scan(client, checkTime);
    const sha256 = digest([repo, floors, state]);
    const selected = select(state.rows, state.latest, floors);
    if (planId === undefined) return {
      repository:repo, sha256, total:state.rows.length, latest:state.latest,
      rows:selected.map(r => [r.tag, r.id, r.count, r.bytes, r.mac]),
    };
    assert(approval === planId + ':' + sha256, '发布清单已变化');
    for (const target of selected) {
      if (deleted) {
        const current = await scan(client, checkTime);
        assert(digest(current) === digest(state), '剩余发布或 Latest 已变化');
      }
      checkTime();
      const actual = snapshot(await client.get('/releases/' + target.id));
      assert(actual.hash === target.hash && actual.id !== state.latest, '版本、ID 或附件发生变化');
      checkTime();
      uncertain = target.tag;
      await client.removeRelease(target.id);
      deleted++;
      uncertain = null;
      state.rows = state.rows.filter(r => r.id !== target.id);
    }
    return { deleted };
  } catch (error) {
    if (planId === undefined) throw error;
    const failed = [401,403,422,429].includes(error.status) ? uncertain : null;
    return { deleted, failed, uncertain:failed ? null : uncertain, stopped:error instanceof ToolError ? error.message : '请求超时或通信失败' };
  }
}
