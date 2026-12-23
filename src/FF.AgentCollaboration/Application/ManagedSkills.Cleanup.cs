using System.Security.Cryptography;
using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed partial class ManagedSkills
{
    private sealed record Copy(string Skill,SkillTarget Target,string Root,string Owner,string Digest);

    private static List<Copy> Unused(WorkbenchStore db,string project)
    {
        var used=db.ProjectSkillEngines(project);
        List<Copy> copies=[];
        foreach(var s in db.Skills().Where(s=>s.Enabled && s.Engines.Length==0))
        {
            if(!Projects(db,s).Contains(project,ProjectFolders.Comparer)) continue;
            foreach(var (target,root,owner) in db.SkillTargets(s.Id))
            {
                if(!ProjectFolders.Same(project,target.Project) || target.Name!=s.Name ||
                    !EngineNames.Supports(target.Engine) || used.Contains(target.Engine) ||
                    !ProjectFolders.Same(root,EngineSkillRoots.Destination("",target))) continue;
                try {copies.Add(new(s.Id,target,root,owner,SkillFiles.ManagedDigest(root,target.Name,owner)));}
                catch(Exception e) when(e is WorkbenchError or IOException or UnauthorizedAccessException)
                { /* 仅完整、可读且归属核验通过的副本可以进入预览。 */ }
            }
        }
        return copies.OrderBy(c=>c.Owner,StringComparer.Ordinal).ToList();
    }

    private static string Version(List<Copy> items)=>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(items)));

    internal object PreviewUnused(string project)
    {
        lock(Gate)
        {
            using var db=new WorkbenchStore(data);
            var items=Unused(db,db.RegisteredProject(project));
            return new {version=Version(items),items=items.Select(c=>new {c.Target.Engine,c.Target.Name,path=Path.Combine(c.Root,c.Target.Name)})};
        }
    }

    internal object RemoveUnused(string project,string version)
    {
        lock(Gate)
        {
            using var db=new WorkbenchStore(data);
            int removed=0;
            List<string> issues=[];
            db.ApplySkillCleanup(()=>{
                var items=Unused(db,db.RegisteredProject(project));
                if(items.Count==0 || Version(items)!=version)
                    throw new WorkbenchError("引擎或副本已变化，请重新预览",WorkbenchFailure.Conflict);
                foreach(var c in items)
                {
                    try
                    {
                        SkillFiles.Apply(c.Root,c.Target.Name,c.Owner,null);
                        db.ForgetSkillTarget(c.Skill,c.Owner);
                        removed++;
                        SkillFiles.PruneEmptyParents(c.Root);
                    }
                    catch(Exception e) when(e is WorkbenchError or IOException or UnauthorizedAccessException)
                    {issues.Add(c.Target.Engine+" · "+c.Target.Name+" · "+e.Message);}
                }
            });
            return new {removed,issues};
        }
    }
}
