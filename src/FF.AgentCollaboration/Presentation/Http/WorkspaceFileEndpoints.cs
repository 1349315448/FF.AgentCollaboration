using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class WorkspaceFileEndpoints
{
    internal static void Map(WebApplication app, WorkbenchStartup startup)
    {
        ProjectFileBrowser Browser(string project)
        {
            using var store = new WorkbenchStore(startup.Root);
            return new(store.WorkspacePath(project));
        }
        var files = app.MapGroup("/api/workspace");
        files.MapGet("/tasks", (string topic) =>
        {
            using var store=new WorkbenchStore(startup.Root);
            string id=WorkbenchInput.Id(topic);
            return store.TaskWorkspaces().Where(workspace=>workspace.Topic==id && File.Exists(Path.Combine(workspace.Path,".git"))).ToArray();
        });
        files.MapPost("/tasks", async (TaskWorkspaceRequest input,CancellationToken ct) =>
        {
            using var store=new WorkbenchStore(startup.Root);
            return Results.Ok(await store.CreateTaskWorkspace(input.Topic,input.Name,ct));
        }).RequireFullControlPage();
        files.MapGet("/tree", (string project, string? path, bool? showIgnored, CancellationToken ct) =>
            new { entries = Browser(project).Tree(path, showIgnored == true, ct) });
        files.MapGet("/search", (string project, string? q, bool? showIgnored, CancellationToken ct) =>
            Browser(project).Search(q, showIgnored == true, ct));
        files.MapPost("/open-folder", (string project, string path) =>
        {
            Browser(project).OpenFolder(path);
            return Results.NoContent();
        }).RequireLoopback();
        files.MapGet("/file", (HttpContext context, string project, string path, bool? image, bool? raw) =>
        {
            var browser = Browser(project);
            if (image != true && raw != true) return Results.Ok(browser.Read(path));
            return Preview(context,browser.OpenPreview(path, image == true));
        });
        files.MapPut("/file", (WorkspaceEdit edit) => Browser(edit.Project).Save(edit))
            .WithMetadata(new RequestSizeLimitAttribute(6 * ProjectFileBrowser.Limit + 64 * 1024));
        files.MapGet("/documents", (string topic) =>
        {
            using var store = new WorkbenchStore(startup.Root);
            return store.WorkspaceDocuments(WorkbenchInput.Id(topic));
        });
        files.MapGet("/documents/{id}", (HttpContext context, string topic, string id) =>
        {
            using var store = new WorkbenchStore(startup.Root);
            string path = store.WorkspaceDocument(WorkbenchInput.Id(topic), WorkbenchInput.Id(id));
            var file = ProjectFileBrowser.ReadDocument(path);
            return WorkbenchAccess.IsLoopback(context) ? file with { FullPath = Path.GetFullPath(path) } : file;
        });
        files.MapPost("/documents/{id}/open-folder", (string topic, string id) =>
        {
            using var store = new WorkbenchStore(startup.Root);
            string path = store.WorkspaceDocument(WorkbenchInput.Id(topic), WorkbenchInput.Id(id));
            using var verified = ProjectFileBrowser.OpenVerified(path);
            Infrastructure.Processes.HostCommand.OpenContainingFolder(Path.GetFullPath(path));
            return Results.NoContent();
        }).RequireLoopback();
    }

    private sealed record TaskWorkspaceRequest(string Topic,string Name);

    internal static IResult Preview(HttpContext context, (FileStream Stream, string Mime) media)
    {
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.ContentSecurityPolicy = media.Mime == "application/pdf"
            ? "frame-ancestors 'self'; base-uri 'none'" : "sandbox; default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'";
        return Results.File(media.Stream, media.Mime, enableRangeProcessing:true);
    }
}
