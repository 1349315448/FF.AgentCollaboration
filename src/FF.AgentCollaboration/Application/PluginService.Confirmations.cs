using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed partial class PluginService
{
    private sealed record FrozenInstall(PluginPackage Package,byte[] Archive);
    private sealed record CardChange(ManagedPlugin? Before,ManagedPlugin? After,UserConfirmationResult Result,
        FrozenInstall? Install=null,AgentWindow? Target=null,bool GrantSecret=false,bool DeleteData=false);

    internal static object AgentCatalog(WorkbenchStore db,AgentWindow caller)
    {
        SecretVault.CheckWindow(db,caller);
        string project=db.RegisteredProject(db.LogicalProject(caller.Project));
        var skills=db.Skills().ToLookup(skill=>skill.PluginId,skill=>skill.Name);
        var secrets=db.Secrets();
        return db.InstalledPlugins().Select(plugin=>{
            var manifest=plugin.Manifest;
            var binding=PluginProjection.Binding(plugin,project)??DefaultBinding;
            var status=PluginProjection.Status(manifest,binding,secrets,project);
            bool authorized=PluginProjection.Allows(binding,caller);
            return new
            {
                manifest.Id,manifest.Name,manifest.Version,manifest.Description,
                skills=skills[manifest.Id].ToArray(),
                mcps=manifest.Mcps!.Select(mcp=>mcp.Name).ToArray(),
                manifest.RequiredSecrets,
                requiredEnv=manifest.RequiredEnv!.Select(item=>new {item.Name,item.Description}).ToArray(),
                projectEnabled=binding.Enabled,windowAuthorized=authorized,
                ready=authorized && status.Ready && (!NeedsSecretAccess(manifest) || caller.AllowSecretAccess),
                missingSecrets=MissingAliases(status,binding),status.MissingEnv
            };
        }).ToArray();
    }

    internal static string MissingSecretTarget(WorkbenchStore db,AgentWindow caller,string id,string? targetId,string name,string kind)
    {
        SecretVault.CheckWindow(db,caller);
        string project=db.RegisteredProject(db.LogicalProject(caller.Project));
        var target=Target(db,caller.TopicId,project,targetId??caller.Id);
        var plugin=Find(db,id);
        var binding=PluginProjection.Binding(plugin,project);
        if(!target.AllowSecretAccess || binding==null || !PluginProjection.Allows(binding,target) ||
            !plugin.Manifest.RequiredSecrets!.Any(item=>item.Kind==kind &&
                PluginProjection.Alias(binding,item.Name).Equals(name,StringComparison.OrdinalIgnoreCase)))
            throw new WorkbenchError("此项密钥未绑定到已授权的插件窗口",WorkbenchFailure.Forbidden);
        if(SecretVault.Effective(db.Secrets(),project,name) is { } existing)
            throw new WorkbenchError(existing.Kind==kind?"当前项目已有该密钥":"同名密钥类型不同，请更换绑定",WorkbenchFailure.Conflict);
        return target.Id;
    }

    internal static UserConfirmationRequest Card(WorkbenchStore db,AgentWindow caller,UserConfirmationRequest request,string id)
    {
        var topic=db.Topic(caller.TopicId);
        if(topic.Status!="active") throw new WorkbenchError("请在活动小组申请管理插件",WorkbenchFailure.Conflict);
        string project=db.RegisteredProject(topic.Project);
        string summary=WorkbenchInput.Text(request.Summary,"申请说明",2000);
        if(request.Kind=="plugin_install")
        {
            var archive=PluginArchive.ReadFile(InstallSource(db,caller,topic,project,request.PluginPath));
            var package=PluginArchive.Inspect(archive);
            var manifest=package.Manifest;
            var previous=db.FindPlugin(manifest.Id);
            string digest=PluginArchive.Digest(archive);
            db.StagePluginConfirmation(id,archive);
            var commands=manifest.Mcps!.Select(mcp=>new PluginCommandPreview(mcp.Name,mcp.Command!,mcp.Args)).ToArray();
            return new(request.Kind,"安装插件",summary,ConfirmLabel:"确认安装",RejectLabel:"拒绝",
                Fields:[new("插件",$"{manifest.Name} · {manifest.Version}"),
                    new("操作",previous==null?"安装到平台":$"覆盖 {previous.Manifest.Version}，保留配置和数据"),
                    new("SHA-256",digest,true),new("Skills",Names(package.Skills.Select(skill=>skill.Name))),
                    new("所需密钥",manifest.Profiles is {} schema ? Names(schema.Fields.Where(f=>f.Type=="secret").Select(f=>f.Label+"（每套配置）")) :Names(manifest.RequiredSecrets!.Select(item=>item.Name))),
                    new("环境项",Names(manifest.RequiredEnv!.Select(item=>item.Name)))],
                Plugin:new(manifest.Id,previous?.Revision,digest,commands));
        }

        var plugin=Find(db,request.PluginId!);
        var snapshot=new PluginConfirmation(plugin.Manifest.Id,plugin.Revision);
        var fields=new List<ConfirmationField>{new("插件",$"{plugin.Manifest.Name} · {plugin.Manifest.Version}")};
        if(request.Kind=="plugin_uninstall")
        {
            int projects=plugin.Bindings.Count(binding=>binding.ProjectPath!=null && binding.Enabled);
            bool global=plugin.Bindings.Any(binding=>binding.Scope=="global" && binding.Enabled);
            fields.Add(new("启用范围",global ? $"全局启用 · {projects} 个项目单独启用" : $"{projects} 个项目启用"));
            fields.Add(new("插件数据",request.DeleteData==true?"同时删除插件数据目录":"保留插件数据目录"));
            return new(request.Kind,"卸载插件",summary,ConfirmLabel:"确认卸载",RejectLabel:"拒绝",
                Fields:fields.ToArray(),DeleteData:request.DeleteData==true,Plugin:snapshot);
        }

        var target=Target(db,topic.Id,project,request.TargetWindowId??caller.Id);
        var configured=GrantBinding(db,plugin,project,target.Id);
        var readiness=PluginProjection.Status(plugin.Manifest,configured,db.Secrets(),project);
        fields.Add(new("作用范围",project));
        fields.Add(new("授权窗口","@"+target.Name));
        fields.Add(new("授权范围",configured.AllowedWindows==null?"保留项目内所有窗口可用":"增加目标窗口并保留已有授权"));
        if(NeedsSecretAccess(plugin.Manifest)) fields.Add(new("密钥权限","同时授予该窗口的密钥访问（盲用）权限"));
        return new(request.Kind,"授权使用插件",summary,ConfirmLabel:"同意授权",RejectLabel:"拒绝",
            Fields:fields.ToArray(),TargetWindowId:target.Id,Plugin:snapshot with
            {MissingSecrets=MissingAliases(readiness,configured),MissingEnv=readiness.MissingEnv});
    }

    internal UserConfirmation DecideCard(WorkbenchStore db,SecretPage? page,string topic,string id,UserConfirmationDecision decision)
    {
        lock(vault.LaunchGate)
        {
            CardChange? change=null;
            UserConfirmation card;
            try
            {
                card=db.CompletePluginCard(topic,id,decision,confirm=>{
                    change=PlanCardChange(db,confirm);
                    ApplyCardChange(db,change);
                    return change.Result;
                },()=>UserConfirmations.RequireActivePage(events,page));
            }
            catch
            {
                if(change is {Install:not null,After:{ } slot})
                    Cleanup(()=>PluginArchive.RemoveSlot(startup.Root,slot),slot.Manifest.Id);
                throw;
            }

            if(change!=null) PublishCardChange(change);
            events.Changed();
            return card;
        }
    }

    private static CardChange PlanCardChange(WorkbenchStore db,UserConfirmation card)
    {
        string project=db.RegisteredProject(db.Topic(card.Topic).Project);
        _=Target(db,card.Topic,project,card.Requester);
        var request=card.Request;
        var frozen=request.Plugin!;
        var prior=db.FindPlugin(frozen.Id);
        CheckRevision(prior,frozen.Revision);
        if(request.Kind=="plugin_install")
        {
            byte[] archive=db.PluginConfirmationArchive(card.Id);
            if(PluginArchive.Digest(archive)!=frozen.Sha256)
                throw new WorkbenchError("插件安装快照的 SHA-256 不一致，请重新发起申请",WorkbenchFailure.Conflict);
            var package=PluginArchive.Inspect(archive);
            var installed=PrepareInstall(db,package,frozen.Sha256!,prior,null);
            return new(prior,installed,new("插件已安装到平台",Plugin:Metadata(installed)),new(package,archive));
        }
        if(prior==null) throw new WorkbenchError("插件已卸载",WorkbenchFailure.NotFound);
        if(request.Kind=="plugin_uninstall")
        {
            bool deleteData=request.DeleteData==true;
            return new(prior,null,new("插件已卸载",Plugin:Metadata(prior) with {DeleteData=deleteData}),DeleteData:deleteData);
        }

        var target=Target(db,card.Topic,project,request.TargetWindowId!);
        var binding=GrantBinding(db,prior,project,target.Id);
        var plugin=prior with {Revision=NewId(),Bindings=ReplaceBinding(prior.Bindings,binding)};
        var readiness=PluginProjection.Status(prior.Manifest,binding,db.Secrets(),project);
        var result=Metadata(plugin) with { TargetWindowId=target.Id,Ready=readiness.Ready,
            MissingSecrets=MissingAliases(readiness,binding),MissingEnv=readiness.MissingEnv };
        return new(prior,plugin,new(readiness.Ready?"插件已授权":"插件已授权，待补全配置",Plugin:result),
            Target:target,GrantSecret:NeedsSecretAccess(prior.Manifest));
    }

    private void ApplyCardChange(WorkbenchStore db,CardChange change)
    {
        if(change.After==null)
        {
            Delete(db,change.Before!,change.DeleteData);
            return;
        }
        var plugin=change.After;
        if(change.Install is { } install)
        {
            PluginArchive.Write(startup.Root,plugin,install.Package,install.Archive);
            Save(db,plugin,change.Before,install.Package.Skills);
            return;
        }
        var skills=InstalledSkills(db,plugin.Manifest.Id);
        Save(db,plugin,change.Before,skills);
        var target=change.Target!;
        if(change.GrantSecret && !target.AllowSecretAccess)
        {
            db.SaveSecretPermissions(target.Id,new(target.AllowSecretManage,true));
            SecretVault.MarkNativeMcpChange(db,target);
        }
    }

    private void PublishCardChange(CardChange change)
    {
        string id=(change.After??change.Before)!.Manifest.Id;
        List<string> issues;
        if(change.After==null) issues=RetireUninstalled(id,change.DeleteData);
        else
        {
            if(change.Install!=null) RetirePreviousInstall(id,change.Before);
            else launches.StopPlugin(id,project=>PluginProjection.BindingChanged(change.Before,change.After,project));
            issues=new ManagedSkills(startup.Root).PublishPlugin(id);
        }
        foreach(string issue in issues) log.LogWarning("Plugin {PluginId} confirmation: {Issue}",id,issue);
    }

    private static PluginBinding GrantBinding(WorkbenchStore db,ManagedPlugin plugin,string project,string target)
    {
        var current=PluginProjection.Binding(plugin,project)??DefaultBinding;
        string[]? allowed=current.AllowedWindows;
        if(current.ProjectPath==null)
        {
            if(!current.Enabled) allowed=[];
            else if(allowed!=null)
            {
                var local=db.Windows().Where(window=>ProjectFolders.Same(db.LogicalProject(window.Project),project))
                    .Select(window=>window.Id).ToHashSet();
                allowed=allowed.Where(local.Contains).ToArray();
            }
        }
        if(allowed!=null && !allowed.Contains(target)) allowed=[..allowed,target];
        if(allowed?.Length>256) throw new WorkbenchError("插件窗口授权超过上限");
        return current with {Scope="project",ProjectPath=project,Enabled=true,AllowedWindows=allowed,
            McpRevision=current.McpRevision??NewId()};
    }

    private static AgentWindow Target(WorkbenchStore db,string topic,string project,string reference)
    {
        var target=db.Window(WorkbenchInput.Id(reference));
        if(target.TopicId!=topic || !ProjectFolders.Same(db.LogicalProject(target.Project),project))
            throw new WorkbenchError("插件授权仅限当前项目中的本组窗口",WorkbenchFailure.Forbidden);
        SecretVault.CheckWindow(db,target);
        return target;
    }

    private static string InstallSource(WorkbenchStore db,AgentWindow caller,WorkbenchTopic topic,string project,string? input)
    {
        string path;
        try { path=Path.GetFullPath(WorkbenchInput.Text(input,"插件 ZIP 路径",4096),caller.Project); }
        catch(ArgumentException) { throw new WorkbenchError("插件 ZIP 路径格式不正确"); }
        if(!Path.GetExtension(path).Equals(".zip",StringComparison.OrdinalIgnoreCase) ||
            (OperatingSystem.IsWindows() && path.AsSpan(Path.GetPathRoot(path)!.Length).Contains(':')))
            throw new WorkbenchError("请选择普通的 .zip 插件包");
        if(Within(project,path) || Within(caller.Project,path) || Within(topic.Folder,path) || db.IsPluginAttachment(caller,path))
            return path;
        throw new WorkbenchError("插件 ZIP 必须来自当前项目或本组归档及附件",WorkbenchFailure.Forbidden);
    }

    private static bool Within(string? root,string path)
    {
        if(root==null) return false;
        var relative=Path.GetRelativePath(root,path);
        return !Path.IsPathRooted(relative) && relative.Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)[0] is not ("." or "..");
    }

    private static bool NeedsSecretAccess(PluginManifest manifest) => manifest.Profiles?.UsesVault==true || manifest.Mcps!.Any(mcp=>mcp.UsesVault);
    private static string[] MissingAliases(PluginReadiness status,PluginBinding binding) =>
        status.MissingSecrets.Select(name=>PluginProjection.Alias(binding,name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static string Names(IEnumerable<string> names) => string.Join("、",names) is {Length:>0} label ? label : "无";
    private static PluginConfirmationResult Metadata(ManagedPlugin plugin) =>
        new(plugin.Manifest.Id,plugin.Manifest.Name,plugin.Manifest.Version);
}
