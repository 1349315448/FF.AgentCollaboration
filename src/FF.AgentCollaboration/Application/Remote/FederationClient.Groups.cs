using System.Net.Http.Headers;
using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed partial class FederationClient
{
    // 请求方用原 HTTPS 或 WebRTC 通道交换双向队列，接收回执前保留消息和附件。
    private async Task FollowGroup(string id,CancellationToken ct)
    {
        using var transferLifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<GroupFileRef[]>? uploading=null,downloading=null;
        string? uploadMessage=null,downloadMessage=null;
        try
        {
            string[] track=[];
            GroupReceipt? acknowledgement=null;
            GroupRoster? advertised=null;
            DateTimeOffset nextFileAttempt=DateTimeOffset.MinValue;
            int delay=3;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var db=Store();
                    var connection=db.GroupConnection(id);
                    if (connection==null) return;
                    var remote=connection.Transport;
                    using var client=Connect(remote);
                    string route="groups/"+id;
                    if (remote.Token==null)
                    {
                        using var ask=connection.Revoking?Request(HttpMethod.Post,route+"/withdraw",remote.Claim):connection.Application!=null
                            ? Request(HttpMethod.Post,"groups",remote.Share!,connection.Application)
                            : Request(HttpMethod.Get,route+"/application",remote.Claim);
                        using var response=await client.SendAsync(ask,HttpCompletionOption.ResponseHeadersRead,ct);
                        var session=await Read<GroupSession>(response,ct,131072);
                        if (db.ReceiveGroupSession(id,session)) events.RefreshPages();
                        if (session.Status is "revoked" or "rejected") return;
                    }
                    else
                    {
                        var push=db.PrepareGroupPush(id,track,acknowledgement);
                        GroupPacket? outbound=push.Exchange.Message;
                        if (outbound!=null && push.Files.Length>0)
                        {
                            var outgoing=outbound;
                            if (DateTimeOffset.UtcNow<nextFileAttempt || !SameRoster(advertised,push.Exchange.Roster)) outbound=null;
                            else try
                            {
                                if (uploading?.IsCompleted==true && uploadMessage!=outbound.Id)
                                { _=uploading.Exception; uploading=null; }
                                if (uploading==null)
                                {
                                    uploadMessage=outbound.Id;
                                    uploading=SendFiles(remote,outgoing,push.Files,transferLifetime.Token);
                                }
                                if (uploadMessage==outbound.Id && uploading.IsCompleted)
                                {
                                    var finished=uploading;
                                    uploading=null;
                                    outbound=outbound with {Files=await finished};
                                }
                                else outbound=null;
                            }
                            catch(FederationException error) when(GroupFileDenied(error))
                            {
                                if (db.ReceiveGroupReceipts(id,[new(outgoing.Id,GroupFileFailure(error),null)])) events.RefreshPages();
                                outbound=null;
                            }
                            catch(FederationException error) when(error.Status==429)
                            {
                                nextFileAttempt=DateTimeOffset.UtcNow.AddSeconds(10);
                                outbound=null;
                            }
                            catch(Exception error) when(!ct.IsCancellationRequested && RetryGroupTransfer(error))
                            {
                                nextFileAttempt=DateTimeOffset.UtcNow.AddSeconds(5);
                                outbound=null;
                            }
                        }
                        var roster = push.Exchange.Roster;
                        if (roster != null && !push.Exchange.Revoke) roster = workbench.WithPeerActivity(db, roster);
                        using var exchange=Request(HttpMethod.Post,route+"/exchange",remote.Token,push.Exchange with {Message=outbound,Roster=roster});
                        using var response=await client.SendAsync(exchange,HttpCompletionOption.ResponseHeadersRead,ct);
                        var answer=await Read<GroupExchangeResult>(response,ct,131072);
                        advertised=push.Exchange.Roster;
                        bool changed=db.ReceiveGroupSession(id,answer.Session);
                        if (answer.Session.Status!="approved") { if(changed) events.Changed(); return; }
                        if(response.Headers.Contains("X-FF-Rtc-Pairs"))
                            await ConfirmRtcPair(remote,group:true,client,ct);
                        changed|=db.ReceiveGroupReceipts(id,answer.Receipts);
                        track=answer.Track;
                        acknowledgement=null;
                        if (answer.Message is GroupPacket packet)
                        {
                            try
                            {
                                acknowledgement=db.CheckGroupPull(id,packet);
                                if (acknowledgement==null && (packet.Files.Length==0 || DateTimeOffset.UtcNow>=nextFileAttempt))
                                {
                                    if (packet.Files.Length==0)
                                    {
                                        acknowledgement=db.ReceiveGroupPull(id,packet);
                                        changed=true;
                                    }
                                    else
                                    {
                                        if (downloading?.IsCompleted==true && downloadMessage!=packet.Id)
                                        { _=downloading.Exception; downloading=null; }
                                        if (downloading==null)
                                        {
                                            downloadMessage=packet.Id;
                                            downloading=ReceiveFiles(remote,packet,transferLifetime.Token);
                                        }
                                        if (downloadMessage==packet.Id && downloading.IsCompleted)
                                        {
                                            var finished=downloading;
                                            downloading=null;
                                            acknowledgement=db.ReceiveGroupPull(id,packet with {Files=await finished});
                                            changed=true;
                                        }
                                    }
                                }
                            }
                            catch (FederationException error) when(GroupFileDenied(error))
                            { acknowledgement=new(packet.Id,GroupFileFailure(error),null); }
                            catch (FederationException error) when(error.Status==429)
                            { nextFileAttempt=DateTimeOffset.UtcNow.AddSeconds(10); }
                            catch (Exception error) when(!ct.IsCancellationRequested && RetryGroupTransfer(error))
                            { nextFileAttempt=DateTimeOffset.UtcNow.AddSeconds(5); }
                        }
                        if (changed) events.Changed();
                    }
                    delay=3;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or
                    FederationException or WorkbenchError or JsonException or FormatException or InvalidOperationException)
                {
                    bool permanent=error is FederationException { Status: 403 or 404 or 409, Message:
                        "invalid_share" or "invalid_claim" or "invalid_group_grant" or "group_link_conflict" or "group_link_exists" or
                        "group_reader_unavailable" or "peer_unavailable" };
                    using var db=Store();
                    if (db.GroupConnectFailed(id,permanent)) events.RefreshPages();
                    if (permanent) return;
                    delay=Math.Min(delay*2,30);
                }
                try { await Task.Delay(TimeSpan.FromSeconds(delay),ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            }
        }
        finally
        {
            await transferLifetime.CancelAsync();
            foreach (var transfer in new[]{uploading,downloading})
                if (transfer!=null)
                    try { await transfer; }
                    catch (Exception error) when (RetryGroupTransfer(error) || error is FederationException) { }
        }
    }

    private static bool RetryGroupTransfer(Exception error) =>
        error is HttpRequestException or IOException or OperationCanceledException or JsonException or WorkbenchError;

    private async Task<GroupFileRef[]> SendFiles(RemoteConnection remote,GroupPacket packet,GroupOutgoingFile[] files,CancellationToken ct)
    {
        using var db=Store();
        using var client=Connect(remote,TimeSpan.FromMinutes(10));
        return await UploadGroupFiles(db,client,remote,packet,files,ct);
    }

    private async Task<GroupFileRef[]> ReceiveFiles(RemoteConnection remote,GroupPacket packet,CancellationToken ct)
    {
        using var db=Store();
        using var client=Connect(remote,TimeSpan.FromMinutes(10));
        return await DownloadGroupFiles(db,client,"groups/"+remote.Id,remote,packet,ct);
    }

    private static bool GroupFileDenied(FederationException error) =>
        error.Status is 400 or 403 or 404 or 409 or 410 or 413 or 415 or 507;

    private static string GroupFileFailure(FederationException error) =>
        error.Message=="upload_disabled" ? "upload_disabled" : "attachment_failed";

    private static bool SameRoster(GroupRoster? previous,GroupRoster? current) =>
        previous!=null && current!=null && previous.Name==current.Name && previous.Leader==current.Leader &&
        previous.Active==current.Active && previous.Members.SequenceEqual(current.Members);

    private async Task<GroupFileRef[]> UploadGroupFiles(WorkbenchStore db,HttpClient client,RemoteConnection remote,GroupPacket packet,
        GroupOutgoingFile[] files,CancellationToken ct)
    {
        var result=new List<GroupFileRef>();
        foreach(var file in files)
        {
            using var request=Request(HttpMethod.Post,"groups/"+remote.Id+"/files",remote.Token!);
            request.Headers.Add("X-FF-File-Name",Uri.EscapeDataString(file.Name));
            request.Headers.Add("X-FF-Upload-Key",file.Id);
            request.Headers.Add("X-FF-Group-Message",packet.Id);
            if (packet.Sender!=null) request.Headers.Add("X-FF-Group-Sender",packet.Sender);
            if (packet.Recipient!=null) request.Headers.Add("X-FF-Group-Recipient",packet.Recipient);
            bool temporary=packet.Files.Single(part=>part.Id==file.Id).Temporary;
            if (temporary) request.Headers.Add("X-FF-Temporary","1");
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            if (temporary && remote.Endpoint.StartsWith("rtc://",StringComparison.Ordinal) && !rtc.DirectLan(remote.Endpoint))
            {
                await using var content=db.OpenGroupFile(file.Id,file.LegacyContent);
                await rtc.UploadFileRelay(remote.Id,true,file.Id,content,deadline.Token);
                request.Headers.Add("X-FF-Relay-File",file.Id);
            }
            else
            {
                request.Content=new StreamContent(db.OpenGroupFile(file.Id,file.LegacyContent));
                request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/octet-stream");
            }
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            var saved=await Read<PeerUpload>(response,deadline.Token);
            result.Add(new(WorkbenchInput.Id(saved.UploadId),file.Name,temporary));
        }
        return result.ToArray();
    }

    private async Task<GroupFileRef[]> DownloadGroupFiles(WorkbenchStore db,HttpClient client,string route,RemoteConnection remote,
        GroupPacket packet,CancellationToken ct)
    {
        if (packet.Files is not {Length:<=20}) throw new InvalidDataException();
        var approval=new GroupFileRoute(packet.Id,packet.Sender,packet.Recipient);
        var result=new List<GroupFileRef>();
        foreach(var file in packet.Files)
        {
            string id=WorkbenchInput.Id(file.Id),name=WorkbenchStore.SafePeerName(file.Name);
            void Check() => db.CheckGroupPullFile(remote.Id,approval);
            Check();
            using var request=Request(HttpMethod.Get,route+"/files/"+id,remote.Token!);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if (!response.IsSuccessStatusCode) await Read<JsonElement>(response,deadline.Token);
            Task<PeerUpload> Receive(Stream stream) => db.ReceiveGroupFile(remote.Id,remote.Provider,id,name,stream,Check,deadline.Token,file.Temporary);
            PeerUpload saved;
            if (file.Temporary && response.Headers.TryGetValues("X-FF-Relay-File",out var relay) && relay.SingleOrDefault()==id)
                saved=await rtc.ReadFileRelay(remote.Id,true,id,Receive,deadline.Token);
            else
            {
                await using var input=await response.Content.ReadAsStreamAsync(deadline.Token);
                saved=await Receive(input);
            }
            db.StageGroupUpload(remote.Id,approval,saved.UploadId);
            result.Add(new(saved.UploadId,name,file.Temporary));
        }
        return result.ToArray();
    }
}
