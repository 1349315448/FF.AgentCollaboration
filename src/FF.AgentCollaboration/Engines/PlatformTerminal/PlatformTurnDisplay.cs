using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed class PlatformTurnDisplay(object outputLock,Action? statusChanged)
{
    private const string Reset="\x1b[0m", Muted="\x1b[2m", Red="\x1b[31m";
    private sealed class Tool(string name,string input)
    {
        internal string Name=name, Input=input, Result="", Status="进行中";
        internal long Started=Stopwatch.GetTimestamp();
        internal TimeSpan Elapsed;
        internal bool Failed;
    }

    private sealed class Trace
    {
        internal readonly StringBuilder Thought=new();
        internal readonly Dictionary<string,Tool> Tools=new();
        internal readonly List<string> Approvals=[];
    }

    private Trace trace=new();
    private readonly List<Trace> recent=[];
    private long thoughtStarted;
    private TimeSpan thoughtElapsed;
    private int summaryTools, summaries;
    private bool verboseThought, atLineStart=true, history, answering;
    private bool hasAnswer;
    private PlatformTurnNotice? errorNotice;
    internal PlatformTranscriptWriter? Transcript { get; set; }
    internal string Mode { get; set; }="compact";
    internal int ToolCount => trace.Tools.Count;
    internal string? Phase { get; private set; }
    internal string? Detail { get; private set; }

    private void SetStatus(string? phase,string? detail=null)
    {
        if (history) return;
        Phase=phase;
        Detail=detail is {Length:>240} ? detail[..239]+"…" : detail;
        statusChanged?.Invoke();
    }

    internal void Begin(bool replay=false)
    {
        lock (outputLock)
        {
            trace=new Trace();
            errorNotice=null;
            Transcript?.Begin(replay);
            history=replay;
            thoughtElapsed=TimeSpan.Zero;
            thoughtStarted=0;
            summaryTools=summaries=0;
            atLineStart=true;
            hasAnswer=answering=false;
            SetStatus("requesting");
        }
    }

    internal void Thought(string text)
    {
        if (text.Length==0) return;
        lock (outputLock)
        {
            BreakAnswer();
            if (thoughtStarted==0) thoughtStarted=Stopwatch.GetTimestamp();
            trace.Thought.Append(text);
            errorNotice=null;
            Transcript?.Thought(text);
            if (history) return;
            if (Mode=="off") { SetStatus("working"); return; }
            var tail=trace.Thought.ToString(Math.Max(0,trace.Thought.Length-260),Math.Min(260,trace.Thought.Length)).TrimEnd();
            int boundary=tail.TrimEnd('。','！','？','!','?', '.', '\n').LastIndexOfAny(['。','！','？','!','?','\n']);
            SetStatus("thinking",string.Join(" ",tail[(boundary+1)..].Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)));
            if (Mode=="on")
            {
                if (!verboseThought) { Console.WriteLine(Muted+"思考过程"+Reset); verboseThought=true; }
                Console.Write(Muted+text+Reset);
                atLineStart=text.EndsWith('\n');
                return;
            }
        }
    }

    internal void ToolChanged(string? id,string name,string detailText,string? status,string? kind,string? server,JsonNode? rawInput,string? input,string? output,Func<string,string> safe)
    {
        lock (outputLock)
        {
            BreakAnswer();
            EndThinking();
            id??="tool-"+trace.Tools.Count;
            errorNotice=null;
            Transcript?.Tool(id,name,status,kind,server,rawInput,input,output,safe);
            if (!trace.Tools.TryGetValue(id,out var tool))
            {
                tool=new Tool(name,detailText);
                trace.Tools.Add(id,tool);
            }
            else if (status is not ("completed" or "failed"))
            {
                if (name!="工具调用") tool.Name=name;
                if (detailText.Length>0) tool.Input=detailText;
            }
            if (status is "completed" or "failed")
            {
                tool.Failed=status=="failed";
                tool.Status=tool.Failed ? "失败" : "完成";
                tool.Elapsed=history ? TimeSpan.Zero : Stopwatch.GetElapsedTime(tool.Started);
                tool.Result=detailText;
                // A tool may finalize after an earlier partial answer already folded its segment.
                if (tool.Failed && summaryTools==trace.Tools.Count)
                {
                    Console.WriteLine(Red+Fit("✗ "+tool.Name+" · "+tool.Result)+Reset);
                }
            }
            var active=trace.Tools.Values.LastOrDefault(item=>item.Status=="进行中");
            SetStatus(active==null?"working":"tool",active?.Name);
        }
    }

    internal void AutoApproved(string description)
    {
        lock (outputLock)
        {
            trace.Approvals.Add(description);
            errorNotice=null;
            Transcript?.Approval("自动允许 · "+description);
        }
    }

    internal void Approval(string description)
    {
        lock (outputLock) { errorNotice=null; Transcript?.Approval(description); }
    }
    internal void Input(PlatformTurnInput input) { lock (outputLock) Transcript?.Input(input); }
    internal void Marker(string kind,string text) { lock (outputLock) Transcript?.Marker(kind,text); }
    internal long TranscriptTurn { get { lock (outputLock) return Transcript?.TurnId??0; } }
    internal void Origin(long turn,string[] ids,bool pending=false,bool hide=false,bool initial=false)
    { lock(outputLock) Transcript?.Origin(turn,ids,pending,hide,initial); }
    internal void InputDuringTurn(long turn,PlatformTurnInput input) { lock (outputLock) Transcript?.Steer(turn,input); }

    internal void Answer(string text)
    {
        if (text.Length==0) return;
        lock (outputLock)
        {
            errorNotice=null;
            Transcript?.Answer(text);
            if (!answering)
            {
                Summarize();
                SetStatus("working");
                answering=hasAnswer=true;
            }
            Console.Write(text);
            atLineStart=text.EndsWith('\n');
        }
    }

    internal void Pause()
    {
        lock (outputLock) { EndThinking(); SetStatus(null); BreakAnswer(); }
    }

    internal void Pause(Action write)
    {
        lock (outputLock) { EndThinking(); BreakAnswer(); write(); }
    }

    internal void ErrorNotice(string text,bool turnScoped=false,bool willRetry=false)
    {
        lock (outputLock)
        {
            if (turnScoped)
            {
                var issue=new PlatformTurnNotice(text,willRetry);
                if (errorNotice==issue) return;
                errorNotice=issue;
                Transcript?.ErrorNotice(issue);
            }
            else Transcript?.Marker("error",text);
            EndThinking();
            BreakAnswer();
            Console.WriteLine(Red+(willRetry ? "引擎正在重试" : "引擎错误")+Reset+" · "+text);
        }
    }

    internal void Finish(string? error=null)
    {
        lock (outputLock)
        {
            Transcript?.Finish(error);
            Summarize();
            BreakAnswer();
            if (error!=null)
                Console.WriteLine(Red+"本轮未完成"+Reset+(errorNotice?.Text==error ? "" : " · "+error));
            if (trace.Thought.Length>0 || trace.Tools.Count>0 || trace.Approvals.Count>0)
            {
                recent.Add(trace);
                if (recent.Count>10) recent.RemoveAt(0);
            }
            SetStatus(null);
        }
    }

    internal void ResetSession()
    {
        lock (outputLock)
        {
            recent.Clear();
            Transcript?.Reset();
        }
    }

    internal void ShowTrace(string argument)
    {
        lock (outputLock)
        {
            if (recent.Count==0) { Console.WriteLine("当前会话没有可展开的执行详情。"); return; }
            int index=recent.Count;
            if (argument.Length>0 && (!int.TryParse(argument,out index) || index<1 || index>recent.Count))
            { Console.WriteLine($"请输入 1–{recent.Count} 之间的轮次编号。"); return; }
            Console.WriteLine($"执行详情 {index}/{recent.Count}");
            var item=recent[index-1];
            if (item.Thought.Length>0) Console.WriteLine(Muted+"思考过程"+Reset+"\n"+item.Thought);
            foreach (var tool in item.Tools.Values)
            {
                Console.WriteLine((tool.Failed?Red:Muted)+$"{tool.Name} · {tool.Status}"+(tool.Elapsed>TimeSpan.Zero?$" · {tool.Elapsed.TotalSeconds:F1}s":"")+Reset);
                if (tool.Input.Length>0) Console.WriteLine("  参数 "+tool.Input);
                if (tool.Result.Length>0) Console.WriteLine("  结果 "+tool.Result);
            }
            foreach (var approval in item.Approvals) Console.WriteLine(Muted+"  ✓ [自动审批] "+approval+Reset);
        }
    }

    private void BreakAnswer()
    {
        if (!answering) return;
        if (!atLineStart) Console.WriteLine();
        atLineStart=true;
        answering=false;
    }

    private void EndThinking()
    {
        if (thoughtStarted!=0)
        {
            if (!history) thoughtElapsed+=Stopwatch.GetElapsedTime(thoughtStarted);
            thoughtStarted=0;
        }
        if (verboseThought)
        {
            if (!atLineStart) Console.WriteLine();
            verboseThought=false;
            atLineStart=true;
        }
    }

    private void Summarize()
    {
        EndThinking();
        int count=trace.Tools.Count-summaryTools;
        var failures=trace.Tools.Values.Skip(summaryTools).Where(tool=>tool.Failed).ToArray();
        var parts=new List<string>();
        if (trace.Thought.Length>summaries && (history || Mode!="off"))
            parts.Add(history?"已折叠思考":$"已思考 {Math.Max(1,(int)Math.Ceiling(thoughtElapsed.TotalSeconds))}s");
        if (count>0) parts.Add($"调用 {count} 次工具");
        if (parts.Count==0 && trace.Approvals.Count>0 && !hasAnswer) parts.Add("已自动处理审批");
        if (failures.Length>0)
        {
            var failed=failures[0];
            string fault=$"✗ {failures.Length} 项失败 · {failed.Name}"+(failed.Result.Length==0?"":" · "+failed.Result);
            Console.WriteLine(Red+Fit(fault+" · "+string.Join(" · ",parts))+Reset);
        }
        else if (parts.Count>0)
            Console.WriteLine(Muted+Fit("▸ "+string.Join(" · ",parts)+" · Ctrl+O /trace")+Reset);
        summaryTools=trace.Tools.Count;
        summaries=trace.Thought.Length;
        thoughtElapsed=TimeSpan.Zero;
    }

    private static string Fit(string text)
    {
        int available=PlatformTerminalTui.Width();
        var output=new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            int cells=PlatformTerminalTui.Cells(rune);
            if (available<cells)
            {
                if (available>0) output.Append('…');
                break;
            }
            output.Append(rune);
            available-=cells;
        }
        return output.ToString();
    }

}
