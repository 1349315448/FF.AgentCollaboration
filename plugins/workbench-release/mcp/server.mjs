import { serve, tool, assert } from './stdio.mjs';
import { prepare, summary, verifyLocal } from './manifest.mjs';
import { publish, verifyUrls, planDirectory, commitPush } from './github.mjs';
import { cleanHistory } from './history.mjs';
import { cleanReleaseCache } from './cache.mjs';

const directory = { type: 'string', description: '固定产物目录，默认当前项目的 output' };
const version = { type: 'string', description: '发布版本号，例如 1.0.32' };
const dryRun = { type: 'boolean', description: '默认 true。经用户明确批准后才传 false' };

const text = { type:'string' };
const plan = { product:{type:'string',enum:['workbench','signaling']},version,notes:text };
const release = { ...plan,commit:text,manifestSha256:text,dryRun };
const host = () => assert(false,'请通过工作台 release_plan 预检和执行');
function planned(product,args) {
  assert(args.product === product,'发布产品不匹配');
  return publish({...args,directory:planDirectory(product,args.version)});
}

await serve('workbench-release', '1.3.0', {
  clean_github_releases: tool('盘点绑定仓库的历史发布。至少填写一种最低保留版（含），不填的产品不动。提交原参数及 planId 申请一次确认，不删 Git 标签。', {
    workbenchMin:version, signalingMin:version, planId:text,
  }, [], cleanHistory),
  release_plan: tool('预检发布计划。steps 按顺序用逗号连接操作原名，提交时原样附加 planId，公开需 commit。', {
    ...plan, steps:text, commit:text, planId:text,
  }, ['version','product','notes','steps'],host),
  package_local: tool('在项目内将已有构建目录归档，不执行构建脚本。',{},[],host),
  sign_offline: tool('本机签署工作台离线清单并嵌入安装包。',{},[],host),
  sign_online: tool('本机签署工作台或信令在线更新清单。',{},[],host),
  git_commit_push: tool('核对文件摘要，创建提交并快进发布仓库 main。', {...plan,inputSha256:text},
    ['product','version','notes','inputSha256'],commitPush),
  publish_signaling_release: tool('按已确认的 main 提交补建缺失标签并公开信令版本，不更改 Latest。',release,
    ['product','version','notes','commit','manifestSha256'],args=>planned('signaling',args)),
  prepare_release_manifest: tool('扫描固定目录指定平台包，原地更新签署载荷', {
    directory, version,
    notes: { type: 'string', description: '面向用户的中文发布说明' },
    cleanOldArchives: { type: 'boolean', description: '清理固定目录中确认早于本版本的旧命名工作台压缩包' },
  }, ['version', 'notes'], prepare),
  verify_signed_manifest: tool('验签并核对指定平台包摘要', { directory, version }, [],
    async args => summary(await verifyLocal(args))),
  publish_github_release: tool('预检 GitHub 发布，或按已确认的 main 提交补建缺失标签、上传验签产物并公开版本', { ...release, directory },
    ['version'], args=>args.dryRun===false ? planned('workbench',args) : publish(args)),
  verify_release_urls: tool('核验指定平台公开 206 下载和签名清单', { directory, version }, ['version'], verifyUrls),
  clean_release_cache: tool('盘点或清理当前项目 output 内的历史发布目录与构建缓存', {
    repositoryPath: { type: 'string', description: '当前授权项目路径，默认当前目录' },
    dryRun,
  }, [], cleanReleaseCache),
});
