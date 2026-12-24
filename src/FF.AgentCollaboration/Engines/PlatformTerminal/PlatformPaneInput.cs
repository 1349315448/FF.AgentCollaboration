using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal static partial class PlatformTerminalHost
{
    private sealed partial class PaneRuntime
    {
        private Task<string?> ReadKeyboard() => keyboard ??= Task.Run(()=>editor.Read(stop.Token));

        private static string[] ReceiptIds(JsonNode message,string id) =>
            message["items"] is JsonArray items ? items.Select(item=>(string)item!["id"]!).ToArray() : [id];

        private PlatformTurnInput ReadInboxInput(JsonNode message) => new(
            Safe(Printable((string?)message["text"])),(string?)message["from"]??"工作台",
            (string?)message["id"],(int?)message["attachments"]??0,(bool?)message["document"]==true);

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
                string[] receiptIds=[];
                bool manuallyOffered=false, interruptRetry=false;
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
                    interruptRetry=(bool?)message?["interruptRetry"]==true;
                    if (id!=null && reconnecting.CurrentCount==0)
                    {
                        using var db=Database();
                        db.ReturnSteerClaim(grant,id,manuallyOffered);
                        continue;
                    }
                    if (id!=null)
                    {
                        turnInput=ReadInboxInput(message!);
                        receiptIds=ReceiptIds(message!,id);
                        ShowInput(id,turnInput.Sender,turnInput.Text,turnInput.Attachments,turnInput.HasDocument);
                    }
                    text=(string?)message?["message"];
                }
                if (string.IsNullOrWhiteSpace(text)) continue;
                showPrompt=true;
                await SendPrompt(text,id,turnInput,manuallyOffered,interruptRetry,receiptIds);
            }
        }

        private async Task SendPrompt(string text,string? id,PlatformTurnInput? turnInput,bool manuallyOffered,bool interruptRetry,string[] receiptIds)
        {
            await interaction.WaitAsync(stop.Token);
            if (interruptRetry && id!=null)
            {
                bool keep=false;
                try
                {
                    using var db=Database();
                    keep=db.KeepClaimedInterruptRetry(id);
                }
                finally { if (!keep) interaction.Release(); }
                if (!keep) return;
            }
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
            long traceTurn=0;
            TaskCompletionSource<bool>? pending=id==null?null:new(TaskCreationOptions.RunContinuationsAsynchronously);
            var reporting=id==null ? Task.CompletedTask : channel.ReportClaim(id,pending!.Task,
                ()=>display.Origin(traceTurn,receiptIds,initial:true));
            var hints=engine=="dsh" ? await PrepareDshInput(turnInput?.Text??text,id,receiptIds.Length,interruptRetry,request.Token) : "";
            display.Begin();
            display.Input(turnInput??new(Safe(Printable(text))));
            traceTurn=display.TranscriptTurn;
            receipt=pending;
            string? failure=null;
            bool restoreCodeBuddy=false;
            try
            {
                if (engine=="qwen" && !introduced && Path.IsPathFullyQualified(root ?? ""))
                {
                    using var db=Database();
                    db.SetUnusedQwenSession(db.Caller(grant).Id,null);
                }
                if(engine=="dsh" && turn.IsCancellationRequested) return;
                string prompt=introduced ? text : CollaborationIntroduction+
                    (engine=="dsh" ? DshIntroduction : "")+"\n"+text;
                prompt+=hints;
                watch.Start();
                var outcome=await interrupt.Submit(()=>rpc.Request("session/prompt",
                    new {sessionId=session,prompt=new[]{new {type="text",text=prompt}}},request.Token));
                string? stopReason=(string?)outcome["stopReason"];
                restoreCodeBuddy=engine=="codebuddy" && turn.IsCancellationRequested && stopReason is "cancelled" or "interrupted";
                bool completed=stopReason is "end_turn" or "max_tokens" or "max_turn_requests" or "refusal"
                    || turn.IsCancellationRequested && stopReason is "cancelled" or "interrupted";
                if(engine=="dsh" && stopReason=="end_turn" && !turn.IsCancellationRequested) FinishDshInput();
                receipt?.TrySetResult(completed);
                introduced |= completed || receipt?.Task is {IsCompletedSuccessfully:true,Result:true};
                if (stopReason=="refusal") failure="引擎拒绝完成本轮请求。";
                else if (!completed)
                    failure=FormatError(new(null));
            }
            catch (EngineRpcError error)
            {
                failure=FormatError(error.ProtocolError);
                introduced |= receipt?.Task is {IsCompletedSuccessfully:true,Result:true};
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested && request.IsCancellationRequested) { }
            catch (Microsoft.Data.Sqlite.SqliteException) when (engine=="qwen")
            {
                failure="无法保存千问会话状态，消息未提交。";
            }
            catch (Exception error) when (!stop.IsCancellationRequested && error is IOException or JsonException)
            {
                Volatile.Write(ref connectionReady,new(TaskCreationOptions.RunContinuationsAsynchronously));
                rpc.Disconnect();
                tui.ConnectionStatus("disconnected","引擎连接已断开，可重连会话");
                failure="引擎连接已断开，可重连会话。";
            }
            finally
            {
                Volatile.Write(ref wireTurn,null);
                watch.Stop();
                await interrupt.Finish();
                tui.Finished(turn.IsCancellationRequested ? null : failure);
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
