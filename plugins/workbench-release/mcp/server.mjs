import { serve, tool } from './stdio.mjs';
import { prepare, summary, verifyLocal } from './manifest.mjs';
import { publish, verifyUrls } from './github.mjs';
import { cleanReleaseCache } from './cache.mjs';

const directory = { type: 'string', description: '固定产物目录，默认当前项目的 output' };
const version = { type: 'string', description: '发布版本号，例如 1.0.32' };
const dryRun = { type: 'boolean', description: '默认 true。经用户明确批准后才传 false' };

await serve('workbench-release', '1.0.1', {
  prepare_release_manifest: tool('扫描固定目录五平台包，原地更新签署载荷', {
    directory, version,
    notes: { type: 'string', description: '面向用户的中文发布说明' },
    cleanOldArchives: { type: 'boolean', description: '清理固定目录中确认早于本版本的旧命名工作台压缩包' },
  }, ['version', 'notes'], prepare),
  verify_signed_manifest: tool('验签并核对五平台包摘要', { directory, version }, [],
    async args => summary(await verifyLocal(args))),
  publish_github_release: tool('预检 GitHub 发布，或上传已验签的产物并公开版本', { directory, version, dryRun },
    ['version'], publish),
  verify_release_urls: tool('核验五平台公开 206 下载和签名清单', { directory, version }, ['version'], verifyUrls),
  clean_release_cache: tool('盘点或清理当前项目 output 内的历史发布目录与构建缓存', {
    repositoryPath: { type: 'string', description: '当前授权项目路径，默认当前目录' },
    dryRun,
  }, [], cleanReleaseCache),
});
