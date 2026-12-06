using System.Reflection;
using System.Text.Json;

var assembly=Assembly.LoadFrom(args[0]);
const BindingFlags methods=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;

if (args[1]=="rules")
{
    var rule=assembly.GetType("FF.AgentCollaboration.Domain.ScheduleRule",true)!;
    var request=assembly.GetType("FF.AgentCollaboration.Domain.ScheduleRequest",true)!;
    var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
    var london=TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
    var ny=TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    var china=TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

    void Next(string input,string after,string expected,TimeZoneInfo zone,string method="Next")
    {
        long Epoch(string time)=>DateTimeOffset.Parse(time).ToUnixTimeSeconds();
        long now=Epoch(after);
        var value=rule.GetMethod("From",methods)!.Invoke(null,[JsonSerializer.Deserialize(input,request,json),now,zone])!;
        var result=rule.GetMethod(method,methods)!.Invoke(value,method=="Next" ? [now,zone,null] : [now,zone]);
        if (!Equals(result,Epoch(expected))) throw new Exception($"{method}: expected {expected}, got {result}");
    }

    const string overnight="""
        {"kind":"interval","intervalSeconds":60,"activeWindow":{"start":"22:00","end":"06:00"}}
        """;
    Next(overnight,"2026-12-06T13:00:00Z","2026-12-06T14:00:00Z",china);
    Next(overnight,"2026-12-06T17:00:00Z","2026-12-06T17:01:00Z",china);
    Next(overnight,"2026-12-06T21:59:00Z","2026-12-07T14:00:00Z",china);
    Next("""{"kind":"cron","cron":"15,45 9-11/2 * DEC 0,7"}""","2026-12-06T01:15:00Z","2026-12-06T01:45:00Z",china);
    Next("""{"kind":"cron","cron":"0 9 1 * MON"}""","2026-12-06T02:00:00Z","2026-12-07T01:00:00Z",china);
    Next("""{"kind":"cron","cron":"0 1 * * *"}""","2026-11-01T05:55:00Z","2026-11-01T06:00:00Z",ny);
    Next("""{"kind":"cron","cron":"30 1 * * *"}""","2026-03-29T00:55:00Z","2026-03-30T00:30:00Z",london);
    Next("""{"kind":"interval","intervalSeconds":60,"activeWindow":{"start":"01:30","end":"01:40"}}""",
        "2026-11-01T05:50:00Z","2026-11-01T06:30:00Z",ny,"NextWindow");
    Console.WriteLine("PASS interval, overnight, standard cron and both daylight-saving transitions");
    return;
}

var store=assembly.GetType("FF.AgentCollaboration.Infrastructure.Storage.WorkbenchStore",true)!;
var run=store.GetMethod("RunSchedule",methods)!;
var due=long.Parse(args[4],System.Globalization.CultureInfo.InvariantCulture);
string? Fire()
{
    using var db=(IDisposable)Activator.CreateInstance(store,methods,null,[args[1],false,null],null)!;
    return (string?)run.Invoke(db,[args[2],args[3]=="auto" ? null : args[3],due,TimeZoneInfo.Local,(Func<string,bool>)(_=>true)]);
}
var first=Task.Run(Fire);
var second=args.Length>5 ? Task.Run(Fire) : Task.FromResult<string?>(null);
Console.WriteLine(JsonSerializer.Serialize(await Task.WhenAll(first,second)));
