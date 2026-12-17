using System.Security.Cryptography;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Shared;
using Microsoft.AspNetCore.DataProtection;

namespace FF.AgentCollaboration.Application;

internal readonly record struct SecretPage(Guid Id,string Device);
internal sealed record SecretChange(string? Window=null,string? Mcp=null,string? Alias=null,string? Project=null);
internal sealed record SecretFileUpload(string Name,string ContentType,byte[] Buffer,int Length) : IDisposable
{
    public void Dispose() => CryptographicOperations.ZeroMemory(Buffer);
}

internal sealed class SecretVault(WorkbenchStartup startup,WorkbenchEvents events,IDataProtectionProvider protection)
{
    private readonly IDataProtector protector=protection.CreateProtector("FF.AgentCollaboration.SecretVault.Text.v1");
    private readonly IDataProtector fileProtector=protection.CreateProtector("FF.AgentCollaboration.SecretVault.File.v1");
    // Revocation and process creation share this gate so a late launcher cannot outlive a revoked binding.
    internal object LaunchGate { get; } = new();
    internal event Action<SecretChange>? Changed;

    internal void RequirePage(SecretPage? page)
    {
        if(page is not { } view || !events.ActivePage(view.Id,view.Device))
            throw new WorkbenchError("请从当前工作台页面管理密钥",WorkbenchFailure.Forbidden);
    }

    internal object Catalog(SecretPage? page)
    {
        RequirePage(page);
        lock(LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            var secrets=db.Secrets();
            // 明文值只在页面目录单独投影，元数据同时用于 Agent、插件和卡片，不能带值。
            var plainValues=new Dictionary<string,string>();
            if(secrets.Any(s=>s.Plain))
            {
                var ciphertexts=db.PlainVariableCiphertexts();
                foreach(var item in secrets.Where(s=>s.Plain && s.Kind=="text"))
                    if(ciphertexts.TryGetValue(item.Id,out var bytes))
                        plainValues.Add(item.Id,ReadValue(item,bytes,null));
            }
            RequirePage(page);
            return new {secrets,plainValues,projects=db.ProjectList().Paths};
        }
    }

    internal object Reveal(SecretPage? page,PrivacyLock privacy,string id,string? code,string? revision)
    {
        RequirePage(page);
        privacy.RequireCode(code);
        lock(LaunchGate)
        {
            RequirePage(page);
            using var db=new WorkbenchStore(startup.Root);
            var secret=db.Secrets().SingleOrDefault(s=>s.Id==id) ?? throw new WorkbenchError("密钥已删除",WorkbenchFailure.NotFound);
            if(secret.Kind!="text" || secret.Plain) throw new WorkbenchError("只能临时查看加密文本密钥");
            if(revision!=null && secret.Revision!=revision) throw new WorkbenchError("密钥已变更，请刷新后重试",WorkbenchFailure.Conflict);
            return new {value=ReadValue(secret,db.SecretCiphertext(secret.Id),null)};
        }
    }

    internal SecretMetadata Create(SecretPage? page,SecretWrite input,SecretFileUpload? file=null)
    {
        lock(LaunchGate)
        {
            RequirePage(page);
            using var db=new WorkbenchStore(startup.Root);
            var secret=Create(db,input.Name,input.Scope,input.ProjectPath,input.Description,input.Value,
                SecretReference.Kind(input.Kind??(file==null?"text":"file")),file,input.Plain==true);
            Notify(secret);
            return secret;
        }
    }

    internal SecretMetadata Update(SecretPage? page,string id,SecretWrite input,SecretFileUpload? file=null)
    {
        lock(LaunchGate)
        {
            RequirePage(page);
            using var db=new WorkbenchStore(startup.Root);
            var prior=db.Secrets().SingleOrDefault(s=>s.Id==id) ?? throw new WorkbenchError("密钥已删除",WorkbenchFailure.NotFound);
            if(input.Kind!=null && SecretReference.Kind(input.Kind)!=prior.Kind || input.Plain!=null && input.Plain!=prior.Plain)
                throw new WorkbenchError("密钥类型不能修改");
            var next=prior with {Description=Description(input.Description),Revision=Revision()};
            var ciphertext=ProtectValue(ref next,input.Value,file,required:false);
            db.UpdateSecret(next,WorkbenchInput.Id(input.Revision!),ciphertext);
            if(ciphertext!=null) Notify(next);
            return next;
        }
    }

    internal void Delete(SecretPage? page,string id,string revision)
    {
        lock(LaunchGate)
        {
            RequirePage(page);
            using var db=new WorkbenchStore(startup.Root);
            var secret=db.Secrets().SingleOrDefault(s=>s.Id==id) ?? throw new WorkbenchError("密钥已删除",WorkbenchFailure.NotFound);
            db.DeleteSecret(id,revision);
            Notify(secret);
        }
    }

    internal SecretPermissions SetPermissions(SecretPage? page,string id,SecretPermissions permissions)
    {
        lock(LaunchGate)
        {
            RequirePage(page);
            using var db=new WorkbenchStore(startup.Root);
            var window=db.Window(id);
            CheckWindow(db,window);
            db.SaveSecretPermissions(id,permissions);
            if(window.AllowSecretAccess && !permissions.AllowSecretAccess) Changed?.Invoke(new(Window:id));
            if(window.AllowSecretAccess!=permissions.AllowSecretAccess) MarkNativeMcpChange(db,window);
            events.Changed();
            return permissions;
        }
    }

    internal static void MarkNativeMcpChange(WorkbenchStore db,AgentWindow window)
    {
        if(db.ManagedMcps().Any(mcp=>mcp.UsesVault && mcp.Applies(window.Engine,window.Project)))
            db.MarkSecretMcpChange(window.Id);
    }

    internal List<ManagedMcp> SaveMcps(SecretPage? page,ManagedMcp[] inputs,string? id=null)
    {
        lock(LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            bool secretMcp=id!=null && db.ManagedMcps().Any(m=>m.Id==id && m.UsesVault);
            if(secretMcp || inputs.Any(m=>m?.UsesVault==true)) RequirePage(page);
            var saved=db.SaveMcps(inputs,id);
            if(secretMcp) Changed?.Invoke(new(Mcp:id));
            return saved;
        }
    }

    internal void DeleteMcp(SecretPage? page,string id,string revision)
    {
        lock(LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            bool secretMcp=db.ManagedMcps().Any(m=>m.Id==id && m.UsesVault);
            if(secretMcp) RequirePage(page);
            db.DeleteMcp(id,revision);
            if(secretMcp) Changed?.Invoke(new(Mcp:id));
        }
    }

    internal UserConfirmation Decide(SecretPage? page,string topic,string id,SecretCardDecision decision,SecretFileUpload? file=null)
    {
        lock(LaunchGate)
        {
            RequirePage(page);
            if(decision.Decision is not ("save" or "reject")) throw new WorkbenchError("请选择保存密钥或拒绝");
            if(decision.Decision=="reject" && file!=null) throw new WorkbenchError("拒绝时无需上传密钥文件");
            using var db=new WorkbenchStore(startup.Root);
            var result=db.CompleteSecretCard(topic,id,decision.Decision=="reject" ? null : card=>{
                if(card.Requester==UserConfirmation.PluginRequester) db.RegisteredProject(card.Project);
                else
                {
                    var window=db.Window(card.Requester);
                    if(window.TopicId!=card.Topic || !ProjectFolders.Same(db.LogicalProject(window.Project),card.Project))
                        throw new WorkbenchError("密钥申请所属项目已变化",WorkbenchFailure.Forbidden);
                    if(card.Request.PluginId is { } pluginId)
                        PluginService.MissingSecretTarget(db,window,pluginId,card.Request.TargetWindowId,
                            card.Request.SecretName!,SecretReference.Kind(card.Request.SecretKind));
                    else RequireAgent(db,window,manage:true);
                }
                return Create(db,card.Request.SecretName,card.Request.SecretScope,card.Project,null,decision.Value,
                    SecretReference.Kind(card.Request.SecretKind),file);
            });
            if(result.Result?.Secret is { } secret) Notify(secret);
            events.Changed();
            return result;
        }
    }

    internal static UserConfirmationRequest SecretCard(WorkbenchStore db,AgentWindow window,UserConfirmationRequest input)
    {
        if(input.PluginId==null) RequireAgent(db,window,manage:true);
        string name=SecretReference.Name(input.SecretName),scope=Scope(input.SecretScope??"project"),kind=SecretReference.Kind(input.SecretKind);
        string? target=null;
        if(input.PluginId is { } pluginId)
        {
            if(scope!="project") throw new WorkbenchError("插件卡片仅可补充当前项目密钥",WorkbenchFailure.Forbidden);
            target=PluginService.MissingSecretTarget(db,window,pluginId,input.TargetWindowId,name,kind);
        }
        return new("secret_create",WorkbenchInput.Text(input.Title,"标题",120),WorkbenchInput.Text(input.Summary,"用途",2000),
            ConfirmLabel:"保存密钥",RejectLabel:"拒绝",SecretName:name,
            SecretScope:scope,SecretKind:kind,PluginId:input.PluginId,TargetWindowId:target);
    }

    internal static SecretMetadata[] AgentCatalog(WorkbenchStore db,AgentWindow window)
    {
        RequireAgent(db,window);
        string project=db.LogicalProject(window.Project);
        return db.Secrets().Where(s=>s.ProjectPath==null || ProjectFolders.Same(s.ProjectPath,project)).ToArray();
    }

    internal static void RequireAgent(WorkbenchStore db,AgentWindow window,bool manage=false,bool access=false)
    {
        CheckWindow(db,window);
        if(manage ? !window.AllowSecretManage : access ? !window.AllowSecretAccess : !(window.AllowSecretManage || window.AllowSecretAccess))
            throw new WorkbenchError("此 Agent 尚未获准使用这项密钥能力",WorkbenchFailure.Forbidden);
    }

    internal static void CheckWindow(WorkbenchStore db,AgentWindow window)
    {
        if(db.DedicatedReader(window.Id) || db.Topic(window.TopicId).Status!="active")
            throw new WorkbenchError("专用审阅或已归档的 Agent 无法使用密钥",WorkbenchFailure.Forbidden);
    }

    // Select the project's effective name before checking its kind, so a mismatched project entry cannot expose the global value.
    internal static SecretMetadata? Effective(IReadOnlyList<SecretMetadata> secrets,string? project,string alias)
    {
        var matches=secrets.Where(s=>s.Name.Equals(alias,StringComparison.OrdinalIgnoreCase));
        return matches.FirstOrDefault(s=>ProjectFolders.Same(s.ProjectPath,project)) ?? matches.FirstOrDefault(s=>s.ProjectPath==null);
    }

    internal string Resolve(WorkbenchStore db,string project,SecretBinding binding,Func<string,byte[],string> writeFile)
    {
        var secret=Effective(db.Secrets(),project,binding.Alias)
            ?? throw new WorkbenchError("缺少工具所需的密钥",WorkbenchFailure.NotFound);
        if(secret.Kind!=binding.Kind) throw new WorkbenchError("工具引用与密钥类型不匹配");
        return ReadValue(secret,db.SecretCiphertext(secret.Id),writeFile);
    }

    private string ReadValue(SecretMetadata secret,byte[] ciphertext,Func<string,byte[],string>? writeFile)
    {
        bool file=secret.Kind=="file";
        byte[]? decoded=null;
        try
        {
            decoded=(file?fileProtector:protector).Unprotect(ciphertext);
            if(file)
            {
                if(writeFile==null || secret.FileName==null || decoded.Length<1 || decoded.Length>SecretReference.FileLimit || decoded.Length!=secret.ByteSize)
                    throw new WorkbenchError("文件密钥的元数据无效");
                return writeFile(SecretFileName(secret.FileName),decoded);
            }
            return Encoding.UTF8.GetString(decoded);
        }
        catch(CryptographicException) { throw new WorkbenchError("此工作台无法解密工具所需的密钥"); }
        finally { if(decoded!=null) CryptographicOperations.ZeroMemory(decoded); }
    }

    private SecretMetadata Create(WorkbenchStore db,string? name,string? scope,string? project,string? description,string? value,
        string kind,SecretFileUpload? file,bool plain=false)
    {
        if(plain && kind!="text") throw new WorkbenchError("文件不能设为明文变量");
        string? path=Scope(scope)=="project" ? db.RegisteredProject(project??"") : null;
        var secret=new SecretMetadata(Revision(),SecretReference.Name(name),path,Description(description),Revision(),kind,Plain:plain);
        byte[] ciphertext=ProtectValue(ref secret,value,file,required:true)!;
        db.AddSecret(secret,ciphertext);
        return secret;
    }

    private byte[]? ProtectValue(ref SecretMetadata secret,string? value,SecretFileUpload? file,bool required)
    {
        if(secret.Kind=="text")
        {
            if(file!=null) throw new WorkbenchError("文本密钥不能上传文件");
            return !required && string.IsNullOrEmpty(value) ? null : Protect(value);
        }
        if(value!=null) throw new WorkbenchError("文件密钥请通过文件上传");
        if(file==null)
        {
            if(required) throw new WorkbenchError("请选择密钥文件");
            return null;
        }
        if(file.Length is <1 or >SecretReference.FileLimit) throw new WorkbenchError("密钥文件需非空且不超过 2 MiB");
        secret=secret with {FileName=SecretFileName(file.Name),ContentType=file.ContentType,ByteSize=file.Length};
        byte[] bytes=file.Buffer.AsSpan(0,file.Length).ToArray();
        try { return fileProtector.Protect(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string SecretFileName(string name)
    {
        if(name.Length is <1 or >180 || Encoding.UTF8.GetByteCount(name)>255 ||
            name.Any(char.IsControl) || name.IndexOfAny(['/', '\\', ':', '<', '>', '"', '|', '?', '*'])>=0 ||
            char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]) || name[^1]=='.')
            throw new WorkbenchError("密钥文件名无效");
        if(WindowsFileNames.IsDeviceName(name))
            throw new WorkbenchError("密钥文件名不能使用系统保留名称");
        return name;
    }

    private byte[] Protect(string? value)
    {
        if(string.IsNullOrEmpty(value) || value.Length>SecretReference.ValueLimit || value.Contains('\0'))
            throw new WorkbenchError("请输入有效的文本密钥，长度限 1–16384 字符");
        byte[] plaintext=Encoding.UTF8.GetBytes(value);
        try { return protector.Protect(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private void Notify(SecretMetadata secret) => Changed?.Invoke(new(Alias:secret.Name,Project:secret.ProjectPath));
    private static string Revision() => Guid.NewGuid().ToString("N");
    private static string? Description(string? value) => string.IsNullOrWhiteSpace(value) ? null : WorkbenchInput.Text(value,"用途",512);
    private static string Scope(string? scope) => scope is "project" or "global" ? scope : throw new WorkbenchError("请选择全局或项目范围");
}
