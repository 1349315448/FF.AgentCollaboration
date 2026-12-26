using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class OutputReferenceRepository(StoreSession db)
{
    internal OutputUsage OutputReferences(string project)
    {
        var files = new Dictionary<string, HashSet<string>>(ProjectFolders.Comparer);
        var active = new List<string>();
        var root = Path.Combine(project, "output");
        void Reference(string path, string owner, string id, bool pending)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!Path.IsPathFullyQualified(path) && !ProjectFolders.Same(owner,project)) return;
            var rel = Path.GetRelativePath(root,Path.GetFullPath(path,owner)).Replace('\\','/');
            if (rel == ".." || rel.StartsWith("../") || Path.IsPathRooted(rel)) return;
            if (pending) active.Add("output/"+rel);
            if (!files.TryGetValue(rel,out var ids)) files[rel] = ids = [];
            ids.Add(id);
        }

        static string[] Files(string json)
        {
            try { return JsonSerializer.Deserialize<string[]>(json) ?? throw new JsonException(); }
            catch (JsonException)
            {
                throw new WorkbenchError("附件引用无法核实，未清理",WorkbenchFailure.Conflict);
            }
        }

        // 已结束对话只认结构化附件，正文中的示例路径不是附件。未投递和悬挂回执保守保护。
        db.Read("""
            SELECT p.id,p.project,p.files,p.body,EXISTS(
                SELECT 1 FROM chat_delivery d LEFT JOIN inbox i ON i.id=d.id
                LEFT JOIN fed_group_mail g ON g.id=d.id
                WHERE d.post=p.id AND coalesce(CASE WHEN d.remote THEN g.delivery ELSE i.state END,'')
                NOT IN ('delivered','cancelled')) FROM chat_post p
            WHERE p.files!='[]' OR p.body LIKE '%output%' AND EXISTS(SELECT 1 FROM chat_delivery d WHERE d.post=p.id)
            """, r =>
        {
            var owner=r.GetString(1);
            var pending=r.GetBoolean(4);
            foreach (var path in Files(r.GetString(2)))
                Reference(path,owner,r.GetString(0),pending);
            if (pending && ProjectFolders.Same(project,owner)) active.Add(r.GetString(3));
            return true;
        });
        db.Read("""
            SELECT coalesce(d.post,i.id),t.project,i.files,i.document_ref,i.text,i.state,i.work_state,i.acknowledged
            FROM inbox i JOIN topics t ON t.id=i.topic_id LEFT JOIN chat_delivery d ON d.id=i.id
            WHERE i.files!='[]' OR i.document_ref IS NOT NULL OR i.text LIKE '%output%'
            """,r=>
        {
            var owner=r.GetString(1);
            bool pending=r.GetString(5) is not ("delivered" or "cancelled") ||
                !r.GetBoolean(7) && Optional(r,6) is "queued" or "received" or "working" or "need_info";
            foreach(var path in Files(r.GetString(2)))
                Reference(path,owner,r.GetString(0),pending);
            if (Optional(r,3) is string doc) Reference(doc,owner,r.GetString(0),pending);
            if (pending && ProjectFolders.Same(project,owner)) active.Add(r.GetString(4));
            return true;
        });
        active.AddRange(db.Read("""
            SELECT message FROM scheduled_tasks s JOIN topics t ON s.topic=t.id WHERE t.project=$p0 AND s.status!='completed'
            UNION ALL SELECT j.value FROM user_confirmations u,json_tree(u.request) j
              WHERE u.project=$p0 AND u.status IN ('pending','running') AND j.type='text'
            """,r=>r.GetString(0),project));
        foreach(var path in db.Read("""
            SELECT original FROM fed_attachment WHERE original IS NOT NULL
            UNION ALL SELECT local FROM fed_attachment WHERE local IS NOT NULL
            """,r=>r.GetString(0)))
            if (Path.IsPathFullyQualified(path)) Reference(path,project,"fed",true);
        var receipts=db.Read("""
            SELECT json_extract(request,'$.Operation.Tool'),json_extract(result,'$.Output') FROM user_confirmations
            WHERE project=$p0 AND status='completed' AND json_extract(result,'$.ExitCode')=0
              AND json_extract(request,'$.Kind')='plugin_call' AND json_extract(request,'$.PluginId')='ff-workbench-release'
              AND json_extract(request,'$.Operation.Tool') IN ('发布计划','publish_github_release','publish_signaling_release') AND json_type(result,'$.Output')='text'
            """, r=>(r.GetString(0),r.GetString(1)),project);
        return new(files,active,receipts);
    }
}
