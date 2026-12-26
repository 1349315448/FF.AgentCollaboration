using System.Text.Json;
using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class PluginGrantRepository(StoreSession db)
{
    internal void SaveToolDescription(string scope,string text) =>
        db.Exec("INSERT OR REPLACE INTO plugin_tool_descriptions VALUES($p0,$p1)",scope,text);

    internal bool OperationsEnabled(string project,string plugin) => db.Read(
        "SELECT enabled FROM plugin_operation_switch WHERE project=$p0 AND plugin=$p1",r=>r.GetBoolean(0),project,plugin)
        .DefaultIfEmpty(true).Single();

    internal void SetOperations(string project,string plugin,bool enabled) =>
        db.Exec("INSERT OR REPLACE INTO plugin_operation_switch VALUES($p0,$p1,$p2)",project,plugin,enabled?1:0);

    // Old grants stay scoped to their original window.
    private const string AllGrants="WITH grants AS (SELECT *,'' AS profile FROM plugin_tool_grants UNION ALL SELECT * FROM plugin_operations) ";

    internal WorkbenchStore.ToolGrant[] ToolGrants() => db.Read(AllGrants+"""
        SELECT g.id,g.project,g.window_id,w.name,g.plugin,g.server,g.tool,g.scope_hash,g.profile,coalesce(s.enabled,1),d.description
        FROM grants g LEFT JOIN plugin_tool_descriptions d ON d.scope_hash=g.scope_hash JOIN windows w ON w.id=g.window_id LEFT JOIN plugin_operation_switch s
        ON s.project=g.project AND s.plugin=g.plugin WHERE w.closed=0 ORDER BY g.id
        """,r=>new WorkbenchStore.ToolGrant(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),
            r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7),r.GetString(8),r.GetBoolean(9),Optional(r,10))).ToArray();

    internal string? GrantedTool(string hash) => db.Read(AllGrants+"""
        SELECT g.id FROM grants g LEFT JOIN plugin_operation_switch s ON s.project=g.project AND s.plugin=g.plugin
        WHERE g.scope_hash=$p0 AND coalesce(s.enabled,1)=1
        """,r=>r.GetString(0),hash).SingleOrDefault();

    internal void RememberTool(string project,string window,string plugin,string profile,string server,string tool,string hash)
    {
        if(profile=="") db.Exec("DELETE FROM plugin_tool_grants WHERE project=$p0 AND window_id=$p1 AND plugin=$p2 AND server=$p3 AND tool=$p4",
            project,window,plugin,server,tool);
        db.Exec("INSERT OR REPLACE INTO plugin_operations VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)",
            Guid.NewGuid().ToString("N"),project,window,plugin,server,tool,hash,profile);
    }

    internal void ForgetTool(string id)
    {
        db.Exec("DELETE FROM action_targets WHERE id=$p0",id);
        db.Exec("DELETE FROM plugin_tool_grants WHERE id=$p0",id);
        db.Exec("DELETE FROM plugin_operations WHERE id=$p0",id);
    }
}
