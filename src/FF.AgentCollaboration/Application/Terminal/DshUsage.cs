using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Application;

internal static class DshUsage
{
    private static readonly TimeSpan Beijing=TimeSpan.FromHours(8);
    private static DateTimeOffset Local(long at)=>DateTimeOffset.FromUnixTimeMilliseconds(at).ToOffset(Beijing);
    private static bool Peak(DshSample sample)
    {
        var time=Local(sample.At);
        return time.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
            && time.Hour is (>=9 and <12) or (>=14 and <18);
    }

    // CNY per million tokens, https://api-docs.deepseek.com/zh-cn/quick_start/pricing
    private static decimal? Estimate(DshSample sample)
    {
        if(!sample.Known||sample.Missing) return null;
        long miss=sample.Uncached+sample.Writes;
        decimal? price=sample.Model switch {
            "deepseek-flash" or "deepseek-v4-flash" or "deepseek-v4-flash-vision-exp" =>
                sample.Hits*0.04m+miss*2m+sample.Output*8m,
            "deepseek-v4-pro" => sample.Hits*0.30m+miss*9m+sample.Output*27m,
            _=>null
        };
        return price/(Peak(sample)?1000000m:2000000m);
    }

    private static object? Summary(List<DshSample> rows,DshLedger? ledger=null)
    {
        if(rows.Count==0 && ledger==null) return null;
        long uncached=rows.Sum(x=>x.Uncached),hits=rows.Sum(x=>x.Hits),writes=rows.Sum(x=>x.Writes),output=rows.Sum(x=>x.Output);
        bool partial=rows.Any(x=>x.Missing) || ledger!=null &&
            (uncached!=ledger.Uncached || hits!=ledger.Hits || writes!=ledger.Writes || output!=ledger.Output);
        bool known=!partial && rows.Count>0 && rows.All(x=>x.Known);
        decimal? cost=known?0m:null;
        foreach(var row in rows) cost+=Estimate(row);
        return new {
            calls=rows.Count,partial,known,cost,
            input=(ledger?.Uncached??uncached)+(ledger?.Hits??hits)+(ledger?.Writes??writes),
            hits,miss=uncached+writes,writes,output=ledger?.Output??output
        };
    }

    internal static object Read(string root,string id)
    {
        using var db=new WorkbenchStore(root);
        var window=db.Window(id);
        if(window.Engine!="dsh")
            throw new WorkbenchError("仅 DSH 平台会话可查看用量");
        var controls=DshControls.Read(root,id);
        var data=window.Session is {} session ? DshLedger.Read(root,session) : null;
        if(data==null || data.Samples.Count==0 && data.Uncached+data.Hits+data.Writes+data.Output==0)
            return new {available=false,controls};
        var today=DateTimeOffset.UtcNow.ToOffset(Beijing).Date;
        var rows=data.Samples;
        var steps=rows.Where(x=>!x.Missing).GroupBy(x=>(x.Turn,x.Step))
            .Select(g=>new {g.Key.Turn,g.Key.Step,tokens=g.Sum(x=>x.Tokens)}).ToArray();
        return new {
            available=true,controls,contextBreakdown=data.Context,turnTools=data.Tools,
            turnSteps=rows.Where(x=>x.Turn==data.Turn).Select(x=>x.Step).Distinct().Count(),
            session=Summary(rows,data),
            turn=Summary(rows.FindAll(x=>x.Turn==data.Turn)),
            today=Summary(rows.FindAll(x=>Local(x.At).Date==today)),
            rates=rows.GroupBy(x=>new {x.Model,peak=Peak(x)}).Select(g=>new {g.Key.Model,g.Key.peak,usage=Summary(g.ToList())}),
            recent=steps.TakeLast(12),top=steps.OrderByDescending(x=>x.tokens).Take(3)
        };
    }
}
