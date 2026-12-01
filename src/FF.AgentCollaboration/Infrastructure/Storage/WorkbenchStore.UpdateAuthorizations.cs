using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Updates;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private const string ApprovalFields = "id,post,window,name,action,version,mode,status,operation";

    private void InitializeUpdateAuthorizations()
    {
        Exec("""
        CREATE TABLE IF NOT EXISTS update_authorization(id TEXT PRIMARY KEY,post TEXT NOT NULL,window TEXT NOT NULL,
            name TEXT NOT NULL,action TEXT NOT NULL,version TEXT NOT NULL,mode TEXT NOT NULL,status TEXT NOT NULL,
            operation TEXT,UNIQUE(post,window,action,version,mode));
        CREATE TABLE IF NOT EXISTS update_authorization_scope(window TEXT NOT NULL,action TEXT NOT NULL,mode TEXT NOT NULL,
            PRIMARY KEY(window,action,mode));
        """);
        Exec("UPDATE update_authorization SET status='interrupted' WHERE status='scheduling'");
    }

    private static UpdateAuthorization ReadAuthorization(Microsoft.Data.Sqlite.SqliteDataReader r) =>
        new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7),Optional(r,8));

    internal UpdateAuthorization UpdateApproval(string id) => Read($"SELECT {ApprovalFields} FROM update_authorization WHERE id=$p0",ReadAuthorization,id)
        .SingleOrDefault() ?? throw new WorkbenchError("找不到更新授权申请",WorkbenchFailure.NotFound);

    internal UpdateAuthorization RequestUpdateApproval(AgentWindow window,string message,string action,string version,string mode)
    {
        if (message.Length is not (8 or 32) || !message.All(Uri.IsHexDigit))
            throw new WorkbenchError("请输入原任务 MSG_ID");
        var posts=Read("""
        SELECT p.id FROM chat_delivery d JOIN chat_post p ON p.id=d.post
        JOIN topics t ON t.id=p.topic AND t.status='active'
        WHERE substr(d.id,1,length($p0))=$p0 AND d.target=$p1 AND d.remote=0 AND p.source=$p2 AND p.topic=$p3
        """,r=>r.GetString(0),message.ToLowerInvariant(),window.Id,InboxItem.ChatUser,window.TopicId);
        if (posts.Count!=1) throw new WorkbenchError("请使用本窗口在原群收到的工作台用户任务",WorkbenchFailure.Forbidden);
        string post=posts[0];
        Exec("""
        INSERT OR IGNORE INTO update_authorization(id,post,window,name,action,version,mode,status)
        VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,'pending')
        """,Guid.NewGuid().ToString("N"),post,window.Id,window.Name,action,version,mode);
        return Read($"SELECT {ApprovalFields} FROM update_authorization WHERE post=$p0 AND window=$p1 AND action=$p2 AND version=$p3 AND mode=$p4",
            ReadAuthorization,post,window.Id,action,version,mode).Single();
    }

    internal bool CanUpdate(UpdateAuthorization approval) =>
        Read("SELECT 1 FROM update_authorization_scope WHERE window=$p0 AND action=$p1 AND mode=$p2",
            r=>r.GetInt32(0),approval.Window,approval.Action,approval.Mode).Count>0;

    internal void RevokeUpdateScope(UpdateAuthorization approval) =>
        Exec("DELETE FROM update_authorization_scope WHERE window=$p0 AND action=$p1 AND mode=$p2",
            approval.Window,approval.Action,approval.Mode);

    internal bool ClaimUpdateApproval(string id,string status) =>
        Exec("UPDATE update_authorization SET status=$p1 WHERE id=$p0 AND status='pending'",id,status)>0;

    internal void SettleUpdateApproval(UpdateAuthorization approval,string status,string? operation,bool remember) => Atomic(()=>
    {
        int changed=Exec("UPDATE update_authorization SET status=$p1,operation=$p2 WHERE id=$p0 AND status='scheduling'",approval.Id,status,operation);
        if (changed>0 && remember && status=="scheduled") Exec("INSERT OR IGNORE INTO update_authorization_scope VALUES($p0,$p1,$p2)",
            approval.Window,approval.Action,approval.Mode);
    });

    internal void FailUpdateApproval(string id,string operation,string status) =>
        Exec("UPDATE update_authorization SET status=$p1,operation=$p2 WHERE id=$p0 AND status IN ('scheduling','scheduled')",
            id,status,operation);

    private ILookup<string,UpdateAuthorization> UpdateApprovals(string[] posts)
    {
        var result=UpdateSupervisor.Root is { } root ? UpdateSupervisor.Read<UpdateResult>(root,"result.json") : null;
        if (result!=null)
            Exec("UPDATE update_authorization SET status=$p1 WHERE operation=$p0 AND status='scheduled'",result.Id,result.Status);
        return Read($"SELECT {ApprovalFields} FROM update_authorization WHERE post IN (SELECT value FROM json_each($p0)) ORDER BY rowid",
            ReadAuthorization,System.Text.Json.JsonSerializer.Serialize(posts))
            .ToLookup(approval=>approval.Post,approval=>approval with {Remembered=CanUpdate(approval)});
    }
}
