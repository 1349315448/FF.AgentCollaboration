using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Engines;

internal sealed class DeepSeekPaneTui(string cwd,bool autoApprove,CancellationToken stopping)
{
    internal bool AutoApprove {get; private set;}=autoApprove;
    internal string? Menu {get; private set;}
    private JsonArray config=[];
    private readonly Dictionary<string,long> tools=new();
    private DeepSeekBalance? lastBalance;
    private int turns,toolCount,thoughtChars;
    private bool thoughtOpen,atLineStart;
    private string thoughtMode="on";
    private long used,size;
    private readonly Task<DeepSeekBalance?> openingBalance=DeepSeekBalance.Fetch(cwd,stopping);
    private Task<DeepSeekBalance?>? latestBalance;
    private const string Muted="\x1b[90m",Reset="\x1b[0m";
    private const string Help="/model [编号或 ID]   /effort 或 /reasoning [档位]   /approval ask|auto\n/balance 或 /usage   /thought on|compact|off   /clear   /help   /exit 或 /quit\nCtrl+C 中断当前生成；选择菜单直接回车返回。";

    internal void Config(JsonNode? options)
    {
        if (options is JsonArray list) config=list;
    }

    private sealed record Choice(string Value,string Name,string? Group);
    private JsonNode? Option(string key) => config.FirstOrDefault(o=>(string?)o?["id"]==key);
    private static IEnumerable<Choice> Choices(JsonNode? option)
    {
        foreach (var item in option?["options"] as JsonArray ?? [])
        {
            if (item?["options"] is JsonArray children)
            {
                foreach (var child in children)
                    if ((string?)child?["value"] is string v) yield return new(v,Clean((string?)child?["name"]??v),(string?)item["group"]);
            }
            else if ((string?)item?["value"] is string v) yield return new(v,Clean((string?)item["name"]??v),null);
        }
    }

    private string Selected(string key,string fallback)
    {
        var option=Option(key);
        return Choices(option).FirstOrDefault(x=>x.Value==(string?)option?["currentValue"])?.Name ?? fallback;
    }

    internal async Task Select(RpcPipe rpc,string session,string key,string value,CancellationToken ct)
    {
        var option=Option(key);
        var choices=Choices(option).ToArray();
        if (choices.Length==0) { Console.WriteLine(key=="model" ? "当前会话未提供模型菜单。" : "当前模型未提供思考强度选项。"); return; }
        var match=choices.FirstOrDefault(x=>x.Value==value);
        if (match==null && int.TryParse(value,out int n) && n>=1 && n<=choices.Length) match=choices[n-1];
        if (match==null)
        {
            // ACP model values are opaque. Resolve the official catalog's short ID only against advertised values.
            var candidates=choices.Where(x=>x.Name.Equals(value,StringComparison.OrdinalIgnoreCase) ||
                (key=="model" && x.Value==System.Text.Json.JsonSerializer.Serialize(new[]{x.Group,value}))).ToArray();
            if (candidates.Length==1) match=candidates[0];
        }
        if (match==null) { Console.WriteLine("没有唯一匹配的选项，请按菜单编号选择。"); return; }
        if (match.Value==(string?)option?["currentValue"]) return;
        try
        {
            var result=await rpc.Request("session/set_config_option",new {sessionId=session,configId=key,value=match.Value},ct);
            Config(result["configOptions"]);
            Console.WriteLine("✓ "+Selected(key,match.Name));
        }
        catch (EngineRpcError) { Console.WriteLine("Harness 未接受该选项，请重新打开菜单。"); }
    }

    internal async Task<bool> Command(string text,RpcPipe rpc,string session,CancellationToken ct)
    {
        var words=text.Trim().Split((char[]?)null,2,StringSplitOptions.RemoveEmptyEntries);
        if (Menu is string menu)
        {
            Menu=null;
            if (words.Length==0) return true;
            if (!text.TrimStart().StartsWith('/')) { await Select(rpc,session,menu,text.Trim(),ct); return true; }
        }
        string arg=words.Length==2 ? words[1].Trim() : "";
        switch (words[0].ToLowerInvariant())
        {
            case "/exit": case "/quit": return false;
            case "/help": Console.WriteLine(Help); break;
            case "/clear": Console.Write("\x1b[2J\x1b[H"); Welcome(); break;
            case "/balance": case "/usage":
                RefreshBalance();
                var balance=await latestBalance!;
                Console.WriteLine("账户余额 "+(balance?.Summary??"--")+" · 本次 "+Spent(balance)+"（按账户同期余额变化统计）");
                Console.WriteLine($"上下文 {Usage()} · 本次 {turns} 轮 · 工具调用 {toolCount} 次");
                break;
            case "/approval":
                if (arg is "ask" or "auto") AutoApprove=arg=="auto";
                Console.WriteLine($"审批 {Approval()}   /approval ask|auto");
                break;
            case "/thought":
                if (arg is "on" or "compact" or "off") thoughtMode=arg;
                Console.WriteLine($"思考显示 {thoughtMode}   /thought on|compact|off");
                break;
            case "/model": case "/reasoning": case "/effort":
                var key=words[0].Equals("/model",StringComparison.OrdinalIgnoreCase) ? "model" : "reasoning_effort";
                if (arg.Length>0) { await Select(rpc,session,key,arg,ct); break; }
                var opt=Option(key);
                var choices=Choices(opt).ToArray();
                if (choices.Length==0) { Console.WriteLine("当前会话未提供该选项。"); break; }
                string? group=null;
                for (int i=0;i<choices.Length;i++)
                {
                    var c=choices[i];
                    if (c.Group!=group) { group=c.Group; Console.WriteLine(Muted+Clean(group)+Reset); }
                    Console.WriteLine($" {i+1,2}  {c.Name} {(c.Value==(string?)opt?["currentValue"] ? "✓" : "")}");
                }
                Menu=key;
                Console.WriteLine("输入编号或 ID，回车取消。");
                break;
            default: Console.WriteLine("未知本地命令，输入 /help 查看可用命令。"); break;
        }
        return true;
    }

    private string Approval()=>AutoApprove ? "自动" : "询问";
    private static string Clean(string? text)=>new((text??"").Where(c=>!char.IsControl(c)).ToArray());
    private static int Width()
    {
        try { int w=Console.WindowWidth; return w>0 ? Math.Clamp(w-1,12,100) : 80; }
        catch (IOException) { return 80; }
    }
    private static int Cells(Rune r)=>r.Value>=0x1100 && (r.Value<=0x115f || r.Value>=0x2e80 && r.Value<=0xa4cf ||
        r.Value>=0xac00 && r.Value<=0xd7a3 || r.Value>=0xf900 && r.Value<=0xfaff ||
        r.Value>=0xff01 && r.Value<=0xff60 || r.Value>=0x1f300) ? 2 : 1;
    internal void Welcome()
    {
        int width=Width();
        Console.WriteLine(Muted+"╭"+new string('─',width-2)+"╮"+Reset);
        void Row(string text)
        {
            int columns=width-4;
            var line=new StringBuilder();
            foreach (var r in Clean(text).EnumerateRunes())
            {
                int count=Cells(r);
                if (columns<count) break;
                line.Append(r); columns-=count;
            }
            Console.WriteLine(Muted+"│ "+Reset+line+new string(' ',columns)+Muted+" │"+Reset);
        }
        Row("DeepSeek Harness (dsh)");
        Row($"模型 {Selected("model","默认")}  ·  思考 {Selected("reasoning_effort","默认")}  ·  审批 {Approval()}");
        var balance=Balance();
        Row("余额 "+(balance==null ? "--" : balance.Money(balance.Total)+" "+balance.Currency));
        Row("目录 "+cwd);
        Row("/model   /effort   /approval   /balance   /thought   /help");
        Console.WriteLine(Muted+"╰"+new string('─',width-2)+"╯"+Reset);
    }

    private string Usage()=>size>0 ? $"{used:N0}/{size:N0} ({(double)used/size:P1})" : "--";
    private string Spent(DeepSeekBalance? current)=> current!=null && openingBalance.IsCompletedSuccessfully &&
        openingBalance.Result is {} start && start.Currency==current.Currency
        ? current.Money(Math.Max(0,start.Total-current.Total)) : "--";
    private DeepSeekBalance? Balance()
    {
        var request=latestBalance??openingBalance;
        if (request.IsCompletedSuccessfully) lastBalance=request.Result;
        return lastBalance;
    }
    private void RefreshBalance()
    {
        Balance();
        latestBalance=DeepSeekBalance.Fetch(cwd,stopping);
    }
    internal async Task AllowQuickRefresh(Task keyboard)
    {
        var pending=latestBalance??openingBalance;
        if (!pending.IsCompleted)
            await Task.WhenAny(pending,keyboard,Task.Delay(150,stopping));
    }
    internal void Idle()
    {
        var balance=Balance();
        string money=balance==null ? "--" : balance.Money(balance.Total)+" "+balance.Currency;
        var usageColor=size>0 && (double)used/size>.95 ? "\x1b[31m" : size>0 && (double)used/size>.8 ? "\x1b[33m" : "";
        var moneyColor=balance!=null && (!balance.Available || balance.Currency=="CNY" && balance.Total<5) ? "\x1b[31m" : "\x1b[33m";
        Console.WriteLine(Muted+new string('─',Width())+Reset);
        Console.WriteLine($"\x1b[32m●{Reset} \x1b[36m{Selected("model","默认")}{Reset} · 思考 {Selected("reasoning_effort","默认")} · 审批 {Approval()} · 上下文 {usageColor}{Usage()}{Reset}");
        Console.WriteLine($"本次 {Spent(balance)} · 余额 {moneyColor}{money}{Reset}");
        Console.Write("\x1b[1mdsh >\x1b[0m ");
    }

    internal void Finished()
    {
        EndThought(); tools.Clear(); turns++;
        RefreshBalance();
    }
    internal void UpdateUsage(JsonNode? update)
    {
        if ((long?)update?["used"] is long u && u>=0 && (long?)update?["size"] is long s && s>0) (used,size)=(u,s);
    }
    internal void Thought(string text)
    {
        if (text.Length==0 || thoughtMode=="off") return;
        if (!thoughtOpen)
        {
            thoughtOpen=true; thoughtChars=0; atLineStart=true;
            if (thoughtMode=="on") Console.WriteLine("\n"+Muted+"┌ 思考过程"+Reset);
        }
        thoughtChars+=text.Length;
        if (thoughtMode=="compact") { Console.Write($"\r{Muted}… 思考中（已生成 {thoughtChars} 字）{Reset}"); return; }
        var output=new StringBuilder(Muted);
        foreach (var ch in text) { if (atLineStart) output.Append("│ "); output.Append(ch); atLineStart=ch=='\n'; }
        Console.Write(output.Append(Reset));
    }
    internal void EndThought()
    {
        if (!thoughtOpen) return;
        if (thoughtMode=="on") Console.WriteLine((atLineStart?"":"\n")+Muted+"└────────"+Reset);
        else Console.WriteLine();
        thoughtOpen=false;
    }
    internal void ToolStarted(string? id)
    {
        if (id==null || tools.TryAdd(id,Stopwatch.GetTimestamp())) toolCount++;
    }
    internal void ToolEnded(string? id,string status,string detail)
    {
        string time=id!=null && tools.Remove(id,out var start) ? $" ({Stopwatch.GetElapsedTime(start).TotalSeconds:F1}s)" : "";
        bool failed=status=="failed";
        Console.WriteLine((failed?"\x1b[31m  ✗ 失败":"\x1b[32m  ✓ 完成")+(detail.Length>0?" · "+detail:"")+time+Reset);
    }
}
