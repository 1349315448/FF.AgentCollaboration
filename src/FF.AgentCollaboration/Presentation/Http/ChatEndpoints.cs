using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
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
        app.MapPost("/api/windows/{id}/messages", async (string id,HttpRequest request,WorkbenchEvents events,CancellationToken ct) =>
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
                events.Changed();
                return Results.Ok(new { id = key.ToString("N") });
            }
            catch (InvalidDataException) { return Results.BadRequest(new { error = "附件表单无效，每个文件最多 20 MiB" }); }
            finally { foreach (var upload in uploads) upload.Content.Dispose(); }
        });
        app.MapDelete("/api/windows/{id}/messages/{message}", (string id,string message,bool? edit,WorkbenchEvents events) =>
        {
            using var db=new WorkbenchStore(startup.Root);
            var cancelled=db.WithdrawPaneMessage(WorkbenchInput.Id(id),WorkbenchInput.Id(message),edit==true);
            events.Changed();
            return edit==true ? Results.Ok(new {text=cancelled.Text}) : Results.NoContent();
        }).RequirePage("请从工作台页面撤回待发消息");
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
        chat.MapGet("", (string id,string? before,string? refresh,HttpContext http,Workbench host,WorkbenchEvents events) =>
        {
            using var db = new WorkbenchStore(startup.Root);
            var topic=WorkbenchInput.Id(id);
            bool local=WorkbenchAccess.IsLoopback(http);
            var posts=db.ChatHistory(topic,before,refresh?.Split(','),local);
            if (local && !http.Request.Headers.ContainsKey("X-FF-Window-Grant"))
                host.PlatformTerminals.Traces.Enrich(db,topic,posts,ActiveChatPage(http,events));
            return posts;
        });
        static bool ActiveChatPage(HttpContext http,WorkbenchEvents events) =>
            !http.Request.Headers.ContainsKey("X-FF-Window-Grant") && SecretEndpoints.Page(http) is { } page &&
            events.ActivePage(page.Id,page.Device);
        chat.MapPost("/{postId}/dispatch",(string id,string postId,ChatDispatchInput input,HttpContext http,WorkbenchEvents events)=>{
            if (!ActiveChatPage(http,events)) return Results.StatusCode(403);
            using var db=new WorkbenchStore(startup.Root);
            db.DispatchUserChat(WorkbenchInput.Id(id),WorkbenchInput.Id(postId),input);
            return Results.Ok(new {id=postId});
        }).RequireFullControlPage();
        chat.MapPost("/{postId}/cancel",(string id,string postId,HttpContext http,WorkbenchEvents events)=>
        {
            if (!ActiveChatPage(http,events)) return Results.StatusCode(403);
            using var db=new WorkbenchStore(startup.Root);
            var result=db.CancelUserChat(WorkbenchInput.Id(id),WorkbenchInput.Id(postId));
            return Results.Json(result,statusCode:result.Error==null?200:409);
        }).RequireFullControlPage("请从已解锁的工作台页面撤回消息");
        chat.MapGet("/{postId}/receipts/{receiptId}/trace",(string id,string postId,string receiptId,
            HttpContext http,Workbench host,WorkbenchEvents events)=>{
            http.Response.Headers.CacheControl="no-store";
            if (http.Request.Headers.ContainsKey("X-FF-Window-Grant") || SecretEndpoints.Page(http) is not { } page ||
                !events.ActivePage(page.Id,page.Device)) return Results.StatusCode(403);
            using var db=new WorkbenchStore(startup.Root);
            return Results.Ok(host.PlatformTerminals.Traces.Detail(db,WorkbenchInput.Id(id),
                WorkbenchInput.Id(postId),WorkbenchInput.Id(receiptId)));
        }).RequireFullControlPage("请从已解锁的工作台页面查看终端详情");
        app.MapPost("/api/topics/{topic}/confirmations/{id}/decide", (string topic,string id,
            UserConfirmationDecision input,HttpContext http,UserConfirmations confirmations)=>
            confirmations.Decide(topic,id,input,SecretEndpoints.Page(http)))
            .RequireFullControlPage("请在本机工作台页面处理确认卡片");
        app.MapPost("/api/topics/{topic}/confirmations/{id}/flow", (string topic,string id,
            PluginToolGateway.FlowDecision input,HttpContext http,PluginToolGateway tools)=>
            tools.ControlFlow(WorkbenchInput.Id(topic),WorkbenchInput.Id(id),input,SecretEndpoints.Page(http)))
            .RequireFullControlPage("请在已解锁的工作台操作流程");
        chat.MapGet("/links",(string id) =>
        {
            using var db = new WorkbenchStore(startup.Root);
            return db.ChatLinks(WorkbenchInput.Id(id));
        });
        var userLinks = chat.MapGroup("/links");
        userLinks.RequirePage("请由工作台用户确认小组关联");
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
        chat.MapPost("", async (string id,HttpRequest request,WorkbenchEvents events,VoiceGateway voice,CancellationToken ct) =>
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
                if (input==null) throw new WorkbenchError("请填写消息");
                bool reuse=input.ReuseFrom!=null || input.AttachmentKeys is {Length:>0};
                if (input.AnswerChoice && !WorkbenchAccess.IsLoopback(request.HttpContext)) return Results.StatusCode(403);
                if ((reuse || input.AnswerChoice) && !ActiveChatPage(request.HttpContext,events)) return Results.StatusCode(403);
                Action? validate=null;
                if(input.VoiceTarget is {} target)
                {
                    if(target.TopicId!=topic || input.HumanPeer!=null || input.Targets is not [var to] || to!=target.Id ||
                        !ActiveChatPage(request.HttpContext,events))return Results.StatusCode(403);
                    var owner=VoiceEndpoints.Page(request.HttpContext);
                    validate=()=>voice.CheckRecipient(owner,target,db);
                }
                var post = reuse ? db.ReuseChatAttachments(topic,input,uploads,validate)
                    : db.PostUserChat(topic,input,uploads.ToArray(),validateDispatch:validate);
                return Results.Ok(new { id = post });
            }
            catch (JsonException) { return Results.BadRequest(new { error = "聊天消息格式无效" }); }
            finally
            {
                foreach (var upload in uploads) upload.Content.Dispose();
            }
        });
        chat.MapPost("/{message}/forward",(string id,string message,ChatForwardInput input,ChatForwarding forwarding) =>
            Results.Ok(new {id=forwarding.Send(id,message,input)})).RequirePage("请从工作台页面转发消息");
        chat.MapGet("/{message}/attachments/{key}",(string id,string message,string key,string? view,HttpContext context) =>
        {
            using var db = new WorkbenchStore(startup.Root);
            string topic = WorkbenchInput.Id(id);
            var (path,name) = db.ChatFile(topic,message,key);
            if (view == "text")
            {
                var file = ProjectFileBrowser.ReadDocument(path,name);
                return Results.Ok(WorkbenchAccess.IsLoopback(context) ? file with { FullPath = Path.GetFullPath(path) } : file);
            }
            if (view == "inline")
                return WorkspaceFileEndpoints.Preview(context,ProjectFileBrowser.OpenDocumentPreview(path,name));
            // Some WebKit ports use the ASCII fallback even when filename* is present.
            var disposition=new ContentDispositionHeaderValue("attachment") { FileNameStar=name };
            context.Response.Headers.ContentDisposition=disposition.ToString();
            return Results.File(ProjectFileBrowser.OpenVerified(path),"application/octet-stream",enableRangeProcessing:true);
        });
        chat.MapPost("/{message}/attachments/{key}/open-folder",(string id,string message,string key) =>
        {
            using var db = new WorkbenchStore(startup.Root);
            var (path,_) = db.ChatFile(WorkbenchInput.Id(id),message,key);
            using var verified = ProjectFileBrowser.OpenVerified(path);
            Infrastructure.Processes.HostCommand.OpenContainingFolder(Path.GetFullPath(path));
            return Results.NoContent();
        }).RequireLoopback();
    }
}
