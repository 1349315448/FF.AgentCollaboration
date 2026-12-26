using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class KnowledgeEndpoints
{
    private sealed record ProjectMode(string Project, string Mode);
    private sealed record DocumentEdit(string Project, string Path, string Content, string? Version);

    internal static void Map(WebApplication app, WorkbenchStartup startup)
    {
        var group = app.MapGroup("/api/knowledge");
        group.RequireLoopback();
        group.MapPut("/project", (ProjectMode input) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            return new { mode = WorkbenchKnowledgeService.Configure(state, input.Project, input.Mode) };
        });
        group.MapGet("/search", (string project, string? query, string? scope, string? theme, string[] keywords,
            string? topicId, string? agentId, int? limit, bool? recordsOnly, int? offset, bool? includeArchived, CancellationToken ct) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            return WorkbenchKnowledgeService.Search(state, project, new KnowledgeQuery(query, scope, theme, keywords, topicId, limit, agentId,
                recordsOnly ?? false, offset ?? 0, includeArchived ?? false), ct: ct);
        });
        group.MapGet("/document", (string project, string path) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            var (document, fullPath) = WorkbenchKnowledgeService.ReadWithPath(state, project, path);
            return new { document.Path, document.Content, document.Body, document.Frontmatter, document.Version, fullPath };
        });
        group.MapPost("/open-folder", (string project, string path) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            WorkbenchKnowledgeService.OpenFolder(state, project, path);
            return Results.NoContent();
        }).RequireLoopback();
        group.MapPut("/document", (DocumentEdit input) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            string path = WorkbenchInput.Text(input.Path, "知识库路径", 512);
            string scope = path.Replace('\\', '/').Split('/')[0] switch
            {
                "project" => "project",
                "topics" => "topic",
                "agents" => "agent",
                _ => throw new WorkbenchError("请选择一个知识库文档")
            };
            return WorkbenchKnowledgeService.Write(state, input.Project,
                new KnowledgeWrite(scope, path, input.Content, ExpectedVersion: input.Version));
        }).WithMetadata(new RequestSizeLimitAttribute(6 * 512 * 1024 + 64 * 1024));
    }
}
