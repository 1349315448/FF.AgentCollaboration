using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal static partial class PlatformTerminalHost
{
    private sealed partial class PaneRuntime
    {
        private sealed class PaneControls(PaneRuntime pane)
        {
            internal void Bind()
            {
                pane.tui.SessionCommand=async (action,value)=>{
                    try { await Apply(new(action,value)); }
                    catch (EngineRpcError error) { pane.display.ErrorNotice(pane.FormatError(error.ProtocolError)); }
                    catch (Exception e) when (e is WorkbenchError or IOException or OperationCanceledException or Microsoft.Data.Sqlite.SqliteException)
                    { Console.WriteLine(e is WorkbenchError ? e.Message : "引擎未确认操作，请核对当前会话"); }
                };
                pane.editor.Reconnect=()=>_=ReconnectFromKeyboard();
                pane.editor.BusySubmit=BusySubmit;
                if (pane.control!=null) _=PlatformTerminalControl.Listen(pane.control,Control,pane.stop.Token);
            }

            private bool BusySubmit(string text,Action enqueue)
            {
                if (pane.control==null || string.IsNullOrEmpty(pane.grant) || !Path.IsPathFullyQualified(pane.root ?? "") ||
                    pane.permissions.Pending || !pane.rpc.Connected || pane.reconnecting.CurrentCount==0) return false;
                if (pane.rpc.CanSteer)
                {
                    _=Task.Run(async ()=>{
                        if (!pane.steering.Wait(0)) { enqueue(); return; }
                        try
                        {
                            if (pane.permissions.Pending || !pane.rpc.CanSteer) { enqueue(); return; }
                            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(pane.stop.Token);
                            deadline.CancelAfter(TimeSpan.FromSeconds(4));
                            long activeTurn=pane.display.TranscriptTurn;
                            pane.display.Origin(activeTurn,[],hide:true);
                            await pane.rpc.Request("session/steer",new {sessionId=pane.session,prompt=new[]{new {type="text",text}}},deadline.Token);
                            pane.display.Pause(()=>ShowInput(null,null,text,0,false));
                            pane.display.InputDuringTurn(activeTurn,new(pane.Safe(Printable(text))));
                            pane.watch.Touch();
                        }
                        catch (EngineRpcError error)
                        {
                            pane.display.ErrorNotice(pane.FormatError(error.ProtocolError));
                            enqueue();
                        }
                        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
                        { enqueue(); }
                        finally { pane.steering.Release(); pane.tui.StatusChanged?.Invoke(); }
                    },pane.stop.Token);
                    return true;
                }
                if (pane.engine is "codex" or "traecli" || !AllowsKeyboardInterrupt()) return false;
                enqueue();
                pane.interrupt.Escape();
                return true;
            }

            private bool AllowsKeyboardInterrupt()
            {
                try
                {
                    using var db=pane.Database();
                    var window=db.Caller(pane.grant);
                    return window.SupportsImmediateReceive && window.ReceiveMode=="immediate";
                }
                catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException or WorkbenchError)
                {
                    System.Diagnostics.Trace.TraceWarning("Keyboard interruption setting unavailable: {0}",error.GetType().Name);
                    return false;
                }
            }

            private async Task ReconnectFromKeyboard()
            {
                try { await Control(new("reconnect")); }
                catch (Exception error) when (error is WorkbenchError or OperationCanceledException)
                { Console.WriteLine(error.Message); }
            }

            internal async Task ReconnectCancelledCodeBuddy()
            {
                // The old CodeBuddy process can cancel the next prompt even after acknowledging cancellation.
                if (pane.stop.IsCancellationRequested || !pane.reconnecting.Wait(0)) return;
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(pane.stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                try { await Reconnect(timeout.Token,keepIntroduction:true); }
                catch (WorkbenchError) { /* Reconnect reported the failure and left the next message queued. */ }
                finally { pane.reconnecting.Release(); }
            }

            private async Task Reconnect(CancellationToken ct,bool keepIntroduction=false)
            {
                pane.watch.Stop();
                pane.tui.ConnectionStatus("reconnecting","正在重连会话…");
                await pane.Activity("starting");
                Console.WriteLine();
                if (pane.rpc.Connected)
                {
                    Volatile.Write(ref pane.connectionReady,new(TaskCreationOptions.RunContinuationsAsynchronously));
                    pane.rpc.Disconnect();
                }
                try
                {
                    bool createdFresh=await pane.sessions.Reopen(pane.rpc,ct);
                    pane.tui.ConnectionStatus(null);
                    if (!keepIntroduction || createdFresh) pane.introduced=false;
                    string markerText=createdFresh ? "已新建会话" : "已原位重连会话";
                    Console.WriteLine($"\x1b[2m── {markerText} ──\x1b[0m");
                    pane.display.Marker("divider",markerText);
                }
                catch (Exception error) when (error is EngineRpcError or WorkbenchError or IOException or OperationCanceledException or JsonException)
                {
                    pane.tui.ConnectionStatus("disconnected","会话重连失败，可重试或重启终端");
                    pane.display.ErrorNotice(error is EngineRpcError remote ? pane.FormatError(remote.ProtocolError) :
                        "会话重连失败，可重试或重启终端。");
                    throw new WorkbenchError("会话重连失败，可重试或重启终端",WorkbenchFailure.Conflict);
                }
                finally
                {
                    await pane.Activity("idle");
                    if (pane.rpc.Connected)
                    {
                        pane.tui.Idle(showStandaloneDetails:pane.control==null);
                        pane.editor.ShowDraft();
                        pane.connectionReady.TrySetResult(true);
                        pane.inbox.Writer.TryWrite(true);
                    }
                }
            }

            private async Task Steer(string? id,bool automatic)
            {
                if (id==null || !pane.steering.Wait(0))
                    throw new WorkbenchError("当前有追加正在确认",WorkbenchFailure.Conflict);
                try
                {
                    if (!pane.rpc.CanSteer || !pane.tui.IsWorking || pane.permissions.Pending || pane.reconnecting.CurrentCount==0)
                        throw new WorkbenchError("当前轮次不可追加",WorkbenchFailure.Conflict);
                    using var db=pane.Database();
                    var delivery=await pane.channel.Receive(id,automatic)
                        ?? throw new WorkbenchError("消息已处理或已撤回",WorkbenchFailure.Conflict);
                    string claimed=(string)delivery["id"]!;
                    bool manuallyOffered=(bool?)delivery["manual"]==true;
                    var inputs=delivery["items"] is JsonArray items ? items.Select(entry=>pane.ReadInboxInput(entry!)).ToArray()
                        : [pane.ReadInboxInput(delivery)];
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(pane.stop.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    long activeTurn=pane.display.TranscriptTurn;
                    pane.display.Origin(activeTurn,[],pending:true);
                    try
                    {
                        await pane.rpc.Request("session/steer",new {sessionId=pane.session,prompt=new[]{new {type="text",text=(string)delivery["message"]!}}},deadline.Token);
                        db.ConfirmNativeRead(pane.grant,claimed,steered:true);
                        pane.display.Origin(activeTurn,ReceiptIds(delivery,claimed));
                        pane.display.Pause(()=>{
                            foreach(var entry in inputs) ShowInput(entry.ShortId,entry.Sender,entry.Text,entry.Attachments,entry.HasDocument);
                        });
                        foreach(var entry in inputs) pane.display.InputDuringTurn(activeTurn,entry);
                        pane.watch.Touch();
                    }
                    catch (EngineRpcError error)
                    {
                        pane.display.Origin(activeTurn,[]);
                        db.ReturnSteerClaim(pane.grant,claimed,manuallyOffered);
                        pane.inbox.Writer.TryWrite(true);
                        pane.display.ErrorNotice(pane.FormatError(error.ProtocolError));
                        throw new WorkbenchError("引擎未接受追加，消息仍在排队",WorkbenchFailure.Conflict);
                    }
                    catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
                    {
                        pane.display.Origin(activeTurn,[],hide:true);
                        db.UpdateDshClaim(pane.grant,claimed,failed:true);
                        throw new WorkbenchError("追加回执未确认，请核对消息状态",WorkbenchFailure.Conflict);
                    }
                    finally { pane.tui.StatusChanged?.Invoke(); }
                }
                finally { pane.steering.Release(); }
            }

            private async Task Apply(PlatformChange change)
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(pane.stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(pane.engine=="dsh" && change.Action is "resume" or "session" ? 100 : 20));
                var ct=timeout.Token;
                if (change.Action=="reconnect") { await Reconnect(ct); return; }
                if (change.Action=="command" && change.Value is { } command && IsConversationCommand(command))
                {
                    Console.WriteLine();
                    await pane.tui.Command(command,pane.rpc,pane.session,ct);
                    if (pane.tui.Menu==null)
                    {
                        pane.display.Marker("notice","终端指令 · "+pane.Safe(Printable(command)));
                        pane.tui.Idle(showStandaloneDetails:false);
                        pane.editor.ShowDraft();
                    }
                    return;
                }
                using var db=pane.Database();
                var window=db.Caller(pane.grant);
                if (window.Session!=pane.session || window.Engine!=pane.engine || !window.PlatformInbox)
                    throw new WorkbenchError("当前绑定已经改变");
                if (change.Action=="approval" && (change.Value is "ask" or "auto" || (change.Value=="never" && pane.engine is "codex" or "traecli")))
                {
                    await pane.tui.Command("/approval "+change.Value,pane.rpc,pane.session,ct);
                    if (pane.tui.ApprovalChoice!=change.Value) throw new WorkbenchError("引擎未确认审批策略");
                    return;
                }
                if (change.Action=="options")
                {
                    foreach (var (key,value) in new[]{("model",change.Model),("reasoning_effort",change.Effort)})
                    {
                        if (value==null) continue;
                        string label=key=="model" ? "启动模型" : "推理档位";
                        var (confirmed,notice,error)=await pane.tui.Select(pane.rpc,pane.session,key,value,ct);
                        if (!confirmed)
                            throw new WorkbenchError(label+"未确认："+(error==null ? notice : pane.FormatError(error)),WorkbenchFailure.Conflict);
                    }
                    return;
                }
                if (change.Action=="inbox")
                {
                    foreach (var item in db.Inbox(window.Id)) Console.WriteLine(Printable(item.State+" · "+item.Id));
                    return;
                }
                if (change.Action=="native")
                {
                    if (!SupportsNativeTerminal(pane.engine)) throw new WorkbenchError("当前引擎仅支持平台终端");
                    db.RequestNative(pane.grant,pane.session);
                    pane.nativeRequested=true;
                    await pane.stop.CancelAsync();
                    return;
                }
                if (change.Action=="rename")
                {
                    string title=WorkbenchInput.Text(change.Value,"会话标题",120);
                    await pane.rpc.Request("session/set_info",new {sessionId=pane.session,title},ct);
                    db.PlatformSession(pane.grant,pane.session,pane.session,title);
                    return;
                }
                await pane.sessions.Switch(change,pane.rpc,db,window,()=>{
                    pane.introduced=false;
                    pane.selectedDshHistory=pane.engine=="dsh" && change.Action is "resume" or "session";
                },pane.RenderUpdate,ct);
            }

            private async Task Control(PlatformChange change)
            {
                if (change.Action=="permission")
                {
                    pane.permissions.Decide(change);
                    return;
                }
                if (change.Action=="steer") { await Steer(change.Id,change.Automatic); return; }
                if (change.Action=="interrupt") { pane.interrupt.Escape(); return; }
                if (change.Action=="interrupt-send")
                {
                    if (change.Id==null || !pane.rpc.Connected || pane.reconnecting.CurrentCount==0 ||
                        change.Automatic && pane.permissions.Pending)
                        throw new WorkbenchError("当前会话不可投递",WorkbenchFailure.Conflict);
                    using var db=pane.Database();
                    pane.interrupt.Prioritize(()=>db.PrioritizeNativeMessage(pane.grant,change.Id,change.Automatic));
                    pane.inbox.Writer.TryWrite(true);
                    return;
                }
                if (change.Action=="reconnect")
                {
                    if (!pane.reconnecting.Wait(0)) throw new WorkbenchError("会话正在重连",WorkbenchFailure.Conflict);
                    try
                    {
                        var active=Volatile.Read(ref pane.wireTurn);
                        if (active!=null)
                        {
                            try { await active.CancelAsync(); }
                            catch (ObjectDisposedException) { }
                        }
                        await pane.interaction.WaitAsync(pane.stop.Token);
                        try { await Apply(change); }
                        finally { pane.interaction.Release(); }
                    }
                    finally { pane.reconnecting.Release(); }
                    return;
                }
                if (!pane.interaction.Wait(0)) throw new WorkbenchError("请等待当前轮次或审批结束后再切换");
                try { await Apply(change); await pane.Activity("idle"); }
                catch (EngineRpcError error)
                {
                    pane.display.ErrorNotice(pane.FormatError(error.ProtocolError));
                    throw new WorkbenchError("引擎未确认操作，请查看终端错误",WorkbenchFailure.Conflict);
                }
                finally { pane.interaction.Release(); }
            }
        }
    }
}
