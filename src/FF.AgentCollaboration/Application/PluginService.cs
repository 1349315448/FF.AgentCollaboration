using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed partial class PluginService : IDisposable
{
    private sealed record Preview(SecretPage Owner,DateTimeOffset Expiry,byte[] Archive,string Id,string Sha256,string? Revision);
    private readonly WorkbenchStartup startup;
    private readonly WorkbenchEvents events;
    private readonly SecretVault vault;
    private readonly SecretMcpLaunches launches;
    private readonly ILogger<PluginService> log;
    private readonly Dictionary<string,Preview> previews=new(StringComparer.Ordinal);
    private readonly Timer sweep;

    internal PluginService(WorkbenchStartup startup,WorkbenchEvents events,SecretVault vault,SecretMcpLaunches launches,ILogger<PluginService> log)
    {
        this.startup=startup;
        this.events=events;
        this.vault=vault;
        this.launches=launches;
        this.log=log;
        sweep=new(_=>Expire(),null,TimeSpan.FromMinutes(1),TimeSpan.FromMinutes(1));
        vault.Changed+=SecretChanged;
    }

    public void Dispose()
    {
        vault.Changed-=SecretChanged;
        sweep.Dispose();
    }

    private void Expire()
    {
        lock(vault.LaunchGate)
            foreach(var (id,preview) in previews.Where(pair=>pair.Value.Expiry<=DateTimeOffset.UtcNow).ToArray())
                previews.Remove(id);
    }

    internal void ReconcileProjects(string? removed=null)
    {
        lock(vault.LaunchGate)
        {
            if(removed!=null) launches.StopPluginProject(removed);
            foreach(string issue in new ManagedSkills(startup.Root).PublishPlugin())
                log.LogWarning("Plugin skill publication: {Issue}",issue);
        }
    }

    internal object Catalog(SecretPage? page,string? project)
    {
        vault.RequirePage(page);
        using var db=new WorkbenchStore(startup.Root);
        string? current=project==null?db.ProjectList().Current:db.RegisteredProject(project);
        var secrets=db.Secrets();
        return new
        {
            projects=db.ProjectList().Paths,secrets,
            plugins=db.InstalledPlugins().Select(plugin=>View(plugin,secrets,current)).ToArray()
        };
    }

    internal object Stage(SecretPage? page,byte[] archive,string? project)
    {
        vault.RequirePage(page);
        var package=PluginArchive.Inspect(archive);
        string digest=PluginArchive.Digest(archive);
        lock(vault.LaunchGate)
        {
            vault.RequirePage(page);
            using var db=new WorkbenchStore(startup.Root);
            string? current=project==null?db.ProjectList().Current:db.RegisteredProject(project);
            string id=package.Manifest.Id;
            var prior=db.FindPlugin(id);
            string previewId=NewId();
            Expire();
            if(previews.Count>=8) throw new WorkbenchError("插件预览过多，请稍后重试",WorkbenchFailure.Conflict);
            previews.Add(previewId,new(page!.Value,DateTimeOffset.UtcNow.AddMinutes(5),archive,id,digest,prior?.Revision));
            var initial=prior?.Bindings??[DefaultBinding];
            return new
            {
                previewId,sha256=digest,manifest=package.Manifest,skillNames=package.Skills.Select(s=>s.Name).ToArray(),
                upgrade=prior!=null,catalog=View(new(package.Manifest,prior?.Revision??"", "",digest,initial),db.Secrets(),current)
            };
        }
    }

    internal object Install(SecretPage? page,PluginInstall input)
    {
        lock(vault.LaunchGate)
        {
            vault.RequirePage(page);
            string token=WorkbenchInput.Id(input.PreviewId);
            if(!previews.TryGetValue(token,out var preview) || preview.Owner!=page || preview.Expiry<=DateTimeOffset.UtcNow)
                throw new WorkbenchError("插件预览已失效，请重新选择 ZIP",WorkbenchFailure.Conflict);
            using var db=new WorkbenchStore(startup.Root);
            var prior=db.FindPlugin(preview.Id);
            CheckRevision(prior,preview.Revision);
            var package=PluginArchive.Inspect(preview.Archive);
            var plugin=PrepareInstall(db,package,preview.Sha256,prior,input.Binding);
            try
            {
                PluginArchive.Write(startup.Root,plugin,package,preview.Archive);
                db.ChangePlugin(()=>Save(db,plugin,prior,package.Skills));
            }
            catch
            {
                Cleanup(()=>PluginArchive.RemoveSlot(startup.Root,plugin),plugin.Manifest.Id);
                throw;
            }
            previews.Remove(token);
            RetirePreviousInstall(plugin.Manifest.Id,prior);
            return Publish(plugin);
        }
    }

    internal object Configure(SecretPage? page,string id,PluginEdit edit)
    {
        lock(vault.LaunchGate)
        {
            vault.RequirePage(page);
            using var db=new WorkbenchStore(startup.Root);
            var prior=Find(db,id);
            CheckRevision(prior,edit.Revision);
            var binding=ValidateBinding(db,prior.Manifest,edit.Binding);
            var plugin=prior with {Revision=NewId(),Bindings=ReplaceBinding(prior.Bindings,binding)};
            var skills=InstalledSkills(db,id);
            db.ChangePlugin(()=>Save(db,plugin,prior,skills));
            launches.StopPlugin(id,project=>PluginProjection.BindingChanged(prior,plugin,project));
            return Publish(plugin);
        }
    }

    internal byte[] Export(SecretPage? page,string id)
    {
        lock(vault.LaunchGate)
        {
            vault.RequirePage(page);
            using var db=new WorkbenchStore(startup.Root);
            return PluginArchive.Export(startup.Root,Find(db,id));
        }
    }

    internal object Uninstall(SecretPage? page,string id,string revision,bool deleteData)
    {
        lock(vault.LaunchGate)
        {
            vault.RequirePage(page);
            using var db=new WorkbenchStore(startup.Root);
            var plugin=Find(db,id);
            CheckRevision(plugin,revision);
            db.ChangePlugin(()=>Delete(db,plugin,deleteData));
            var issues=RetireUninstalled(id,deleteData);
            events.Changed();
            return new {issues};
        }
    }

    internal object RequestMissing(SecretPage? page,string id,PluginSecretRequest input)
    {
        lock(vault.LaunchGate)
        {
            vault.RequirePage(page);
            using var db=new WorkbenchStore(startup.Root);
            var plugin=Find(db,id);
            CheckRevision(plugin,input.Revision);
            var topic=db.Topic(WorkbenchInput.Id(input.Topic));
            string project=db.RegisteredProject(topic.Project);
            string? scopeProject=input.ProjectPath==null?null:db.RegisteredProject(input.ProjectPath);
            if(scopeProject!=null && !ProjectFolders.Same(scopeProject,project))
                throw new WorkbenchError("请在插件作用域所属小组发起密钥卡片",WorkbenchFailure.Forbidden);
            var binding=plugin.Bindings.SingleOrDefault(b=>ProjectFolders.Same(b.ProjectPath,scopeProject))
                ?? throw new WorkbenchError("请先保存插件配置");
            var requirement=plugin.Manifest.RequiredSecrets!.SingleOrDefault(s=>s.Name==input.Name)
                ?? throw new WorkbenchError("插件未声明此密钥");
            string alias=PluginProjection.Alias(binding,requirement.Name);
            var existing=SecretVault.Effective(db.Secrets(),project,alias);
            if(existing!=null)
                throw new WorkbenchError(existing.Kind==requirement.Kind?"当前项目已有可用密钥":"当前项目同名密钥类型不同，请换绑后再申请",WorkbenchFailure.Conflict);
            var request=new UserConfirmationRequest("secret_create","补充插件密钥 "+alias,
                plugin.Manifest.Name+" · "+(requirement.Description??requirement.Name),
                ConfirmLabel:"保存密钥",RejectLabel:"拒绝",SecretName:alias,SecretScope:binding.Scope,SecretKind:requirement.Kind);
            string confirmationId=db.RequestPluginSecret(topic.Id,request);
            events.Changed();
            return new {confirmationId};
        }
    }

    private void Save(WorkbenchStore db,ManagedPlugin plugin,ManagedPlugin? prior,PluginSkillPackage[] skills)
    {
        bool enabled=plugin.Bindings.Any(b=>b.Enabled);
        var views=skills.Select(s=>(new ManagedSkill(NewId(),s.Name,s.Description,"project",null,[],enabled,NewId(),false,
            plugin.Manifest.Id),s.Files)).ToArray();
        if(views.Any(s=>PlatformSkill.All.Any(reserved=>reserved.Name==s.Item1.Name)))
            throw new WorkbenchError("插件 Skill 与平台内置技能同名",WorkbenchFailure.Conflict);
        db.SavePluginCore(plugin,prior?.Revision,views,Affected(db,prior,plugin));
    }

    private static PluginSkillPackage[] InstalledSkills(WorkbenchStore db,string id) =>
        db.Skills().Where(s=>s.PluginId==id).Select(s=>new PluginSkillPackage(s.Name,s.Description,db.SkillPackage(s.Id))).ToArray();

    private static ManagedPlugin PrepareInstall(WorkbenchStore db,PluginPackage package,string digest,ManagedPlugin? prior,PluginBinding? requested)
    {
        var bindings=(prior?.Bindings??[]).Select(binding=>RetainBindings(binding,package.Manifest)).ToArray();
        if(requested!=null) bindings=ReplaceBinding(bindings,ValidateBinding(db,package.Manifest,requested));
        CheckMcpNames(db,package.Manifest);
        return new(package.Manifest,NewId(),NewId(),digest,bindings);
    }

    private void RetirePreviousInstall(string id,ManagedPlugin? prior)
    {
        launches.StopPlugin(id);
        if(prior!=null) Cleanup(()=>PluginArchive.RemoveSlot(startup.Root,prior),id);
    }

    private void Delete(WorkbenchStore db,ManagedPlugin plugin,bool deleteData)
    {
        string id=plugin.Manifest.Id;
        TopicArchive.CheckPath(PluginArchive.InstallPath(startup.Root,id));
        if(deleteData) TopicArchive.CheckPath(PluginArchive.DataPath(startup.Root,id));
        db.DeletePluginCore(id,plugin.Revision,Affected(db,plugin,null));
    }

    private List<string> RetireUninstalled(string id,bool deleteData)
    {
        launches.StopPlugin(id);
        var issues=new ManagedSkills(startup.Root).PublishPlugin(id);
        if(!Cleanup(()=>PluginArchive.Remove(PluginArchive.InstallPath(startup.Root,id)),id)) issues.Add("安装目录暂未清理");
        if(deleteData && !Cleanup(()=>PluginArchive.Remove(PluginArchive.DataPath(startup.Root,id)),id)) issues.Add("数据目录暂未清理");
        return issues;
    }

    private static string[] Affected(WorkbenchStore db,ManagedPlugin? prior,ManagedPlugin? next) =>
        db.Windows().Where(window=>{
            if(db.DedicatedReader(window.Id)) return false;
            string project=db.LogicalProject(window.Project);
            return PluginProjection.BindingChanged(prior,next,project) && (Affects(prior,window,project) || Affects(next,window,project));
        }).Select(window=>window.Id).ToArray();

    private static bool Affects(ManagedPlugin? plugin,AgentWindow window,string project) =>
        plugin?.Manifest.Mcps?.Length>0 &&
        PluginProjection.Allows(PluginProjection.Binding(plugin,project),window);

    private void SecretChanged(SecretChange change)
    {
        if(change.Alias==null) return;
        using var db=new WorkbenchStore(startup.Root);
        var plugins=db.InstalledPlugins().Where(plugin=>plugin.Manifest.Mcps!.Length>0).ToArray();
        foreach(var window in db.Windows())
        {
            string project=db.LogicalProject(window.Project);
            if(db.DedicatedReader(window.Id) || change.Project!=null && !ProjectFolders.Same(change.Project,project)) continue;
            if(plugins.Any(plugin=>PluginProjection.Binding(plugin,project) is { } binding && PluginProjection.Allows(binding,window) &&
                plugin.Manifest.RequiredSecrets!.Any(item=>PluginProjection.Alias(binding,item.Name).Equals(change.Alias,StringComparison.OrdinalIgnoreCase))))
                db.MarkSecretMcpChange(window.Id);
        }
    }

    private object Publish(ManagedPlugin plugin)
    {
        var issues=new ManagedSkills(startup.Root).PublishPlugin(plugin.Manifest.Id);
        using var db=new WorkbenchStore(startup.Root);
        events.Changed();
        return new {plugin=View(plugin,db.Secrets(),db.ProjectList().Current),issues};
    }

    private bool Cleanup(Action remove,string id)
    {
        try {remove();return true;}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or WorkbenchError)
        { log.LogWarning("Plugin {PluginId} cleanup failed: {ErrorType}",id,error.GetType().Name);return false; }
    }

    private static object View(ManagedPlugin plugin,List<SecretMetadata> secrets,string? project) => new
    {
        manifest=plugin.Manifest,plugin.Revision,plugin.Sha256,
        bindings=plugin.Bindings.Select(binding=>new
        {
            binding,status=PluginProjection.Status(plugin.Manifest,binding,secrets,binding.ProjectPath??project)
        }).ToArray()
    };

    private static PluginBinding ValidateBinding(WorkbenchStore db,PluginManifest manifest,PluginBinding binding)
    {
        if(binding==null || binding.Scope is not ("global" or "project") || binding.Secrets==null || binding.Environment==null)
            throw new WorkbenchError("插件配置缺少作用域或绑定");
        string? project=binding.Scope=="project"?db.RegisteredProject(binding.ProjectPath??""):null;
        if(binding.Secrets.Count>32 || binding.Secrets.Any(p=>
            !manifest.RequiredSecrets!.Any(item=>item.Name==p.Key) || SecretReference.Name(p.Value)!=p.Value) ||
            binding.Environment.Count>32 || binding.Environment.Any(p=>!manifest.RequiredEnv!.Any(item=>item.Name==p.Key) ||
                p.Value==null || !PluginManifest.LiteralValue(p.Value)))
            throw new WorkbenchError("插件绑定含未声明项或无效值");
        if(binding.AllowedWindows?.Length>256) throw new WorkbenchError("插件窗口授权超过上限");
        var allowed=binding.AllowedWindows?.Select(WorkbenchInput.Id).Distinct().ToArray();
        foreach(string id in allowed??[])
        {
            var window=db.Window(id);
            SecretVault.CheckWindow(db,window);
            if(project!=null && !ProjectFolders.Same(db.LogicalProject(window.Project),project))
                throw new WorkbenchError("不能授权作用域之外的窗口",WorkbenchFailure.Forbidden);
        }
        return binding with {ProjectPath=project,AllowedWindows=allowed,McpRevision=NewId()};
    }

    private static PluginBinding RetainBindings(PluginBinding binding,PluginManifest next) => binding with
    {
        Secrets=binding.Secrets.Where(p=>next.RequiredSecrets!.Any(s=>s.Name==p.Key)).ToDictionary(),
        Environment=binding.Environment.Where(p=>next.RequiredEnv!.Any(e=>e.Name==p.Key)).ToDictionary()
    };

    private static PluginBinding[] ReplaceBinding(PluginBinding[] all,PluginBinding binding) =>
        [..all.Where(b=>!ProjectFolders.Same(b.ProjectPath,binding.ProjectPath)),binding];

    private static void CheckMcpNames(WorkbenchStore db,PluginManifest manifest)
    {
        var names=db.ManagedMcps().Select(m=>m.Name).Concat(db.InstalledPlugins().Where(p=>p.Manifest.Id!=manifest.Id)
            .SelectMany(p=>p.Manifest.Mcps!.Select(m=>m.Name))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(manifest.Mcps!.Any(m=>names.Contains(m.Name))) throw new WorkbenchError("插件 MCP 与已安装工具同名",WorkbenchFailure.Conflict);
    }

    private static ManagedPlugin Find(WorkbenchStore db,string id) => db.FindPlugin(PluginManifest.ValidateId(id))
        ?? throw new WorkbenchError("插件已卸载",WorkbenchFailure.NotFound);

    private static void CheckRevision(ManagedPlugin? plugin,string? revision)
    {
        if(plugin?.Revision!=revision) throw new WorkbenchError("插件已变更，请重新加载或预览",WorkbenchFailure.Conflict);
    }

    private static PluginBinding DefaultBinding => new("global",null,false,[],[],[]);
    private static string NewId() => Guid.NewGuid().ToString("N");
}
