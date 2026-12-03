using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Engines;

internal sealed class PlatformTerminalTui(string engine,string cwd,bool autoApprove,CancellationToken stopping,IPlatformTerminalExtension? extension) : IDisposable
{
    internal bool AutoApprove {get; private set;}=autoApprove;
    private string[] menuItems=[];
    internal int MenuSize => Menu switch {
        null => 0, "commands" or "session" => menuItems.Length, _ => Choices(Option(Menu)).Count()
    };
    internal void ChooseSession(string[] ids)
    {
        menuItems=ids;
        Menu=ids.Length==0 ? null : "session";
        Console.WriteLine(ids.Length==0 ? "没有可切换的历史会话。" : "选择会话编号或 ID，回车取消。");
    }
    private void CommandMenu()
    {
        var commands=new List<string>();
        if (Choices(Option("model")).Any()) commands.Add("/model");
        if (Choices(Option("reasoning_effort")).Any()) commands.Add("/effort");
        commands.AddRange(["/session","/new","/fork","/approval","/thought","/status","/inbox","/clear"]);
        if (engine!="dsh") commands.Add("/native");
        commands.AddRange(["/usage","/help"]);
        menuItems=commands.ToArray();
        for (int i=0;i<menuItems.Length;i++) Console.WriteLine($" {i+1,2}  {menuItems[i]}");
        Menu="commands";
        Console.WriteLine("方向键或编号选择，回车取消。");
    }
    internal string? Menu {get; private set;}
    internal Action<string?,string?,string?,string?>? OptionsChanged { get; init; }
    internal Func<string,string,Task>? SessionCommand { get; set; }
    internal string? Identity { get; set; }
    internal int Pending { get; set; }
    private string activity="starting";
    private long started;
    private readonly object bar=new();
    private Timer? ticker;
    private int footerHeight;
    internal void Activity(string next)
    {
        lock (bar)
        {
            if (next=="working" && activity!="waiting" && activity!="working") started=Stopwatch.GetTimestamp();
            activity=next;
            if (!Console.IsOutputRedirected && Identity!=null)
            {
                ticker??=new Timer(_=>PaintFooter(),null,TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(1));
                PaintFooter();
            }
        }
    }
    private void PaintFooter()
    {
        lock (bar)
        {
            if (ticker==null || stopping.IsCancellationRequested) return;
            try
            {
                int height=Console.WindowHeight, width=Width();
                if (height<6) return;
                var state=activity switch {"reading"=>"查看中","working"=>"工作中","waiting"=>"等待审批","idle"=>"待命",_=>"开机中"};
                var timer=activity=="working" && started!=0 ? $" {Stopwatch.GetElapsedTime(started):mm\\:ss}" : "";
                string effort=Selected("reasoning_effort","");
                var fields=new[]{Identity,engine,Selected("model","默认"),effort,Approval(),size>0?Usage():null,state+timer,"待收 "+Pending};
                var line=new StringBuilder();
                foreach (var rune in Clean(string.Join(" · ",fields.Where(x=>!string.IsNullOrEmpty(x)))).EnumerateRunes())
                {
                    if ((width-=Cells(rune))<0) break;
                    line.Append(rune);
                }
                string region=height==footerHeight ? "" : $"\x1b[1;{height-1}r";
                footerHeight=height;
                Console.Write($"\u001b7{region}\x1b[{height};1H\x1b[2K{Muted}{line}{Reset}\u001b8");
            }
            catch (IOException) { }
        }
    }
    public void Dispose()
    {
        lock (bar)
        {
            ticker?.Dispose();ticker=null;
            if (footerHeight>0) Console.Write($"\u001b7\x1b[r\x1b[{footerHeight};1H\x1b[2K\u001b8");
        }
    }
    internal string? Current(string key) => (string?)Option(key)?["currentValue"];
    private JsonArray config=[];
    private readonly Dictionary<string,long> tools=new();
    private ITerminalBalance? lastBalance;
    private int turns,toolCount,thoughtChars;
    private bool thoughtOpen,atLineStart;
    private string thoughtMode="on";
    private long used,size;
    private readonly Task<ITerminalBalance?> openingBalance=extension?.FetchBalance(cwd,stopping) ?? Task.FromResult<ITerminalBalance?>(null);
    private Task<ITerminalBalance?>? latestBalance;
    private const string Muted="\x1b[90m",Reset="\x1b[0m";
    private const string Help="/model [编号或 ID]   /effort 或 /reasoning [档位]   /approval ask|auto\n/balance 或 /usage   /thought on|compact|off   /clear   /help   /exit 或 /quit\nCtrl+C 中断当前生成；选择菜单直接回车返回。";

    internal void Config(JsonNode? options)
    {
        if (options is not JsonArray list) return;
        config=list;
        OptionsChanged?.Invoke(Current("model"),Current("reasoning_effort"),Selected("model",""),null);
    }

    private sealed record Choice(string Value,string Name,string? Group);
    private JsonNode? Option(string key) => config.FirstOrDefault(o=>(string?)o?["id"]==key) ??
        config.FirstOrDefault(o=>(string?)o?["category"]==(key=="reasoning_effort" ? "thought_level" : key));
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

    internal bool Matches(string key,string value) => Current(key)==value ||
        Choices(Option(key)).Any(choice=>choice.Value==Current(key) && choice.Name.Equals(value,StringComparison.OrdinalIgnoreCase));
    internal void ResetSession(JsonNode? options)
    {
        config=[]; Menu=null; used=size=0; turns=toolCount=0;
        Config(options);
    }
    internal async Task Select(IPlatformTerminalDriver rpc,string session,string key,string value,CancellationToken ct)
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
            var result=await rpc.Request("session/set_config_option",new {sessionId=session,configId=(string?)option?["id"] ?? key,value=match.Value},ct);
            Config(result["configOptions"]);
            Console.WriteLine("✓ "+Selected(key,match.Name));
        }
        catch (EngineRpcError) { Console.WriteLine("Harness 未接受该选项，请重新打开菜单。"); }
    }

    internal async Task<bool> Command(string text,IPlatformTerminalDriver rpc,string session,CancellationToken ct)
    {
        var words=text.Trim().Split((char[]?)null,2,StringSplitOptions.RemoveEmptyEntries);
        if (Menu is string menu)
        {
            Menu=null;
            if (words.Length==0) return true;
            if (!text.TrimStart().StartsWith('/'))
            {
                string value=text.Trim();
                if (menu is "commands" or "session")
                {
                    if (int.TryParse(value,out int index))
                    {
                        if (index<1 || index>menuItems.Length) { Console.WriteLine("编号超出范围。"); return true; }
                        value=menuItems[index-1];
                    }
                    if (menu=="commands")
                    {
                        if (menuItems.Contains(value)) return await Command(value,rpc,session,ct);
                    }
                    else if (SessionCommand!=null) await SessionCommand("resume",value);
                }
                else await Select(rpc,session,menu,value,ct);
                return true;
            }
        }
        string arg=words.Length==2 ? words[1].Trim() : "";
        switch (words[0].ToLowerInvariant())
        {
            case "/exit": case "/quit": return false;
            case "/": CommandMenu(); break;
            case "/help": Console.WriteLine(Help+"\n/session [编号或 ID]   /new   /fork   /rename 标题   /status   /inbox   /native"); break;
            case "/status": Idle(); break;
            case "/session": case "/resume": case "/new": case "/fork": case "/rename": case "/native": case "/inbox":
                if (SessionCommand!=null) await SessionCommand(words[0][1..].ToLowerInvariant(),arg);
                break;
            case "/clear": Console.Write("\x1b[2J\x1b[H"); Welcome(); break;
            case "/balance": case "/usage":
                if (extension==null) { Console.WriteLine("上下文 "+Usage()+" · 账户额度见窗格顶栏"); break; }
                RefreshBalance();
                var balance=await latestBalance!;
                Console.WriteLine("账户余额 "+(balance?.Summary??"--")+" · 本次 "+Spent(balance)+"（按账户同期余额变化统计）");
                Console.WriteLine($"上下文 {Usage()} · 本次 {turns} 轮 · 工具调用 {toolCount} 次");
                break;
            case "/approval":
                if (arg is "ask" or "auto")
                {
                    if (engine is "codex" or "traecli")
                    {
                        try { await rpc.Request("session/set_approval",new {sessionId=session,policy=arg=="auto"?"never":"on-request"},ct); }
                        catch (EngineRpcError) { Console.WriteLine("引擎未接受新的审批策略。"); return true; }
                    }
                    AutoApprove=arg=="auto";
                    OptionsChanged?.Invoke(null,null,null,arg);
                }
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

    private string EffortLabel() => Choices(Option("reasoning_effort")).Any() ? " · 思考 "+Selected("reasoning_effort","默认") : "";
    private string Approval()=>AutoApprove ? "自动" : "询问";
    private static string Clean(string? text)=>new((text??"").Where(c=>!char.IsControl(c)).ToArray());
    private static int Width()
    {
        try { int w=Console.WindowWidth; return w>0 ? Math.Clamp(w-1,12,100) : 80; }
        catch (IOException) { return 80; }
    }
    internal static int Cells(Rune r)=>r.Value>=0x1100 && (r.Value<=0x115f || r.Value>=0x2e80 && r.Value<=0xa4cf ||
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
        Row(engine=="dsh" ? "DeepSeek Harness (dsh)" : engine+" · 平台终端");
        Row($"模型 {Selected("model","默认")}{EffortLabel()}  ·  审批 {Approval()}");
        var balance=Balance();
        if (extension!=null) Row("余额 "+(balance==null ? "--" : balance.Money(balance.Total)+" "+balance.Currency));
        Row("协作 ff_collab MCP · CLI 备用");
        Row("目录 "+cwd);
        Row("/model   /effort   /approval   /balance   /thought   /help");
        Console.WriteLine(Muted+"╰"+new string('─',width-2)+"╯"+Reset);
    }

    private string Usage()=>size>0 ? $"{used:N0}/{size:N0} ({(double)used/size:P1})" : "--";
    private string Spent(ITerminalBalance? current)=> current!=null && openingBalance.IsCompletedSuccessfully &&
        openingBalance.Result is {} start && start.Currency==current.Currency
        ? current.Money(Math.Max(0,start.Total-current.Total)) : "--";
    private ITerminalBalance? Balance()
    {
        var request=latestBalance??openingBalance;
        if (request.IsCompletedSuccessfully) lastBalance=request.Result;
        return lastBalance;
    }
    private void RefreshBalance()
    {
        Balance();
        latestBalance=extension?.FetchBalance(cwd,stopping) ?? Task.FromResult<ITerminalBalance?>(null);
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
        if (Identity!=null) Console.WriteLine(Muted+Identity+" · 待命 · 待收 "+Pending+Reset);
        string money=balance==null ? "--" : balance.Money(balance.Total)+" "+balance.Currency;
        var usageColor=size>0 && (double)used/size>.95 ? "\x1b[31m" : size>0 && (double)used/size>.8 ? "\x1b[33m" : "";
        var moneyColor=balance!=null && (!balance.Available || balance.Currency=="CNY" && balance.Total<5) ? "\x1b[31m" : "\x1b[33m";
        Console.WriteLine(Muted+new string('─',Width())+Reset);
        Console.WriteLine($"\x1b[32m●{Reset} \x1b[36m{Selected("model","默认")}{Reset}{EffortLabel()} · 审批 {Approval()}"+(size>0 ? $" · 上下文 {usageColor}{Usage()}{Reset}" : ""));
        if (extension!=null) Console.WriteLine($"本次 {Spent(balance)} · 余额 {moneyColor}{money}{Reset}");
        Console.Write($"\x1b[1m{engine} >\x1b[0m ");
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
