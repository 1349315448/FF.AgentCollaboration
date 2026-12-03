using System.Text;
using System.Threading.Channels;

namespace FF.AgentCollaboration.Engines;

internal sealed class PlatformKeyboard : IDisposable
{
    private const int EscapeSequenceWaitMs=75;
    private readonly Channel<string> lines=Channel.CreateUnbounded<string>(new(){SingleReader=true,SingleWriter=true});
    private readonly Func<int> choices;
    private readonly Action escape;
    private readonly Func<bool> canTrace;
    private readonly object draftGate=new();
    private readonly WindowsPlatformInput? windowsInput;
    private Action? repaintDraft;
    private TaskCompletionSource<(string? Value,bool Ui)>? approval;
    internal Action? Reconnect { get; set; }
    internal Func<string,Action,bool>? BusySubmit { get; set; }

    internal async Task<(string? Value,bool Ui)> Approval(TaskCompletionSource<(string? Value,bool Ui)> answer,CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref approval,answer,null)!=null) throw new IOException("已有待处理的审批");
        try { return await answer.Task.WaitAsync(ct); }
        finally { Interlocked.CompareExchange(ref approval,null,answer); }
    }
    internal PlatformKeyboard(Func<int> choices,Action escape,Func<bool> canTrace,CancellationToken stop)
    {
        this.choices=choices; this.escape=escape; this.canTrace=canTrace;
        if (!Console.IsInputRedirected)
        {
            if (OperatingSystem.IsWindows()) windowsInput=new WindowsPlatformInput();
            Console.Write("\x1b[?2004h");
            _=Task.Run(()=>ReadKeys(stop),CancellationToken.None);
        }
    }

    public void Dispose()
    {
        if (!Console.IsInputRedirected) Console.Write("\x1b[?2004l");
        windowsInput?.Dispose();
    }
    internal async Task<string?> Read(CancellationToken ct)
    {
        if (Console.IsInputRedirected) return await Console.In.ReadLineAsync(ct);
        return await lines.Reader.WaitToReadAsync(ct) && lines.Reader.TryRead(out var line) ? line : null;
    }
    internal void ShowDraft()
    {
        lock (draftGate) repaintDraft?.Invoke();
    }
    private void ReadKeys(CancellationToken ct)
    {
        var draft=new StringBuilder();
        var history=new List<string>();
        int index=0, selection=0, cursor=0;
        string saved="";
        TaskCompletionSource<(string? Value,bool Ui)>? lastApproval=null;
        var answer=new StringBuilder();
        const string PasteEnd="\x1b[201~";
        var pasted=new StringBuilder();
        bool pasting=false;
        ConsoleKeyInfo? pending=null;
        void Paint()
        {
            if (!canTrace()) return;
            string text=draft.ToString();
            var glyphs=text.Replace('\n','↵').EnumerateRunes().ToArray();
            var widths=glyphs.Select(PlatformTerminalTui.Cells).ToArray();
            int lineCount=1+text.Count(c=>c=='\n');
            int caret=text[..cursor].EnumerateRunes().Count();
            int available=Math.Max(1,Console.WindowWidth-3);
            if (lineCount==1 && widths.Sum()<=available)
            {
                Draw(text,widths.Skip(caret).Sum());
                return;
            }

            string summary=$"[{lineCount}行·{glyphs.Length-lineCount+1}字] ";
            int budget=available-summary.EnumerateRunes().Sum(PlatformTerminalTui.Cells)-2;
            if (budget<0)
            {
                var clipped=new StringBuilder();
                foreach (var glyph in summary.EnumerateRunes())
                {
                    available-=PlatformTerminalTui.Cells(glyph);
                    if (available<0) break;
                    clipped.Append(glyph);
                }
                Draw(clipped.ToString().TrimEnd(),0);
                return;
            }
            // Keep the caret visible and let the other side use any spare cells.
            int start=caret, end=caret, left=0, right=0;
            while (start>0 && left+widths[start-1]<=budget/2) left+=widths[--start];
            while (end<glyphs.Length && left+right+widths[end]<=budget) right+=widths[end++];
            while (start>0 && left+right+widths[start-1]<=budget) left+=widths[--start];
            string visible=string.Concat(glyphs[start..end].Select(glyph=>glyph.ToString()));
            Draw(summary+(start>0?"…":"")+visible+(end<glyphs.Length?"…":""),right+(end<glyphs.Length?1:0));
        }
        static void Draw(string value,int back) =>
            Console.Write("\r\x1b[2K› "+value+(back>0?$"\x1b[{back}D":""));
        ConsoleKeyInfo ReadKey() => windowsInput?.Read() ?? Console.ReadKey(true);
        bool KeyAvailable() => windowsInput?.Available ?? Console.KeyAvailable;
        string ReadSequence(bool bracketAlreadyRead)
        {
            if (!bracketAlreadyRead)
            {
                if (!SpinWait.SpinUntil(KeyAvailable,EscapeSequenceWaitMs)) return "";
                var prefix=ReadKey();
                if (prefix.KeyChar is '\r' or '\n') return "line-break";
                if (prefix.KeyChar is not ('[' or 'O')) { pending=prefix; return ""; }
            }
            var sequence=new StringBuilder();
            while (sequence.Length<16 && SpinWait.SpinUntil(KeyAvailable,EscapeSequenceWaitMs))
            {
                char c=ReadKey().KeyChar;
                sequence.Append(c);
                if (c is >= '@' and <= '~') break;
            }
            return sequence.Length==0 ? "incomplete" : sequence.ToString();
        }
        int Previous(int i) => i > 1 && char.IsLowSurrogate(draft[i-1]) ? i-2 : Math.Max(i-1,0);
        int Next(int i) => i+1 < draft.Length && char.IsSurrogatePair(draft[i],draft[i+1]) ? i+2 : Math.Min(i+1,draft.Length);
        lock (draftGate) repaintDraft=()=>{ if (draft.Length>0) Paint(); };
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var key=pending ?? ReadKey();
                lock (draftGate)
                {
                    pending=null;
                    var prompt=Volatile.Read(ref approval);
                    if (pasting)
                    {
                        if (key.KeyChar=='\0') continue;
                        if (key.KeyChar=='[' && key.Modifiers.HasFlag(ConsoleModifiers.Alt)) pasted.Append('\x1b');
                        pasted.Append(key.KeyChar);
                        if (pasted.Length>=PasteEnd.Length && pasted.ToString(pasted.Length-PasteEnd.Length,PasteEnd.Length)==PasteEnd)
                        {
                            pasting=false;
                            if (prompt==null)
                            {
                                string text=string.Concat(pasted.ToString(0,pasted.Length-PasteEnd.Length).ReplaceLineEndings("\n")
                                    .Where(c=>!char.IsControl(c) || c is '\n' or '\t')).Replace("\t","    ");
                                draft.Insert(cursor,text);
                                cursor+=text.Length;
                                Paint();
                            }
                        }
                        continue;
                    }
                    bool escaped=key.Key==ConsoleKey.Escape || key.KeyChar=='\x1b';
                    bool altBracket=key.KeyChar=='[' && key.Modifiers.HasFlag(ConsoleModifiers.Alt);
                    if (escaped || altBracket)
                    {
                        string sequence=ReadSequence(altBracket);
                        if (sequence=="200~") { pasted.Clear(); pasting=true; continue; }
                        if (sequence=="line-break")
                        { if (prompt==null) { draft.Insert(cursor++,'\n'); Paint(); } continue; }
                        var mapped=sequence switch
                        {
                            "A" => ConsoleKey.UpArrow, "B" => ConsoleKey.DownArrow,
                            "C" => ConsoleKey.RightArrow, "D" => ConsoleKey.LeftArrow,
                            "H" or "1~" or "7~" => ConsoleKey.Home, "F" or "4~" or "8~" => ConsoleKey.End,
                            "3~" => ConsoleKey.Delete, _ => (ConsoleKey)0
                        };
                        if (mapped==0) { if (sequence.Length==0 && escaped) escape(); continue; }
                        key=new ConsoleKeyInfo('\0',mapped,false,false,false);
                    }
                    if (prompt!=null)
                    {
                        if (prompt!=lastApproval) { answer.Clear(); lastApproval=prompt; }
                        if (key.Key==ConsoleKey.Enter)
                        {
                            Console.WriteLine();
                            Interlocked.CompareExchange(ref approval,null,prompt);
                            prompt.TrySetResult((answer.ToString(),false));
                            if (draft.Length>0) Paint();
                        }
                        else if (key.Key==ConsoleKey.Backspace && answer.Length>0)
                        {
                            answer.Length--;
                            Console.Write("\b \b");
                        }
                        else if (!char.IsControl(key.KeyChar) && answer.Length<120) { answer.Append(key.KeyChar); Console.Write(key.KeyChar); }
                        continue;
                    }
                    if (key.KeyChar=='\x0f')
                    {
                        if (draft.Length==0 && choices()==0 && canTrace())
                        {
                            Console.Write("\r\x1b[2K");
                            lines.Writer.TryWrite("/trace");
                        }
                        continue;
                    }
                    if (key.Key==ConsoleKey.Enter)
                    {
                        if ((key.Modifiers & (ConsoleModifiers.Alt|ConsoleModifiers.Shift))!=0) { draft.Insert(cursor++,'\n'); Paint(); continue; }
                        var text=draft.ToString();
                        if (text.Length>0 && (history.Count==0 || history[^1]!=text))
                        {
                            history.Add(text);
                            if (history.Count>100) history.RemoveAt(0);
                        }
                        if (canTrace()) Console.Write("\r\x1b[2K");
                        if (!canTrace() && text.Trim().Equals("/reconnect",StringComparison.OrdinalIgnoreCase) && Reconnect!=null)
                            Reconnect();
                        else if (!canTrace() && !string.IsNullOrWhiteSpace(text) && BusySubmit?.Invoke(text,()=>lines.Writer.TryWrite(text))==true) { }
                        else lines.Writer.TryWrite(text);
                        draft.Clear(); cursor=0; index=history.Count; selection=0; saved="";
                    }
                    else if (key.Key is ConsoleKey.UpArrow or ConsoleKey.DownArrow)
                    {
                        int step=key.Key==ConsoleKey.UpArrow?-1:1, count=choices();
                        if (count>0)
                        {
                            selection=Math.Clamp(selection+step,1,count);
                            draft.Clear().Append(selection); cursor=draft.Length; Paint();
                        }
                        else
                        {
                            if (index==history.Count) saved=draft.ToString();
                            index=Math.Clamp(index+step,0,history.Count);
                            draft.Clear().Append(index==history.Count?saved:history[index]); cursor=draft.Length; Paint();
                        }
                    }
                    else
                    {
                        switch (key.KeyChar)
                        {
                            case '\x01': cursor=0; break;
                            case '\x05': cursor=draft.Length; break;
                            case '\x15': draft.Remove(0,cursor); cursor=0; break;
                            case '\x17':
                                int start=cursor;
                                while (start>0 && char.IsWhiteSpace(draft[start-1])) start--;
                                while (start>0 && !char.IsWhiteSpace(draft[start-1])) start=Previous(start);
                                draft.Remove(start,cursor-start); cursor=start;
                                break;
                            default:
                                switch (key.Key)
                                {
                                    case ConsoleKey.LeftArrow: cursor=Previous(cursor); break;
                                    case ConsoleKey.RightArrow: cursor=Next(cursor); break;
                                    case ConsoleKey.Home: cursor=0; break;
                                    case ConsoleKey.End: cursor=draft.Length; break;
                                    case ConsoleKey.Backspace:
                                        int left=Previous(cursor);
                                        draft.Remove(left,cursor-left); cursor=left;
                                        break;
                                    case ConsoleKey.Delete: draft.Remove(cursor,Next(cursor)-cursor); break;
                                    default:
                                        if (char.IsControl(key.KeyChar)) continue;
                                        draft.Insert(cursor++,key.KeyChar);
                                        break;
                                }
                                break;
                        }
                        Paint();
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { lines.Writer.TryComplete(e); }
        finally { lines.Writer.TryComplete(); }
    }
}
