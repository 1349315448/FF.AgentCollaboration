using System.Net.Http.Json;
using System.Threading.Channels;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal static partial class PlatformTerminalHost
{
    private sealed class PaneChannel : IDisposable
    {
        private readonly HttpClient client;
        private readonly string? control;
        private readonly CancellationToken ct;
        private readonly Channel<bool> statusChanges=Channel.CreateBounded<bool>(1);
        private readonly Channel<bool> optionChanges=Channel.CreateBounded<bool>(1);

        internal PaneChannel(int port,string grant,string? control,CancellationToken ct)
        {
            this.control=control;
            this.ct=ct;
            client=new HttpClient(new SocketsHttpHandler {UseProxy=false,AllowAutoRedirect=false})
            {
                BaseAddress=new Uri($"http://127.0.0.1:{port}/api/agent/"),
                Timeout=Timeout.InfiniteTimeSpan
            };
            client.DefaultRequestHeaders.Add("X-FF-Window-Grant",grant);
            if (control!=null) client.DefaultRequestHeaders.Add("X-FF-Platform-Terminal",control);
        }

        public void Dispose() => client.Dispose();

        internal async Task ReportStartupError(string detail)
        {
            if (control==null) return;
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                var status=new PlatformTerminalStatus("startup-failed",detail,0,0,0);
                for (int attempt=0;attempt<2;attempt++)
                {
                    using var response=await client.PostAsJsonAsync("platform-terminal/status",status,deadline.Token);
                    if (response.StatusCode!=System.Net.HttpStatusCode.Forbidden) return;
                    // The process can fail before Open has registered its terminal generation.
                    if (attempt==0) await Task.Delay(150,deadline.Token);
                }
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceWarning("Could not report platform startup failure: {0}",error.GetType().Name);
            }
        }

        internal Action? StatusChanged => control==null ? null : ()=>statusChanges.Writer.TryWrite(true);
        internal void OptionsChanged()
        {
            if (control!=null) optionChanges.Writer.TryWrite(true);
        }

        internal void Attach(PlatformTerminalTui tui,PlatformTurnDisplay display)
        {
            if (control==null) return;
            var transcript=new PlatformTranscriptWriter();
            display.Transcript=transcript;
            _=transcript.Publish(client,ct);
            _=ReportSnapshot(client,"status",statusChanges.Reader,tui.Status,static status=>status,2000,160,ct);
            _=ReportSnapshot(client,"options",optionChanges.Reader,tui.OptionMenu,static options=>JsonSerializer.Serialize(options),3000,120,ct);
        }

        internal async Task Activity(string value)
        {
            if (control==null) return;
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try { using var response=await client.PostAsync("platform-terminal/activity?value="+value,null,deadline.Token); }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        internal async Task<JsonObject?> Receive(string? id=null,bool batch=true)
        {
            object request=id==null ? new {batch} : new {messageId=id,batch};
            using var response=await client.PostAsJsonAsync("commands/"+CollaborationTools.Receive,request,ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        }

        internal void Listen(ChannelWriter<bool> writer) => _=WatchInbox(client,writer,ct);

        internal Task ReportClaim(string id,Task<bool> received,Action accepted) => ReportClaim(client,id,received,accepted,ct);

        private static async Task ReportClaim(HttpClient client,string id,Task<bool> received,Action accepted,CancellationToken ct)
        {
            string processing="native-inbox/"+id+"/processing";
            async Task<bool> Post(string path)
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    using var response=await client.PostAsync(path,null,timeout.Token);
                    return response.IsSuccessStatusCode;
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { return false; }
            }
            while (!received.IsCompleted && !ct.IsCancellationRequested)
            {
                try { await received.WaitAsync(TimeSpan.FromSeconds(8),ct); }
                catch (TimeoutException)
                {
                    if (!received.IsCompleted) await Post(processing);
                }
                catch (OperationCanceledException) { return; }
            }
            if (ct.IsCancellationRequested) return;
            string result=await received ? "receipts/"+id : processing+"?failed=true";
            for (int attempt=0;attempt<3 && !ct.IsCancellationRequested;attempt++)
                if (await Post(result))
                {
                    if (received.Result) accepted();
                    return;
                }
            Console.WriteLine("\n平台终端收件回执未确认，请在工作台核对消息状态。");
        }

        private static async Task ReportSnapshot<T,TKey>(HttpClient client,string route,ChannelReader<bool> changes,
            Func<T> snapshot,Func<T,TKey> key,int timeoutMs,int intervalMs,CancellationToken ct) where TKey : class
        {
            TKey? published=null;
            try
            {
                await foreach (var _ in changes.ReadAllAsync(ct))
                {
                    var value=snapshot();
                    var current=key(value);
                    if (EqualityComparer<TKey>.Default.Equals(current,published)) continue;
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(timeoutMs);
                    try
                    {
                        using var response=await client.PostAsJsonAsync("platform-terminal/"+route,value,deadline.Token);
                        if (response.StatusCode==System.Net.HttpStatusCode.Forbidden) return;
                        if (response.IsSuccessStatusCode) published=current;
                    }
                    catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException && !ct.IsCancellationRequested)
                    { System.Diagnostics.Trace.TraceInformation("Platform {0} update not sent: {1}",route,error.GetType().Name); }
                    await Task.Delay(intervalMs,ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        private static async Task WatchInbox(HttpClient client,ChannelWriter<bool> writer,CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var response=await client.GetAsync("native-inbox",HttpCompletionOption.ResponseHeadersRead,ct);
                    if (response.StatusCode==System.Net.HttpStatusCode.Forbidden) return;
                    response.EnsureSuccessStatusCode();
                    using var stream=new StreamReader(await response.Content.ReadAsStreamAsync(ct));
                    while (await stream.ReadLineAsync(ct) is { } line)
                        if (line.StartsWith("data:",StringComparison.Ordinal) && Guid.TryParseExact(line[5..].Trim(),"N",out _))
                            writer.TryWrite(true);
                }
                catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or HttpRequestException) { }
                if (!ct.IsCancellationRequested) await Task.Delay(1000,ct);
            }
        }
    }
}
