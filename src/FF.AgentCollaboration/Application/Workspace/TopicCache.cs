using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed class TopicCache
{
    private sealed record Item(TopicCacheEntry Entry, long Bytes, DateTime? ModifiedUtc, string? Reason);
    private sealed record Plan(SecretPage Page, WorkbenchTopic Group, int Days, DateTime Expires, Item[] Items);
    private readonly Dictionary<string,Plan> plans=new();

    private static WorkbenchTopic Group(WorkbenchStore db,string topic)
    {
        var group=db.Topic(WorkbenchInput.Id(topic));
        if (group.Status!="active") throw new WorkbenchError("请在当前活动小组操作",WorkbenchFailure.Forbidden);
        return group;
    }

    internal static object Manage(WorkbenchStore db,AgentWindow caller,string name,JsonNode input)
    {
        var group=Group(db,caller.TopicId);
        if (db.DedicatedReader(caller.Id) || !ProjectFolders.Same(group.Project,caller.Project))
            throw new WorkbenchError("此窗口不能管理该组缓存",WorkbenchFailure.Forbidden);
        if (input is not JsonObject args || args.Any(pair=>pair.Key!="cacheId"))
            throw new WorkbenchError("不接受自定义路径或其他参数");
        try
        {
            if (name==CollaborationTools.CreateTopicCache)
            {
                if (args.Count!=0) throw new WorkbenchError("创建缓存无需参数");
                var cacheId=Guid.NewGuid().ToString("N");
                var file=TopicCacheFile.Create(group,cacheId);
                db.RegisterScratch(group,new(cacheId,caller.Id,file.Identity,null));
                return new {cacheId,path=file.Path};
            }
            string id=WorkbenchInput.Id((string?)args["cacheId"]);
            var entry=db.ScratchFiles(group).SingleOrDefault(x=>x.Id==id && x.Owner==caller.Id)
                ?? throw new WorkbenchError("仅创建该缓存的本组窗口可以释放",WorkbenchFailure.Forbidden);
            var stamp=TopicCacheFile.Inspect(TopicCacheFile.Folder(group),id);
            if (entry.Identity!=stamp.Identity || entry.Seal!=null)
                throw new WorkbenchError("文件已替换或已释放",WorkbenchFailure.Conflict);
            db.ReleaseScratch(group,entry,stamp.Seal);
            return new {cacheId=id,released=true};
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new WorkbenchError("请检查缓存是否仍被占用、已替换或没有访问权限",WorkbenchFailure.Conflict);
        }
    }

    private static Item[] Review(WorkbenchStore db,WorkbenchTopic group,int days)
    {
        string folder=TopicCacheFile.Folder(group);
        var cutoff=DateTime.UtcNow.AddDays(-days);
        var files=db.ScratchFiles(group);
        var references=files.Any(f=>f.Seal!=null) ? db.ScratchReferences() : [];
        return files.Select(Check).ToArray();

        Item Check(TopicCacheEntry file)
        {
            if (file.Seal==null) return new(file,0,null,"仍在使用或尚未释放");
            if (references.Contains(file.Id)) return new(file,0,null,"仍有消息、任务或附件引用");
            try
            {
                var stamp=TopicCacheFile.Inspect(folder,file.Id);
                string? reason=stamp.Identity!=file.Identity || stamp.Seal!=file.Seal ? "释放后曾修改或替换"
                    : days!=0 && stamp.ModifiedUtc>=cutoff ? "最近修改未超过所选天数" : null;
                return new(file,stamp.Bytes,stamp.ModifiedUtc,reason);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or WorkbenchError)
            {
                return new(file,0,null,"文件缺失、占用、链接或无法安全核验");
            }
        }
    }

    internal object Preview(WorkbenchStore db,SecretPage page,string topic,int days)
    {
        if (days is not (0 or 7 or 15 or 30)) throw new WorkbenchError("请选择 30、15、7 天前或全部可清理项");
        var group=Group(db,topic);
        var items=Review(db,group,days);
        var selected=items.Where(x=>x.Reason==null).ToArray();
        string token=Guid.NewGuid().ToString("N");
        lock (plans)
        {
            foreach (var key in plans.Where(x=>x.Value.Expires<=DateTime.UtcNow || x.Value.Page==page).Select(x=>x.Key).ToArray())
                plans.Remove(key);
            if (plans.Count>=64) plans.Remove(plans.MinBy(p=>p.Value.Expires).Key);
            if (selected.Length!=0) plans[token]=new(page,group,days,DateTime.UtcNow.AddMinutes(5),items);
        }
        return new {
            token,group=group.Name,folder=TopicCacheFile.Folder(group),days,
            count=selected.Length,bytes=selected.Sum(x=>x.Bytes),
            files=selected.Select(x=>new {name=TopicCacheFile.Name(x.Entry.Id),x.Bytes,x.ModifiedUtc}),
            skipped=items.Where(x=>x.Reason!=null).GroupBy(x=>x.Reason).Select(g=>new {reason=g.Key,count=g.Count()})
        };
    }

    internal object Clean(WorkbenchStore db,SecretPage page,string topic,int days,string token,Func<bool> active)
    {
        Plan plan;
        lock (plans)
        {
            if (!plans.TryGetValue(token,out var pending) || pending.Page!=page || pending.Group.Id!=topic ||
                pending.Days!=days || pending.Expires<=DateTime.UtcNow)
                throw new WorkbenchError("预览已失效，请重新预览",WorkbenchFailure.Conflict);
            plan=pending;
            plans.Remove(token);
        }

        int count=0,failed=0;
        long bytes=0;
        db.WithScratchLock(()=>
        {
            var group=Group(db,topic);
            if (group.Project!=plan.Group.Project || group.Name!=plan.Group.Name ||
                !Review(db,group,days).SequenceEqual(plan.Items) || plan.Expires<=DateTime.UtcNow)
                throw new WorkbenchError("缓存或引用已变化，请重新预览后确认",WorkbenchFailure.Conflict);
            if (!active()) throw new WorkbenchError("页面已离线",WorkbenchFailure.Forbidden);
            string folder=TopicCacheFile.Folder(group);
            foreach (var item in plan.Items.Where(x=>x.Reason==null))
            {
                try
                {
                    TopicCacheFile.Inspect(folder,item.Entry.Id,item.Entry.Seal!);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or WorkbenchError)
                {
                    failed++;
                    continue;
                }
                db.ForgetScratch(group,item.Entry);
                count++;
                bytes+=item.Bytes;
            }
        });
        return new {count,bytes,failed};
    }
}
