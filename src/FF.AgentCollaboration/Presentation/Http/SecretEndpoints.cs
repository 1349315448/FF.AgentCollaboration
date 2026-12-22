using System.Security.Cryptography;
using System.Text.Json;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class SecretEndpoints
{
    private sealed record RevealInput(string? Code,string? Revision);
    private const int MetadataLimit=32*1024;
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);

    internal static SecretPage? Page(HttpContext http)
    {
        string device=WorkbenchAccess.DeviceScope(http);
        return WorkbenchAccess.IsLoopback(http) && (device==WorkbenchEvents.LocalDevice || WorkbenchAccess.IsBoundRemote(http)) &&
            Guid.TryParse(http.Request.Headers["X-FF-View"],out var id) ? new(id,device) : null;
    }

    internal static void Map(WebApplication app)
    {
        var vault=app.MapGroup("/api/secrets");
        vault.MapGet("",(HttpContext http,SecretVault secrets)=>secrets.Catalog(Page(http)));
        vault.MapPost("/{id}/reveal",(HttpContext http,string id,SecretVault secrets,PrivacyLock privacy,RevealInput input)=>
        {
            if(http.Request.Headers.ContainsKey("X-FF-Access"))
                throw new WorkbenchError("请从工作台页面查看",WorkbenchFailure.Forbidden);
            return secrets.Reveal(Page(http),privacy,WorkbenchInput.Id(id),input.Code,input.Revision);
        }).RequireFullControlPage();
        vault.MapPost("",async (HttpContext http,SecretVault secrets)=>{
            var (input,file)=await Read<SecretWrite>(http,secrets);
            using(file) return secrets.Create(Page(http),input,file);
        });
        vault.MapPut("/{id}",async (string id,HttpContext http,SecretVault secrets)=>{
            var (input,file)=await Read<SecretWrite>(http,secrets);
            using(file) return secrets.Update(Page(http),WorkbenchInput.Id(id),input,file);
        });
        vault.MapDelete("/{id}",(string id,string revision,HttpContext http,SecretVault secrets)=>{
            secrets.Delete(Page(http),WorkbenchInput.Id(id),WorkbenchInput.Id(revision));
            return Results.NoContent();
        });
        app.MapPut("/api/windows/{id}/secret-permissions",(string id,SecretPermissions permissions,HttpContext http,SecretVault secrets)=>
            secrets.SetPermissions(Page(http),WorkbenchInput.Id(id),permissions));
        app.MapPost("/api/topics/{topic}/confirmations/{id}/secret",async (string topic,string id,HttpContext http,SecretVault secrets)=>{
            var (input,file)=await Read<SecretCardDecision>(http,secrets);
            using(file) return secrets.Decide(Page(http),WorkbenchInput.Id(topic),WorkbenchInput.Id(id),input,file);
        });
    }

    private static async Task<(T Input,SecretFileUpload? File)> Read<T>(HttpContext http,SecretVault secrets) where T:class
    {
        secrets.RequirePage(Page(http));
        bool multipart=MediaTypeHeaderValue.TryParse(http.Request.ContentType,out var type) &&
            type.MediaType.Equals("multipart/form-data",StringComparison.OrdinalIgnoreCase);
        int limit=multipart ? SecretReference.FileLimit+64*1024 : 128*1024;
        if(http.Features.Get<IHttpMaxRequestBodySizeFeature>() is {IsReadOnly:false} size) size.MaxRequestBodySize=limit;
        if(http.Request.ContentLength>limit) throw new WorkbenchError("密钥表单超过上限，单个文件最多 2 MiB");
        try
        {
            if(multipart)
            {
                string boundary=HeaderUtilities.RemoveQuotes(type!.Boundary).Value??"";
                if(boundary.Length is <1 or >128) throw new WorkbenchError("密钥文件表单分隔符无效");
                return await ReadMultipart<T>(http.Request.Body,boundary,http.RequestAborted);
            }
            if(!http.Request.HasJsonContentType()) throw new WorkbenchError("请提交 JSON 或密钥文件表单");
            var input=await http.Request.ReadFromJsonAsync<T>(http.RequestAborted) ?? throw new WorkbenchError("缺少密钥表单");
            return (input,null);
        }
        catch(Exception error) when(error is JsonException or InvalidDataException or EndOfStreamException)
        {
            throw new WorkbenchError("密钥表单格式无效，单个文件最多 2 MiB");
        }
    }

    // Reading IFormFile would use framework disk buffering for larger parts. Keep both sections bounded and in memory.
    private static async Task<(T Input,SecretFileUpload? File)> ReadMultipart<T>(Stream body,string boundary,CancellationToken ct) where T:class
    {
        var reader=new MultipartReader(boundary,body) {HeadersCountLimit=8,HeadersLengthLimit=8192};
        T? input=null;
        SecretFileUpload? file=null;
        try
        {
            while(await reader.ReadNextSectionAsync(ct) is { } part)
            {
                if(!ContentDispositionHeaderValue.TryParse(part.ContentDisposition,out var disposition) ||
                    !disposition.DispositionType.Equals("form-data",StringComparison.OrdinalIgnoreCase))
                    throw new WorkbenchError("密钥文件表单格式无效");
                string name=HeaderUtilities.RemoveQuotes(disposition.Name).Value??"";
                var filename=disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName;
                if(name=="metadata" && input==null && !filename.HasValue)
                {
                    byte[] buffer=new byte[MetadataLimit+1];
                    try
                    {
                        int length=await part.Body.ReadAtLeastAsync(buffer,buffer.Length,false,ct);
                        if(length>MetadataLimit) throw new WorkbenchError("密钥表单元数据过长");
                        input=JsonSerializer.Deserialize<T>(buffer.AsSpan(0,length),Json) ?? throw new WorkbenchError("缺少密钥表单");
                    }
                    finally { CryptographicOperations.ZeroMemory(buffer); }
                }
                else if(name=="file" && file==null && filename.HasValue)
                {
                    string contentType=MediaTypeHeaderValue.TryParse(part.ContentType,out var mime) && mime.MediaType.Length<=128
                        ? mime.MediaType.Value! : "application/octet-stream";
                    file=await ReadFile(part.Body,HeaderUtilities.RemoveQuotes(filename).Value??"",contentType,ct);
                }
                else throw new WorkbenchError("密钥表单仅接受一份元数据和一个文件");
            }
            if(input==null || file==null) throw new WorkbenchError("请选择密钥文件并提交表单");
            return (input,file);
        }
        catch
        {
            file?.Dispose();
            throw;
        }
    }

    private static async Task<SecretFileUpload> ReadFile(Stream stream,string name,string contentType,CancellationToken ct)
    {
        byte[] buffer=new byte[SecretReference.FileLimit+1];
        try
        {
            int length=await stream.ReadAtLeastAsync(buffer,buffer.Length,false,ct);
            if(length is <1 or >SecretReference.FileLimit) throw new WorkbenchError("密钥文件需非空且不超过 2 MiB");
            return new(name,contentType,buffer,length);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(buffer);
            throw;
        }
    }
}
