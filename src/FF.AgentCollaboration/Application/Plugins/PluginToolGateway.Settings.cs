using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed partial class PluginToolGateway
{
    internal sealed record ToolChoice(string Server,string Tool,bool Allow,string[]? Windows=null);
    internal sealed record SettingsInput(string Project,string Profile="",string? Version=null,bool? Enabled=null,ToolChoice[]? Changes=null);
    private sealed record Discovery(string Window,string Profile,string Revision);
    private sealed record Audience(string Project,ManagedPlugin Plugin,Context[] Windows,string Version,bool Enabled);
    private sealed record ToolName(string Server,string Tool);
    private sealed record Preview(string Version,Dictionary<ToolName,string> Names,DateTimeOffset Until);
    private readonly Dictionary<string,Preview> previews=new();

    private static WorkbenchError Changed() => new("操作授权或配置已变化，请重新加载",WorkbenchFailure.Conflict);

    private static ManagedMcp ForProfile(WorkbenchStore db,Context context,string server,string profile)
    {
        if(context.Plugin.Manifest.Profiles is not {} schema)
            return profile=="" ? Server(db,context,server) : throw Changed();
        return Server(db,context,server,new(context.Plugin.Manifest.Id,server,"",new JsonObject{[schema.Argument]=profile}));
    }

    private static void SaveGrant(WorkbenchStore db,Context context,ManagedMcp server,string tool) =>
        db.RememberTool(context.Project,context.Window.Id,context.Plugin.Manifest.Id,
            context.Plugin.Manifest.Profiles==null?"":server.Env[PluginProfiles.AliasVariable]!,
            server.Name,tool,Scope(context,server,tool));

    private static Audience Targets(WorkbenchStore db,string id,SettingsInput input)
    {
        string project=db.RegisteredProject(db.LogicalProject(input.Project));
        var plugin=db.FindPlugin(id)??throw Changed();
        var binding=PluginProjection.Binding(plugin,project);
        if(binding?.Enabled!=true) throw new WorkbenchError("请先在该项目启用插件");
        if(!PluginProjection.Status(plugin.Manifest,binding,db.Secrets(),project).Ready)
            throw new WorkbenchError("请先补全插件变量与密钥");
        var windows=new List<Context>();
        foreach(var window in db.Windows().Where(w=>PluginProjection.Allows(binding,w) &&
            ProjectFolders.Same(db.LogicalProject(w.Project),project)))
        {
            if(plugin.Manifest.Profiles!=null && !(binding.Profiles??[]).Any(p=>p.Alias==input.Profile && p.AllowedWindows.Contains(window.Id)))
                continue;
            try { windows.Add(Resolve(db,window,id)); }
            catch(WorkbenchError e) when(e.Failure==WorkbenchFailure.Forbidden) { continue; }
        }
        if(windows.Count==0) throw new WorkbenchError("没有可用窗口，请检查配置、窗口授权及变量使用权限");
        bool enabled=db.OperationsEnabled(project,id);
        var version=WorkbenchStore.Hash(JsonSerializer.Serialize(new {project,id,input.Profile,enabled,
            scopes=windows.Select(c=>new {c.Window.Id,c.Window.Name,servers=plugin.Manifest.Mcps!.Select(m=>
                Revision(c,ForProfile(db,c,m.Name,input.Profile),true))}),
            grants=db.ToolGrants().Concat(db.TargetGrants()).Where(g=>g.Project==project && g.PluginId==id).Select(g=>g.Id)}));
        return new(project,plugin,windows.ToArray(),version,enabled);
    }

    internal async Task<object> Discover(SecretPage? page,string id,SettingsInput input,CancellationToken ct)
    {
        vault.RequirePage(page);
        Audience audience;
        var requests=new Dictionary<string,Discovery>();
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            audience=Targets(db,id,input);
            var first=audience.Windows[0];
            foreach(var m in audience.Plugin.Manifest.Mcps!)
                requests.Add(m.Name,new(first.Window.Id,input.Profile,Revision(first,ForProfile(db,first,m.Name,input.Profile),true)));
        }
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var names=new Dictionary<ToolName,string>();
        foreach(var (name,request) in requests)
        {
            var result=await Invoke("",id,name,null,null,deadline.Token,request);
            foreach(var item in result["tools"]!.AsArray())
            {
                string tool=(string)item!["name"]!;
                if(PlanPlugin(audience.Plugin) && tool is ReleaseInputs.Tool or CleanupTool) continue;
                if(tool!=audience.Plugin.Manifest.Profiles?.ListTool) {
                    var key=new ToolName(name,tool);
                    if(!string.IsNullOrEmpty(names.GetValueOrDefault(key))) continue;
                    string text=item["description"] is JsonValue value && value.TryGetValue<string>(out var raw)
                        ? raw.Trim() : "";
                    names[key]=text.Length>512 ? text[..(char.IsHighSurrogate(text[510])?510:511)]+"…" : text;
                }
            }
        }
        vault.RequirePage(page);
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            if(Targets(db,id,input).Version!=audience.Version) throw Changed();
            var grants=db.ToolGrants().ToDictionary(g=>g.ScopeHash);
            var scopes=requests.Keys.ToDictionary(server=>server,server=>audience.Windows.Select(c=>
                (c.Window.Id,Revision:Revision(c,ForProfile(db,c,server,input.Profile),true))).ToArray());
            var tools=names.Keys.Select(n=>new {n.Server,n.Tool,description=names[n],selected=scopes[n.Server].Where(c=>
                grants.ContainsKey(ScopeKey(c.Id,id,n.Server,n.Tool,c.Revision))).Select(c=>c.Id).ToArray()}).ToArray();
            db.ChangePlugin(()=>{
                foreach(var tool in tools)
                    foreach(var scope in scopes[tool.Server].Where(s=>tool.selected.Contains(s.Id)))
                        db.SaveToolDescription(ScopeKey(scope.Id,id,tool.Server,tool.Tool,scope.Revision),tool.description);
            });
            string version=Guid.NewGuid().ToString("N");
            var now=DateTimeOffset.UtcNow;
            foreach(var key in previews.Where(p=>p.Value.Until<=now).Select(p=>p.Key).ToArray()) previews.Remove(key);
            if(previews.Count>=64) previews.Remove(previews.Keys.First());
            previews.Add(version,new(audience.Version,names,now.AddMinutes(10)));
            return new {version,audience.Enabled,windows=audience.Windows.Select(c=>new {c.Window.Id,c.Window.Name}).ToArray(),tools};
        }
    }

    internal void SaveOperations(SecretPage? page,string id,SettingsInput input)
    {
        vault.RequirePage(page);
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            if(input.Version==null || !previews.Remove(input.Version,out var preview) || preview.Until<=DateTimeOffset.UtcNow)
                throw Changed();
            db.ChangePlugin(()=>{
                var audience=Targets(db,id,input);
                if(audience.Version!=preview.Version || input.Enabled==null) throw Changed();
                var grants=db.ToolGrants().ToDictionary(g=>g.ScopeHash);
                var seen=new HashSet<ToolName>();
                foreach(var change in input.Changes??[])
                {
                    var name=new ToolName(change.Server,change.Tool);
                    if(!preview.Names.ContainsKey(name) || !seen.Add(name)) throw Changed();
                    var selected=change.Windows??audience.Windows.Select(c=>c.Window.Id).ToArray();
                    if(selected.Length==0 || selected.Except(audience.Windows.Select(c=>c.Window.Id)).Any()) throw Changed();
                    foreach(var context in audience.Windows.Where(c=>selected.Contains(c.Window.Id)))
                    {
                        var server=ForProfile(db,context,name.Server,input.Profile);
                        if(change.Allow)
                        {
                            SaveGrant(db,context,server,name.Tool);
                            db.SaveToolDescription(Scope(context,server,name.Tool),preview.Names[name]);
                        }
                        else
                        {
                            if(grants.TryGetValue(Scope(context,server,name.Tool),out var grant)) db.ForgetTool(grant.Id);
                            db.RemoveTargets(audience.Project,context.Window.Id,id,input.Profile,name.Server,name.Tool);
                        }
                    }
                }
                db.SetOperations(audience.Project,id,input.Enabled.Value);
            });
        }
    }

    internal sealed record GrantEdit(string Project,string[] Ids,string? Plugin=null,bool? Enabled=null);
    internal void EditGrants(SecretPage? page,GrantEdit input)
    {
        vault.RequirePage(page);
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            db.ChangePlugin(()=>{
                string project=db.RegisteredProject(db.LogicalProject(input.Project));
                if(input.Ids is not {Length:>0} || input.Ids.Distinct().Count()!=input.Ids.Length) throw Changed();
                var grants=ValidGrants(db).Where(g=>g.Project==project).ToArray();
                if(input.Enabled is bool enabled)
                {
                    var ids=grants.Where(g=>g.PluginId==input.Plugin).Select(g=>g.Id).ToHashSet();
                    if(!ids.SetEquals(input.Ids)) throw Changed();
                    db.SetOperations(project,input.Plugin!,enabled);
                }
                else
                {
                    if(input.Ids.Except(grants.Select(g=>g.Id)).Any()) throw Changed();
                    foreach(string id in input.Ids) db.ForgetTool(id);
                }
            });
        }
    }
}
