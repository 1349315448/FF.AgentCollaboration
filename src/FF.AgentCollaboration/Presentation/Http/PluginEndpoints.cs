using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class PluginEndpoints
{
    internal static void Map(WebApplication app)
    {
        var group=app.MapGroup("/api/plugins");
        group.MapPost("/{id}/operations/discover",async (HttpContext http,string id,PluginToolGateway.SettingsInput input,PluginToolGateway gateway)=>{
            if(http.Request.Headers.ContainsKey("X-FF-Window-Grant")) return Results.StatusCode(403);
            return Results.Ok(await gateway.Discover(SecretEndpoints.Page(http),id,input,http.RequestAborted));
        }).RequireFullControlPage();
        group.MapPut("/{id}/operations",(HttpContext http,string id,PluginToolGateway.SettingsInput input,PluginToolGateway gateway)=>{
            if(http.Request.Headers.ContainsKey("X-FF-Window-Grant")) return Results.StatusCode(403);
            gateway.SaveOperations(SecretEndpoints.Page(http),id,input);
            return Results.NoContent();
        }).RequireFullControlPage();
        group.MapPut("/tool-grants",(HttpContext http,PluginToolGateway.GrantEdit input,PluginToolGateway gateway)=>{
            if(http.Request.Headers.ContainsKey("X-FF-Window-Grant")) return Results.StatusCode(403);
            gateway.EditGrants(SecretEndpoints.Page(http),input);
            return Results.NoContent();
        }).RequireFullControlPage();
        group.MapGet("/tool-grants",(HttpContext http,PluginToolGateway gateway)=>{
            if (http.Request.Headers.ContainsKey("X-FF-Window-Grant")) return Results.StatusCode(403);
            return Results.Ok(gateway.Grants(SecretEndpoints.Page(http)));
        }).RequireFullControlPage();
        group.MapDelete("/tool-grants/{id}",(HttpContext http,string id,PluginToolGateway gateway)=>{
            if (http.Request.Headers.ContainsKey("X-FF-Window-Grant")) return Results.StatusCode(403);
            gateway.Forget(SecretEndpoints.Page(http),id);
            return Results.NoContent();
        }).RequireFullControlPage();
        group.MapGet("",(HttpContext http,string? project,PluginService plugins)=>plugins.Catalog(SecretEndpoints.Page(http),project));
        group.MapPost("/preview",async (HttpContext http,string? project,SecretVault vault,PluginService plugins)=>{
            var page=SecretEndpoints.Page(http);
            vault.RequirePage(page);
            return plugins.Stage(page,await ReadZip(http),project);
        });
        group.MapPost("/install",(HttpContext http,PluginService plugins,PluginInstall input)=>
            plugins.Install(SecretEndpoints.Page(http),input));
        group.MapPut("/{id}/bindings",(HttpContext http,PluginService plugins,string id,PluginEdit input)=>
            plugins.Configure(SecretEndpoints.Page(http),id,input));
        group.MapPost("/{id}/request-missing",(HttpContext http,PluginService plugins,string id,PluginSecretRequest input)=>
            plugins.RequestMissing(SecretEndpoints.Page(http),id,input));
        group.MapGet("/{id}/export",(HttpContext http,PluginService plugins,string id)=>
            Results.File(plugins.Export(SecretEndpoints.Page(http),id),"application/zip",id+".zip"));
        group.MapDelete("/{id}",(HttpContext http,PluginService plugins,string id,string revision,bool? deleteData)=>
            plugins.Uninstall(SecretEndpoints.Page(http),id,revision,deleteData==true));
    }

    private static async Task<byte[]> ReadZip(HttpContext http)
    {
        if(!MediaTypeHeaderValue.TryParse(http.Request.ContentType,out var type) ||
            !type.MediaType.Equals("multipart/form-data",StringComparison.OrdinalIgnoreCase))
            throw new WorkbenchError("请使用表单上传插件 ZIP");
        string boundary=HeaderUtilities.RemoveQuotes(type.Boundary).Value??"";
        if(boundary.Length is <1 or >128) throw new WorkbenchError("插件上传表单无效");
        long limit=PluginArchive.UploadLimit+32*1024;
        if(http.Features.Get<IHttpMaxRequestBodySizeFeature>() is {IsReadOnly:false} feature) feature.MaxRequestBodySize=limit;
        if(http.Request.ContentLength>limit) throw new WorkbenchError("插件 ZIP 不能超过 16 MiB");
        try
        {
            var ct=http.RequestAborted;
            var reader=new MultipartReader(boundary,http.Request.Body) {BodyLengthLimit=PluginArchive.UploadLimit+1};
            var part=await reader.ReadNextSectionAsync(ct);
            if(part==null || !ContentDispositionHeaderValue.TryParse(part.ContentDisposition,out var disposition) ||
                !disposition.DispositionType.Equals("form-data",StringComparison.OrdinalIgnoreCase) ||
                HeaderUtilities.RemoveQuotes(disposition.Name).Value!="file" ||
                HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue?disposition.FileNameStar:disposition.FileName)
                    .Value?.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)!=true)
                throw new WorkbenchError("请选择一个 .zip 插件包");

            byte[] bytes=new byte[PluginArchive.UploadLimit+1];
            int length=await part.Body.ReadAtLeastAsync(bytes,bytes.Length,false,ct);
            if(length is 0 or >PluginArchive.UploadLimit || await reader.ReadNextSectionAsync(ct)!=null)
                throw new WorkbenchError("仅接受一个非空且不超过 16 MiB 的插件 ZIP");
            Array.Resize(ref bytes,length);
            return bytes;
        }
        catch(InvalidDataException) { throw new WorkbenchError("插件上传表单无效或超过大小上限"); }
    }
}
