import { lstat, mkdtemp, readdir, realpath, rename, rm, rmdir } from 'node:fs/promises';
import path from 'node:path';
import { assert, ToolError } from './stdio.mjs';
import { releaseDirectory } from './manifest.mjs';

const oldRelease = /^(?:\d{4}-\d{2}-\d{2}-)(?:(?:工作台|信令)-)?v?\d+(?:\.\d+){2,3}-发布$/u;
const protectedName = /(?:宣传|素材|测试工具|验收|marketing|promo|test[-_ ]?tools|ui[-_ ]?tools|node_modules|playwright|^python$|^chromium$|^webkit$)|\.(?:mp4|mov|psd|prproj|aep|fig)$/iu;

async function inspect(root) {
  const todo = [root];
  let bytes = 0;
  while (todo.length) {
    const file = todo.pop();
    const metadata = await lstat(file);
    if (metadata.isSymbolicLink() || file === root && !metadata.isDirectory() ||
        !metadata.isDirectory() && !metadata.isFile())
      return { reason: '含链接、重解析点或非普通文件' };
    if (metadata.isDirectory()) {
      if (path.relative(file, await realpath(file)) !== '') return { reason: '含重解析点' };
      for (const name of await readdir(file)) {
        if (protectedName.test(name)) return { reason: '含素材、验收文件或测试工具' };
        todo.push(path.join(file, name));
      }
    } else bytes += metadata.size;
  }
  return { bytes };
}

async function removeCandidate(output, name) {
  const source = path.join(output, name);
  const staging = await mkdtemp(path.join(output, '.ff-release-clean-'));
  const detached = path.join(staging, 'cache');
  let moved = false;
  try {
    // Keep recursive deletion inside a private, newly allocated staging path under output.
    await rename(source, detached);
    moved = true;
    const check = await inspect(detached);
    if (check.reason) {
      await rename(detached, source);
      moved = false;
      return check;
    }
    await rm(detached, { recursive: true });
    moved = false;
    return check;
  } catch (failure) {
    if (moved) {
      try {
        await rename(detached, source);
        moved = false;
      } catch {
        throw new ToolError('清理中断，剩余文件保存在 output/' + path.basename(staging) + '/cache');
      }
    }
    throw failure;
  } finally {
    if (!moved) await rmdir(staging);
  }
}

export async function cleanReleaseCache({ repositoryPath = '.', dryRun = true }) {
  const project = await realpath(process.cwd());
  const target = await realpath(path.resolve(project, repositoryPath));
  assert(path.relative(project, target) === '', '只能清理当前授权项目的 output');
  const output = await releaseDirectory();
  const candidates = [], skipped = [], removed = [];
  for (const name of (await readdir(output)).sort()) {
    if (name !== '.build-cache' && !oldRelease.test(name)) continue;
    const check = await inspect(path.join(output, name));
    if (check.reason) skipped.push({ name, reason: check.reason });
    else candidates.push({ name, bytes: check.bytes });
  }

  if (!dryRun) {
    for (const { name } of candidates) {
      assert(await releaseDirectory() === output, '项目输出目录已变化，已停止清理');
      const check = await removeCandidate(output, name);
      if (check.reason) skipped.push({ name, reason: check.reason });
      else removed.push({ name, bytes: check.bytes });
    }
  }
  return { dryRun, candidates, totalBytes: candidates.reduce((sum, item) => sum + item.bytes, 0), removed, skipped };
}
