using Microsoft.Data.Sqlite;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record DshSample(long Turn,long Step,long At,string? Model,long Uncached,long Hits,long Writes,long Output,bool Known,bool Missing)
{
    internal long Tokens=>Uncached+Hits+Writes+Output;
}

internal sealed record DshContext(long SystemTokens,long ToolsTokens,long MessageTokens);
internal sealed record DshTools(long Calls,long Results,long Bytes);
internal sealed record DshLedger(long Turn,long Uncached,long Hits,long Writes,long Output,List<DshSample> Samples)
{
    internal DshContext? Context {get;private set;}
    internal DshTools? Tools {get;private set;}
    // Only inspect the last turn. Loading every historical sample on the submission path is unnecessary.
    internal static bool LongConversation(string root,string session)
    {
        var path=Path.Combine(root,"dsh-usage.sqlite");
        if(!File.Exists(path)) return false;
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{
            DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=1
        }.ToString());
        db.Open();
        using var command=db.CreateCommand();
        command.Parameters.AddWithValue("$session",session);
        command.CommandText="SELECT 1 FROM sqlite_master WHERE type='table' AND name='breakdown'";
        if(command.ExecuteScalar()==null) return false;
        command.CommandText="""
            SELECT EXISTS(SELECT 1 FROM breakdown WHERE session=$session AND messages>=8192)
                OR (SELECT count(*) FROM (
                    SELECT DISTINCT step FROM samples WHERE session=$session AND uncached IS NOT NULL
                    AND turn=(SELECT turn FROM totals WHERE session=$session) LIMIT 8
                ))=8
            """;
        return (long)command.ExecuteScalar()! == 1;
    }

    internal static DshLedger? Read(string root,string session)
    {
        var path=Path.Combine(root,"dsh-usage.sqlite");
        if(!File.Exists(path)) return null;
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{
            DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=1
        }.ToString());
        db.Open();
        using var tx=db.BeginTransaction(deferred:true);
        using var command=db.CreateCommand();
        command.Transaction=tx;
        command.Parameters.AddWithValue("$session",session);
        command.CommandText="""
            SELECT turn,uncached,hits,writes,output FROM totals WHERE session=$session;
            SELECT turn,step,at,model,coalesce(uncached,0),coalesce(hits,0),coalesce(writes,0),
                coalesce(output,0),known,uncached IS NULL FROM samples WHERE session=$session ORDER BY seq;
            """;
        using var rows=command.ExecuteReader();
        if(!rows.Read()) return null;
        var ledger=new DshLedger(rows.GetInt64(0),rows.GetInt64(1),rows.GetInt64(2),rows.GetInt64(3),rows.GetInt64(4),[]);
        rows.NextResult();
        while(rows.Read())
            ledger.Samples.Add(new(rows.GetInt64(0),rows.GetInt64(1),rows.GetInt64(2),rows.IsDBNull(3)?null:rows.GetString(3),
                rows.GetInt64(4),rows.GetInt64(5),rows.GetInt64(6),rows.GetInt64(7),rows.GetBoolean(8),rows.GetBoolean(9)));
        rows.Close();
        command.CommandText="SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('breakdown','tool_events')";
        if((long)command.ExecuteScalar()! == 2)
        {
            command.Parameters.AddWithValue("$turn",ledger.Turn);
            command.CommandText="""
                SELECT system,tools,messages FROM breakdown WHERE session=$session;
                SELECT count(*)-count(bytes),count(bytes),coalesce(sum(bytes),0) FROM tool_events
                WHERE session=$session AND turn=$turn;
                """;
            using var extra=command.ExecuteReader();
            if(extra.Read()) ledger.Context=new(extra.GetInt64(0),extra.GetInt64(1),extra.GetInt64(2));
            extra.NextResult();
            if(extra.Read()) ledger.Tools=new(extra.GetInt64(0),extra.GetInt64(1),extra.GetInt64(2));
        }
        return ledger;
    }
}
