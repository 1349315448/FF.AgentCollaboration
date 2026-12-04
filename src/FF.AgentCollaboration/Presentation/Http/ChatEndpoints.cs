using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class ChatEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Map(WebApplication app,WorkbenchStartup startup)
    {
        var chat = app.MapGroup("/api/topics/{id}/chat");
        app.MapPost("/api/windows/{id}/messages", async (string id,HttpRequest request,CancellationToken ct) =>
        {
            if (!request.HasFormContentType) return Results.BadRequest(new { error = "请使用表单发送消息" });
            var bodySize = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodySize is { IsReadOnly:false }) bodySize.MaxRequestBodySize = 20L * WorkbenchStore.PaneFileLimit + 1024 * 1024;
            request.HttpContext.Features.Set<IFormFeature>(new FormFeature(request,new FormOptions
            {
                MultipartBodyLengthLimit = WorkbenchStore.PaneFileLimit, ValueLengthLimit = 500_000
            }));
            var uploads = new List<ChatUpload>();
            try
            {
                var form = await request.ReadFormAsync(ct);
                if (!Guid.TryParseExact(form["id"],"N",out var key) || form.Files.Count > 20)
                    return Results.BadRequest(new { error = "消息编号无效或附件数量超过 20" });
                foreach (var file in form.Files) uploads.Add(new(file.FileName,file.OpenReadStream()));
                using var db = new WorkbenchStore(startup.Root);
                db.PostPaneMessage(WorkbenchInput.Id(id),key.ToString("N"),form["text"].ToString(),uploads);
                return Results.Ok(new { id = key.ToString("N") });
            }
            catch (InvalidDataException) { return Results.BadRequest(new { error = "附件表单无效，每个文件最多 20 MiB" }); }
            finally { foreach (var upload in uploads) upload.Content.Dispose(); }
        });
        app.MapDelete("/api/windows/{id}/messages/{message}", (string id,string message,bool? edit,WorkbenchEvents events,HttpContext context) =>
        {
            if (!context.Request.Headers.ContainsKey("X-FF-View"))
                return Results.Json(new {error="请从工作台页面撤回待发消息"},statusCode:403);
            using var db=new WorkbenchStore(startup.Root);
            var cancelled=db.WithdrawPaneMessage(WorkbenchInput.Id(id),WorkbenchInput.Id(message),edit==true);
            events.Changed();
            return edit==true ? Results.Ok(new {text=cancelled.Text}) : Results.NoContent();
        });
        app.MapGet("/api/windows/{id}/messages/{message}/files/{index:int}", (string id,string message,int index) =>
        {
            using var db=new WorkbenchStore(startup.Root);
            var item=db.Pending(WorkbenchInput.Id(id),WorkbenchInput.Id(message));
            if (!item.IsPaneInput || index<0 || index>=item.Files.Length)
                throw new WorkbenchError("找不到待发附件",WorkbenchFailure.NotFound);
            string path=item.Files[index];
            string name=Path.GetFileName(path);
            TopicArchive.CheckPath(path);
            return Results.File(ProjectFileBrowser.OpenVerified(path),"application/octet-stream",
                name.StartsWith($"{index:00}-",StringComparison.Ordinal) ? name[3..] : name);
        });
        chat.MapGet("", (string id,string? before,string? refresh,HttpContext http) =>
        {
            using var db = new WorkbenchStore(startup.Root);
            return db.ChatHistory(WorkbenchInput.Id(id),before,refresh?.Split(','),WorkbenchHost.IsLoopback(http));
        });
        app.MapPost("/api/topics/{topic}/confirmations/{id}/decide", async (string topic, string id,
            UserConfirmationDecision input, HttpContext context, WorkbenchEvents events, Microsoft.Extensions.Logging.ILogger<Workbench> logger) =>
        {
            if (!WorkbenchHost.IsFullControlPage(context))
                throw new WorkbenchError("请在本机工作台页面处理确认卡片", WorkbenchFailure.Forbidden);
            if (input.Decision is not ("confirm" or "reject"))
                throw new WorkbenchError("请选择确认或拒绝");
            using var db = new WorkbenchStore(startup.Root);
            var card = db.ClaimConfirmation(WorkbenchInput.Id(topic), WorkbenchInput.Id(id));
            events.Changed();
            UserConfirmation Finish(string finalStatus, UserConfirmationResult finalResult)
            {
                var finished = db.FinishConfirmation(card, finalStatus, finalResult);
                events.Changed();
                return finished;
            }
            if (input.Decision == "reject") return Finish("rejected", new("用户已拒绝"));
            string status;
            UserConfirmationResult result;
            try
            {
                result = await ConfirmationExecution.Execute(card);
                status = result.ExitCode is null or 0 ? "completed" : "failed";
            }
            catch (WorkbenchError error)
            {
                status = "failed";
                result = new(error.Message);
            }
            catch (Exception error)
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger,
                    "Confirmation {ConfirmationId} failed: {ErrorType}", card.Id, error.GetType().Name);
                status = "failed";
                result = new(card.Request.Kind == "release_sign" ? "签名失败，请检查密钥、文件和权限" : "本机执行失败，请检查命令和工作目录");
            }
            return Finish(status, result);
        });
        chat.MapGet("/links",(string id) =>
        {
            using var db = new WorkbenchStore(startup.Root);
            return db.ChatLinks(WorkbenchInput.Id(id));
        });
        var userLinks = chat.MapGroup("/links");
        userLinks.AddEndpointFilter((context,next) => context.HttpContext.Request.Headers.ContainsKey("X-FF-View")
            ? next(context) : ValueTask.FromResult<object?>(Results.Json(new {error="请由工作台用户确认小组关联"},statusCode:403)));
        userLinks.MapPost("",(string id,ChatLinkInput input) =>
        {
            using var db = new WorkbenchStore(startup.Root);
            db.SetChatLink(WorkbenchInput.Id(id),WorkbenchInput.Id(input.Group),true);
            return Results.NoContent();
        });
        userLinks.MapDelete("/{group}",(string id,string group) =>
        {
            using var db = new WorkbenchStore(startup.Root);
            db.SetChatLink(WorkbenchInput.Id(id),WorkbenchInput.Id(group),false);
            return Results.NoContent();
        });
        userLinks.MapPut("",(string id,ChatLinkSelection[] input) =>
        {
            using var db = new WorkbenchStore(startup.Root);
            db.ConfigureChatLinks(WorkbenchInput.Id(id),input);
            return Results.NoContent();
        });
        chat.MapPost("", async (string id,HttpRequest request,CancellationToken ct) =>
        {
            var bodySize = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodySize is { IsReadOnly:false }) bodySize.MaxRequestBodySize = WorkbenchStore.TemporaryChatLimit + 1024 * 1024;
            string topic = WorkbenchInput.Id(id);
            ChatInput? input;
            var uploads = new List<ChatUpload>();
            try
            {
                if (request.HasFormContentType)
                {
                    if (request.HttpContext.Features.Get<IFormFeature>()?.Form==null)
                        request.HttpContext.Features.Set<IFormFeature>(new FormFeature(request,new FormOptions
                        {
                            MultipartBodyLengthLimit=WorkbenchStore.TemporaryChatLimit,
                            ValueLengthLimit=760_000
                        }));
                    var form = await request.ReadFormAsync(ct);
                    if (form["message"].ToString().Length > 760_000 || form.Files.Count > 20)
                        throw new WorkbenchError("附件或消息超过上限");
                    input = JsonSerializer.Deserialize<ChatInput>(form["message"].ToString(),Json);
                    foreach (var file in form.Files) uploads.Add(new(file.FileName,file.OpenReadStream()));
                }
                else input = await request.ReadFromJsonAsync<ChatInput>(ct);
                using var db = new WorkbenchStore(startup.Root);
                var post = db.PostUserChat(topic,input ?? throw new WorkbenchError("请填写消息"),uploads.ToArray());
                return Results.Ok(new { id = post });
            }
            catch (JsonException) { return Results.BadRequest(new { error = "聊天消息格式无效" }); }
            finally
            {
                foreach (var upload in uploads) upload.Content.Dispose();
            }
        });
        chat.MapGet("/{message}/attachments/{key}",(string id,string message,string key,string? view,HttpContext context) =>
        {
            using var db = new WorkbenchStore(startup.Root);
            string topic = WorkbenchInput.Id(id);
            var (path,name) = db.ChatFile(topic,message,key);
            if (view == "text") return Results.Ok(ProjectFileBrowser.ReadDocument(path,name));
            if (view == "inline")
                return WorkspaceFileEndpoints.Preview(context,ProjectFileBrowser.OpenDocumentPreview(path,name));
            return Results.File(ProjectFileBrowser.OpenVerified(path),"application/octet-stream",name,enableRangeProcessing:true);
        });
    }
}
