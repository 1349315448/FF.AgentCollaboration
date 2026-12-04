using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal static partial class PlatformTerminalHost
{
    private sealed partial class PaneRuntime
    {
        private Task<string?> ReadKeyboard() => keyboard ??= Task.Run(()=>editor.Read(stop.Token));

        private async Task<string?> TakeKeyboard(CancellationToken ct)
        {
            var value=await ReadKeyboard().WaitAsync(ct);
            keyboard=null;
            interrupt.InputReceived();
            return value;
        }

        private async Task RunInput()
        {
            Task<bool>? available=null;
            bool showPrompt=true;
            while (!stop.IsCancellationRequested)
            {
                if (showPrompt && tui.Menu==null && reconnecting.CurrentCount!=0)
                {
                    await interaction.WaitAsync(stop.Token);
                    try
                    {
                        if (reconnecting.CurrentCount!=0)
                        {
                            await Activity("idle");
                            if (control==null) await tui.AllowQuickRefresh(ReadKeyboard());
                            tui.Idle(showStandaloneDetails:control==null);
                            editor.ShowDraft();
                        }
                    }
                    finally { interaction.Release(); }
                }
                showPrompt=false;
                available ??= inbox.Reader.ReadAsync(stop.Token).AsTask();
                string? text, id=null;
                PlatformTurnInput? turnInput=null;
                bool manuallyOffered=false;
                var gate=Volatile.Read(ref connectionReady);
                if (!rpc.Connected && await Task.WhenAny(ReadKeyboard(),gate.Task)==gate.Task) continue;
                if (!rpc.Connected || tui.Menu!=null || await Task.WhenAny(ReadKeyboard(),available)==keyboard)
                {
                    try { text=await TakeKeyboard(stop.Token); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                    if (text==null) break;
                    showPrompt=true;
                    if (tui.Menu!=null || text.TrimStart().StartsWith('/'))
                    {
                        await interaction.WaitAsync(stop.Token);
                        try { if (!await tui.Command(text,rpc,session,stop.Token)) break; }
                        finally { interaction.Release(); }
                        continue;
                    }
                }
                else
                {
                    if (stop.IsCancellationRequested) break;
                    available=null;
                    if (reconnecting.CurrentCount==0 || !rpc.Connected) continue;
                    var message=await channel.Receive();
                    id=(string?)message?["id"];
                    manuallyOffered=(bool?)message?["manual"]==true;
                    if (id!=null && reconnecting.CurrentCount==0)
                    {
                        using var db=Database();
                        db.ReturnSteerClaim(grant,id,manuallyOffered);
                        continue;
                    }
                    if (id!=null)
                    {
                        turnInput=new(Safe(Printable((string?)message?["text"])),(string?)message?["from"]??"工作台",
                            id,(int?)message?["attachments"]??0,(bool?)message?["document"]==true);
                        ShowInput(id,turnInput.Sender,turnInput.Text,turnInput.Attachments,turnInput.HasDocument);
                    }
                    text=(string?)message?["message"];
                }
                if (string.IsNullOrWhiteSpace(text)) continue;
                showPrompt=true;
                await SendPrompt(text,id,turnInput,manuallyOffered);
            }
        }

        private async Task SendPrompt(string text,string? id,PlatformTurnInput? turnInput,bool manuallyOffered)
        {
            await interaction.WaitAsync(stop.Token);
            using var request=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            Volatile.Write(ref wireTurn,request);
            if (!rpc.Connected || reconnecting.CurrentCount==0 || request.IsCancellationRequested)
            {
                Volatile.Write(ref wireTurn,null);
                if (id!=null)
                {
                    using var db=Database();
                    db.ReturnSteerClaim(grant,id,manuallyOffered);
                }
                else Console.WriteLine("会话暂不可用，输入 /reconnect 可重连。");
                interaction.Release();
                return;
            }
            if (id==null) ShowInput(null,null,text,0,false);
            turn=interrupt.Begin();
            await Activity("working");
            display.Begin();
            display.Input(turnInput??new(Safe(Printable(text))));
            if (id!=null) receipt=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var reporting=id==null ? Task.CompletedTask : channel.ReportClaim(id,receipt!.Task);
            string? failure=null;
            bool restoreCodeBuddy=false;
            try
            {
                if (engine=="qwen" && !introduced && Path.IsPathFullyQualified(root ?? ""))
                {
                    using var db=Database();
                    db.SetUnusedQwenSession(db.Caller(grant).Id,null);
                }
                string prompt=introduced ? text : CollaborationIntroduction+
                    (engine=="dsh" ? DshIntroduction : "")+"\n"+text;
                watch.Start();
                var outcome=await interrupt.Submit(()=>rpc.Request("session/prompt",
                    new {sessionId=session,prompt=new[]{new {type="text",text=prompt}}},request.Token));
                string? stopReason=(string?)outcome["stopReason"];
                restoreCodeBuddy=engine=="codebuddy" && turn.IsCancellationRequested && stopReason is "cancelled" or "interrupted";
                bool completed=stopReason is "end_turn" or "max_tokens" or "max_turn_requests" or "refusal"
                    || turn.IsCancellationRequested && stopReason is "cancelled" or "interrupted";
                receipt?.TrySetResult(completed);
                introduced |= completed || receipt?.Task is {IsCompletedSuccessfully:true,Result:true};
            }
            catch (EngineRpcError error)
            {
                display.Pause();
                failure=engine!="dsh" ? $"{engine} 请求失败，请核对引擎登录和会话状态。" : error.RemoteMessage.Contains("authentication",StringComparison.OrdinalIgnoreCase)
                    ? "DeepSeek 模型认证失败，请在 dsh 的凭据配置中核对 API Key。"
                    : "DeepSeek 请求未完成，请核对 dsh 模型和会话配置。";
                Console.WriteLine("\n"+failure);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested && request.IsCancellationRequested) { }
            catch (Microsoft.Data.Sqlite.SqliteException) when (engine=="qwen")
            {
                failure="无法保存千问会话状态，消息未提交。";
                Console.WriteLine(failure);
            }
            catch (Exception error) when (!stop.IsCancellationRequested && error is IOException or JsonException)
            {
                Volatile.Write(ref connectionReady,new(TaskCreationOptions.RunContinuationsAsynchronously));
                rpc.Disconnect();
                tui.ConnectionStatus("disconnected","引擎连接已断开，可重连会话");
                failure="引擎连接已断开，可重连会话。";
                Console.WriteLine(failure);
            }
            finally
            {
                Volatile.Write(ref wireTurn,null);
                watch.Stop();
                await interrupt.Finish();
                tui.Finished(failure);
                receipt?.TrySetResult(false);
                await reporting;
                receipt=null;
                Console.WriteLine();
                try { if (restoreCodeBuddy) await controls.ReconnectCancelledCodeBuddy(); }
                finally { interaction.Release(); }
            }
            inbox.Writer.TryWrite(true);
        }
    }
}
