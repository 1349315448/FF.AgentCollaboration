using System.Text;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Engines;

internal sealed class PlatformTerminalTui(string engine,string cwd,string approval,CancellationToken stopping,IPlatformTerminalExtension? extension)
{
    internal string ApprovalChoice {get;private set;}=approval;
    internal bool AutoApprove => ApprovalChoice=="auto";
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
        commands.AddRange(["/session","/new","/fork","/approval","/thought","/trace","/status","/inbox","/clear"]);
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
    internal Action<EngineProtocolError>? EngineError { get; set; }
    private volatile string activity="starting";
    private readonly object bar=new();
    private PlatformTurnDisplay? display;
    internal PlatformTurnDisplay Turn => display??=new(bar,StatusChanged);
    internal bool IsIdle => activity=="idle";
    internal bool IsWorking => activity=="working";
    internal void Activity(string next) => activity=next;
    internal Action? StatusChanged { get; init; }
    internal Func<bool>? CanSteer { get; set; }
    private PlatformApproval? permission;
    private (string? Phase,string? Detail) connection;
    internal void SetApproval(PlatformApproval? value)
    {
        lock (bar) permission=value;
        StatusChanged?.Invoke();
    }
    internal void ConnectionStatus(string? phase,string? detail=null)
    {
        lock (bar) connection=(phase,detail);
        StatusChanged?.Invoke();
    }
    internal PlatformTerminalStatus Status()
    {
        var snapshot=config;
        bool hasModels=Choices(OptionIn(snapshot,"model")).Skip(1).Any();
        bool hasEfforts=Choices(OptionIn(snapshot,"reasoning_effort")).Skip(1).Any();
        lock (bar)
            return new(connection.Phase??Turn.Phase,connection.Phase==null?Turn.Detail:connection.Detail,
                Turn.ToolCount,used,size,permission,IsWorking && CanSteer?.Invoke()==true,hasModels,hasEfforts);
    }
    internal string? Current(string key) => (string?)Option(key)?["currentValue"];
    internal PlatformTerminalOptions OptionMenu()
    {
        var snapshot=config;
        var modelOpt=OptionIn(snapshot,"model");
        var effortOpt=OptionIn(snapshot,"reasoning_effort");
        return new(
            (string?)modelOpt?["currentValue"],
            VisibleChoices(modelOpt,model:true),
            (string?)effortOpt?["currentValue"],
            VisibleChoices(effortOpt,model:false),
            ApprovalChoice);
    }
    private volatile JsonArray config=[];
    private volatile JsonObject? legacyModes;
    private ITerminalBalance? lastBalance;
    private int turns,toolCount;
    private long used,size;
    private readonly Task<ITerminalBalance?> openingBalance=extension?.FetchBalance(cwd,stopping) ?? Task.FromResult<ITerminalBalance?>(null);
    private Task<ITerminalBalance?>? latestBalance;
    private const string Muted="\x1b[90m",Reset="\x1b[0m";
    private string ApprovalChoices => engine is "codex" or "traecli" ? "auto|never" : "ask|auto";
    private string Help => "/model [编号或 ID]   /effort 或 /reasoning [档位]   /approval "+ApprovalChoices+"\n/balance 或 /usage   /thought compact|on|off   /trace [轮次]\n/session   /new   /fork   /inbox   /clear   /help   /exit\nCtrl+O 展开执行详情，Ctrl+C 中断；选择菜单直接回车返回。";

    internal void Config(JsonNode? options, JsonObject? modes=null)
    {
        if (modes!=null) legacyModes=modes;
        if (options is not JsonArray list || !ValidSelections(list)) return;
        config=list;
        OptionsChanged?.Invoke(Current("model"),Current("reasoning_effort"),Selected("model",""),null);
        StatusChanged?.Invoke();
    }

    private sealed record Choice(string Value,string Name,string? Group);
    private JsonNode? Option(string key) => OptionIn(config,key);
    private static JsonNode? OptionIn(JsonArray list,string key) => list.FirstOrDefault(o=>(string?)o?["id"]==key) ??
        list.FirstOrDefault(o=>(string?)o?["category"]==(key=="reasoning_effort" ? "thought_level" : key));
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

    private static bool ValidSelections(JsonArray list) => ValidSelection(list,"model") && ValidSelection(list,"reasoning_effort");

    private static bool ValidSelection(JsonArray list,string key)
    {
        var current=OptionIn(list,key)?["currentValue"];
        return current==null || EngineProtocolError.Field(current) is { } id && PlatformOptionText.ValidId(id,key=="model");
    }

    private static string OptionLabel(string text,int limit) => PlatformErrorText.Limit(Clean(PlatformOptionText.Redact(text)),limit);

    private static PlatformOptionChoice[] VisibleChoices(JsonNode? option,bool model) => Choices(option)
        .Where(choice=>PlatformOptionText.ValidId(choice.Value,model))
        .Select(choice=>new PlatformOptionChoice(choice.Value,OptionLabel(choice.Name,240),
            choice.Group==null ? null : OptionLabel(choice.Group,120))).ToArray();

    private string Selected(string key,string fallback)
    {
        var option=Option(key);
        var choice=Choices(option).FirstOrDefault(x=>x.Value==(string?)option?["currentValue"]);
        return choice==null ? fallback : OptionLabel(choice.Name,240);
    }

    private static bool MatchesIn(JsonArray? list,string key,string value)
    {
        if (list==null) return false;
        var option=OptionIn(list,key);
        string? current=(string?)option?["currentValue"];
        return current==value || Choices(option).Any(choice=>choice.Value==current && ChoiceMatches(choice,key,value));
    }

    private static bool ChoiceMatches(Choice choice,string key,string value) =>
        choice.Name.Equals(value,StringComparison.OrdinalIgnoreCase) ||
        (key=="model" && choice.Group!=null && choice.Value==System.Text.Json.JsonSerializer.Serialize(new[]{choice.Group,value}));

    private sealed record Selection(bool Confirmed,JsonNode? Config,string? Notice=null,EngineProtocolError? Error=null);

    private static async Task<Selection> SelectOption(
        IPlatformTerminalDriver rpc,string session,JsonNode? configNode,string key,string value,CancellationToken ct,JsonArray? qwenModels=null)
    {
        var list=configNode as JsonArray;
        var option=list==null ? null : OptionIn(list,key);
        var choices=Choices(option).ToArray();
        if (choices.Length==0) return new(false,null,key=="model" ? "当前会话未提供模型菜单。" : "当前模型未提供推理档位。");
        var match=choices.FirstOrDefault(x=>x.Value==value);
        if (match==null && int.TryParse(value,out int n) && n>=1 && n<=choices.Length) match=choices[n-1];
        bool ambiguous=false;
        if (match==null)
        {
            var candidates=choices.Where(x=>ChoiceMatches(x,key,value)).ToArray();
            if (candidates.Length==1) match=candidates[0];
            ambiguous=candidates.Length>1;
        }
        if (match==null && key=="model" && qwenModels!=null)
        {
            static string BaseId(string id) => id.EndsWith("(openai)",StringComparison.OrdinalIgnoreCase) ? id[..^8] : id;
            var routes=qwenModels.Where(model=>(string?)model?["_meta"]?["baseModelId"] is { } alias &&
                    BaseId(alias).Equals(BaseId(value),StringComparison.OrdinalIgnoreCase))
                .Select(model=>(string?)model?["modelId"]).ToHashSet(StringComparer.Ordinal);
            var candidates=choices.Where(choice=>routes.Contains(choice.Value)).ToArray();
            match=candidates.Length==1 ? candidates[0] : candidates.FirstOrDefault(choice=>choice.Value==(string?)option?["currentValue"]);
        }
        if (match==null)
            return new(false,null,ambiguous ? "有多个同名选项，请从菜单选择。" :
                key=="model" ? "当前会话未包含该模型，请刷新列表或重启窗格。" : "当前模型不支持所选推理档位，请重新选择。");
        if (!PlatformOptionText.ValidId(match.Value,key=="model")) return new(false,null,"引擎返回的选项标识无效。");
        if (match.Value==(string?)option?["currentValue"]) return new(true,null);
        try
        {
            var result=await rpc.Request("session/set_config_option",new {sessionId=session,configId=(string?)option?["id"] ?? key,value=match.Value},ct);
            var nextConfig=result["configOptions"] as JsonArray;
            bool valid=nextConfig!=null && ValidSelections(nextConfig);
            bool driverConfirmed=result["configurationConfirmed"] is null ||
                result["configurationConfirmed"] is JsonValue flag && flag.TryGetValue<bool>(out bool committed) && committed;
            bool confirmed=driverConfirmed && valid && MatchesIn(nextConfig,key,match.Value);
            string? actual=nextConfig==null ? null : EngineProtocolError.Field(OptionIn(nextConfig,key)?["currentValue"]);
            string safe=actual==null || actual.StartsWith('[') && !PlatformOptionText.ValidId(actual,key=="model")
                ? "" : OptionLabel(actual,160);
            return new(confirmed,confirmed ? nextConfig : null,confirmed ? "✓ "+OptionLabel(match.Name,240) :
                safe.Length==0 ? "引擎未确认该选项。当前值未返回。" : "引擎未确认该选项。当前值："+safe);
        }
        catch (EngineRpcError error) { return new(false,null,Error:error.ProtocolError); }
    }

    internal async Task<(bool Confirmed,JsonNode? Config)> TrySelectOption(
        IPlatformTerminalDriver rpc,string session,JsonNode? configNode,string key,string value,CancellationToken ct,JsonArray? qwenModels=null)
    {
        var selection=await SelectOption(rpc,session,configNode,key,value,ct,qwenModels);
        if (selection.Error is { } error) EngineError?.Invoke(error);
        return (selection.Confirmed,selection.Confirmed ? selection.Config ?? configNode : configNode);
    }
    internal void ResetSession(JsonNode? options, JsonObject? modes=null)
    {
        config=[]; legacyModes=modes; Menu=null; used=size=0; turns=toolCount=0;
        Turn.ResetSession();
        Config(options, modes);
        StatusChanged?.Invoke();
    }
    internal async Task<(bool Confirmed,string? Notice,EngineProtocolError? Error)> Select(
        IPlatformTerminalDriver rpc,string session,string key,string value,CancellationToken ct)
    {
        Selection selection;
        try { selection=await SelectOption(rpc,session,config,key,value,ct); }
        catch (WorkbenchError failure) { selection=new(false,null,Error:new(failure.Message,null)); }
        if (selection.Confirmed) Config(selection.Config);
        if (selection.Notice!=null) Console.WriteLine(selection.Notice);
        if (selection.Error is { } error) EngineError?.Invoke(error);
        return (selection.Confirmed,selection.Notice,selection.Error);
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
            case "/status": ShowStatus(); break;
            case "/reconnect":
                if (SessionCommand!=null) await SessionCommand("reconnect","");
                break;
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
                if (arg is "ask" or "auto" || (arg=="never" && engine is "codex" or "traecli"))
                {
                    if (engine is "codex" or "traecli")
                    {
                        try { await rpc.Request("session/set_approval",new {sessionId=session,policy=StartupApproval.CodexPolicy(arg)},ct); }
                        catch (EngineRpcError error) { EngineError?.Invoke(error.ProtocolError); return true; }
                    }
                    else if (engine is "qwen" or MiniMaxEngine.Id)
                    {
                        try
                        {
                            if (engine == MiniMaxEngine.Id)
                            {
                                if (await PlatformAcpMode.SyncMiniMaxApproval(rpc, session, config, arg == "auto", ct) is JsonArray next)
                                    config = next;
                            }
                            else
                            {
                                var synced=await PlatformAcpMode.SyncQwenApproval(rpc,session,config,legacyModes,arg=="auto",ct);
                                if (synced.Config is JsonArray nextConfig) config=nextConfig;
                                if (synced.LegacyModes!=null) legacyModes=synced.LegacyModes;
                            }
                        }
                        catch (WorkbenchError error)
                        {
                            Console.WriteLine(error.Message);
                            return true;
                        }
                        catch (EngineRpcError error) { EngineError?.Invoke(error.ProtocolError); return true; }
                    }
                    ApprovalChoice=arg;
                    OptionsChanged?.Invoke(null,null,null,arg);
                }
                Console.WriteLine($"审批 {Approval()}   /approval {ApprovalChoices}");
                break;
            case "/thought":
                if (arg is "on" or "compact" or "off") Turn.Mode=arg;
                Console.WriteLine($"思考显示 {Turn.Mode}   /thought on|compact|off");
                break;
            case "/trace": Turn.ShowTrace(arg); break;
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
                    if (c.Group!=group) { group=c.Group; Console.WriteLine(Muted+OptionLabel(group??"",120)+Reset); }
                    Console.WriteLine($" {i+1,2}  {OptionLabel(c.Name,240)} {(c.Value==(string?)opt?["currentValue"] ? "✓" : "")}");
                }
                Menu=key;
                Console.WriteLine("输入编号或 ID，回车取消。");
                break;
            default: Console.WriteLine("未知本地命令，输入 /help 查看可用命令。"); break;
        }
        return true;
    }

    private string EffortLabel() => Choices(Option("reasoning_effort")).Any() ? " · 思考 "+Selected("reasoning_effort","默认") : "";
    private string Approval()=>engine is "codex" or "traecli"
        ? (ApprovalChoice=="never" ? "禁止弹窗（越界直拒）" : "自动（沙箱内）")
        : AutoApprove ? "自动" : "询问";
    private static string Clean(string? text)=>new((text??"").Where(c=>!char.IsControl(c)).ToArray());
    internal static int Width()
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
    internal void Idle(bool showStandaloneDetails)
    {
        if (showStandaloneDetails) ShowStatus();
        Console.Write($"\x1b[1m{engine} >\x1b[0m ");
    }

    private void ShowStatus()
    {
        var balance=Balance();
        string money=balance==null ? "--" : balance.Money(balance.Total)+" "+balance.Currency;
        Console.WriteLine(Muted+new string('─',Width())+Reset);
        Console.WriteLine($"\x1b[32m●{Reset} \x1b[36m{Selected("model","默认")}{Reset}{EffortLabel()} · 审批 {Approval()}"+(size>0 ? $" · 上下文 {Usage()}" : ""));
        if (extension!=null) Console.WriteLine($"本次 {Spent(balance)} · 余额 {money}");
    }

    internal void Finished(string? error=null)
    {
        Turn.Finish(error); toolCount+=Turn.ToolCount; turns++;
        RefreshBalance();
    }
    internal void UpdateUsage(JsonNode? update)
    {
        if ((long?)update?["used"] is long u && u>=0 && (long?)update?["size"] is long s && s>0)
        {
            lock (bar) (used,size)=(u,s);
            StatusChanged?.Invoke();
        }
    }
}
