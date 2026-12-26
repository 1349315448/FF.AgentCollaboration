import assert from "node:assert/strict";
import test from "node:test";
import { createServer } from "vite";

test("knowledgeTree isolates project scope from crowded topic records and formats hierarchy", async () => {
  const server = await createServer({
    configFile: false,
    server: { middlewareMode: true, ws: false },
    optimizeDeps: { noDiscovery: true },
    logLevel: "error",
  });
  try {
    const { buildKnowledgeTree, defaultFolderOpen, mergeKnowledgeScopes } = await server.ssrLoadModule(
      "/src/components/inspector/knowledgeTree.ts"
    );

    const projectDocs = [
      { path: "project/INDEX.md", title: "项目知识索引", scope: "project" },
      { path: "project/chains/群聊投递.md", title: "群聊投递", scope: "project" },
      { path: "project/chains/语音输入.md", title: "语音输入", scope: "project" },
      { path: "project/rules/权限-页面与窗口.md", title: "权限边界", scope: "project" },
      { path: "project/archive/2026-12-26/INDEX.md", title: "旧索引", scope: "project" },
      { path: "project/history/legacy.md", title: "旧台账", scope: "project" },
    ];
    const topicDocs = [
      { path: "topics/协作-abc/TEAM.md", title: "团队", scope: "topic" },
      { path: "topics/协作-abc/PLAN.md", title: "计划", scope: "topic" },
      ...Array.from({ length: 120 }, (_, i) => ({
        path: `topics/协作-abc/records/成员A/2026-12-26-rec-${i}.md`,
        title: `记录 ${i}`,
        scope: "topic",
      })),
    ];
    const agentDocs = [
      { path: "agents/成员A/notes.md", title: "备忘", scope: "agent", agentId: "a1" },
    ];

    const merged = mergeKnowledgeScopes([projectDocs, topicDocs, projectDocs.slice(0, 1), agentDocs]);
    assert.equal(merged.length, projectDocs.length + topicDocs.length + agentDocs.length);
    assert.equal(merged.filter(e => e.scope === "project").length, projectDocs.length);

    const projectTree = buildKnowledgeTree(projectDocs, 1);
    assert.equal(projectTree.totalCount, 6);
    assert.deepEqual(projectTree.files.map(f => f.path), ["project/INDEX.md"]);
    assert.deepEqual(projectTree.folders.map(f => f.name), ["chains", "rules", "archive", "history"]);
    assert.equal(projectTree.folders[0].totalCount, 2);
    assert.equal(defaultFolderOpen(projectTree.folders[0], false, false), true);
    assert.equal(defaultFolderOpen(projectTree.folders[2], false, false), false);
    assert.equal(defaultFolderOpen(projectTree.folders[2], true, false), true);

    const topicTree = buildKnowledgeTree(topicDocs, 2);
    assert.equal(topicTree.totalCount, 122);
    assert.deepEqual(topicTree.files.map(f => f.name ?? f.path), ["topics/协作-abc/TEAM.md", "topics/协作-abc/PLAN.md"]);
    assert.equal(topicTree.folders.length, 1);
    assert.equal(topicTree.folders[0].name, "records");
    assert.equal(topicTree.folders[0].totalCount, 120);
    assert.equal(defaultFolderOpen(topicTree.folders[0], false, false), false);
    assert.equal(defaultFolderOpen(topicTree.folders[0], true, false), true);
    assert.equal(defaultFolderOpen(topicTree.folders[0], false, true), true);
  } finally {
    await server.close();
  }
});
