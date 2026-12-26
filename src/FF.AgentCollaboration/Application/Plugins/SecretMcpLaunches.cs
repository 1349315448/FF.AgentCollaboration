using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Processes;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed class SecretMcpLaunches : BackgroundService
{
    private sealed record Ticket(string Window,string Grant,string Project,ManagedMcp Server,string[] Aliases)
    {
        internal Process? Process { get; set; }
        internal SecretFileLease? Lease { get; set; }
        internal CancellationTokenSource? Gateway { get; init; }
    }

    private readonly SecretVault vault;
    private readonly WorkbenchStartup startup;
    private readonly ILogger<SecretMcpLaunches> log;
    private readonly string pipeName="ff-secret-mcp-"+Guid.NewGuid().ToString("N");
    private readonly Dictionary<string,Ticket> tickets=new(StringComparer.Ordinal);

    internal SecretMcpLaunches(SecretVault vault,WorkbenchStartup startup,ILogger<SecretMcpLaunches> log)
    {
        this.vault=vault;
        this.startup=startup;
        this.log=log;
        vault.Changed+=Revoke;
    }

    internal sealed class Launch(SecretMcpLaunches owner,AgentWindow window,string grant) : IDisposable
    {
        private bool activated;

        internal ManagedMcp[] Project(string project,IEnumerable<ManagedMcp> candidates) => candidates
            .Where(m=>m.Plugin==null && (!m.UsesVault || window.AllowSecretAccess))
            .Select(m=>m.UsesVault ? owner.Create(window,grant,project,m) : m).ToArray();

        internal void Activate()
        {
            owner.Remove(ticket=>ticket.Window==window.Id && ticket.Grant!=grant);
            activated=true;
        }

        public void Dispose()
        {
            if(!activated) owner.Remove(ticket=>ticket.Grant==grant);
        }
    }

    internal Launch Begin(AgentWindow window,string grant) => new(this,window,grant);
    internal void StopWindow(string id) => Remove(ticket=>ticket.Window==id);

    // Authorization and plugin process registration use this same gate.
    internal bool TrySuspendWindow(Func<bool> suspend)
    {
        lock (vault.LaunchGate) return suspend();
    }
    internal void StopPlugin(string id,Predicate<string>? affectedProject=null) =>
        Remove(ticket=>ticket.Server.Plugin?.Id==id && (affectedProject?.Invoke(ticket.Project)??true));
    internal void StopPluginProject(string project) => Remove(ticket=>ticket.Server.Plugin!=null && ProjectFolders.Same(ticket.Project,project));

    private ManagedMcp Create(AgentWindow window,string grant,string project,ManagedMcp server)
    {
        string token=WorkbenchStore.NewGrant();
        string[] aliases=server.Env.Values.Where(SecretReference.IsReference).Select(value=>SecretReference.Parse(value!).Alias).ToArray();
        lock(vault.LaunchGate) tickets.Add(token,new(window.Id,grant,project,server,aliases));
        string host=Environment.ProcessPath!;
        string[] args=["secret-mcp",pipeName,token];
        if(Path.GetFileNameWithoutExtension(host).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            args=[typeof(SecretMcpLaunches).Assembly.Location,..args];
        return server with {Command=host,Args=args,Env=[],Headers=[]};
    }

    private void Revoke(SecretChange change)
    {
        bool MatchesAlias(Ticket ticket) => change.Alias!=null && ticket.Aliases.Contains(change.Alias,StringComparer.OrdinalIgnoreCase) &&
            (change.Project==null || ProjectFolders.Same(change.Project,ticket.Project));
        if(change.Alias!=null)
        {
            using var db=new WorkbenchStore(startup.Root);
            foreach(var window in tickets.Values.Where(t=>t.Gateway==null && MatchesAlias(t)).Select(t=>t.Window).Distinct())
                db.MarkSecretMcpChange(window);
        }
        Remove(ticket=>ticket.Window==change.Window && ticket.Server.UsesVault ||
            change.Mcp!=null && ticket.Server.Id==change.Mcp || MatchesAlias(ticket));
    }

    private void Remove(Predicate<Ticket> match)
    {
        lock(vault.LaunchGate)
            foreach(var (token,ticket) in tickets.Where(entry=>match(entry.Value)).ToArray())
            {
                tickets.Remove(token);
                ticket.Gateway?.Cancel();
                if(ticket.Process is { } process) StopAndClean(process,ticket.Lease);
            }
    }

    internal sealed class PluginProcess(SecretMcpLaunches owner,string token,Process process,SecretResponseMask mask,
        CancellationTokenSource lifetime) : IDisposable
    {
        internal Process Process => process;
        internal SecretResponseMask Mask => mask;
        internal CancellationToken Stopped => lifetime.Token;
        internal void End() => owner.RemoveToken(token);

        public void Dispose()
        {
            End();
            process.Dispose();
            lifetime.Dispose();
        }
    }

    private void RemoveToken(string token)
    {
        lock(vault.LaunchGate)
            if(tickets.TryGetValue(token,out var ticket)) Remove(entry=>ReferenceEquals(entry,ticket));
    }

    // The caller resolves the current binding under LaunchGate. Register the child before releasing that gate.
    internal PluginProcess OpenPlugin(WorkbenchStore db,AgentWindow window,string grant,string project,ManagedMcp server)
    {
        var lifetime=new CancellationTokenSource();
        string token=WorkbenchStore.NewGrant();
        string[] aliases=server.Env.Values.Where(SecretReference.IsReference).Select(value=>SecretReference.Parse(value!).Alias).ToArray();
        var ticket=new Ticket(window.Id,grant,project,server,aliases) {Gateway=lifetime};
        try
        {
            var mask=StartProcess(db,window,ticket);
            tickets.Add(token,ticket);
            return new(this,token,ticket.Process!,mask,lifetime);
        }
        catch
        {
            lifetime.Dispose();
            throw;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await startup.Ready.WaitAsync(stoppingToken);
            try { SecretFileLease.Sweep(startup.Root); }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or WorkbenchError)
            { log.LogWarning("Could not clean old MCP file leases: {Type}",error.GetType().Name); }
            while(!stoppingToken.IsCancellationRequested)
            {
                var pipe=new NamedPipeServerStream(pipeName,PipeDirection.InOut,NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(stoppingToken); }
                catch { pipe.Dispose(); throw; }
                _=Connect(pipe,stoppingToken);
            }
        }
        catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { }
        finally { Remove(_=>true); }
    }

    private async Task Connect(NamedPipeServerStream pipe,CancellationToken stoppingToken)
    {
        using var channel=pipe;
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Ticket? ticket=null;
        Process? process=null;
        SecretFileLease? lease=null;
        try
        {
            byte[] ticketBytes=new byte[64];
            using(var handshake=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(3));
                await pipe.ReadExactlyAsync(ticketBytes,handshake.Token);
            }
            SecretResponseMask responseMask;
            lock(vault.LaunchGate)
            {
                if(!tickets.TryGetValue(Encoding.ASCII.GetString(ticketBytes),out ticket) || ticket.Process!=null) return;
                using var db=new WorkbenchStore(startup.Root);
                var window=db.Caller(ticket.Grant);
                if(ticket.Server.UsesVault) SecretVault.RequireAgent(db,window,access:true);
                else SecretVault.CheckWindow(db,window);
                if(window.Id!=ticket.Window || !ProjectFolders.Same(db.LogicalProject(window.Project),ticket.Project)) return;
                if(ticket.Server.Plugin!=null) return;
                responseMask=StartProcess(db,window,ticket);
                process=ticket.Process!;
                lease=ticket.Lease;
            }
            // The approved tool gets the secret in its environment. Do not forward its diagnostics.
            var input=pipe.CopyToAsync(process.StandardInput.BaseStream,lifetime.Token);
            var output=CopyResponses(process.StandardOutput,pipe,responseMask,lifetime.Token);
            var errors=process.StandardError.BaseStream.CopyToAsync(Stream.Null,lifetime.Token);
            await await Task.WhenAny(input,output,process.WaitForExitAsync(lifetime.Token));
            lifetime.Cancel();
            Stop(process);
            try { await Task.WhenAll(input,output,errors); }
            catch(OperationCanceledException) when(lifetime.IsCancellationRequested) { }
        }
        catch(Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or WorkbenchError or System.ComponentModel.Win32Exception or JsonException)
        {
            log.LogDebug("Secret MCP connection ended: {Type}",error.GetType().Name);
        }
        finally
        {
            lifetime.Cancel();
            lock(vault.LaunchGate)
            {
                if(process==null) Clean(lease);
                else try { StopAndClean(process,lease); }
                finally
                {
                    ticket!.Process=null;
                    ticket.Lease=null;
                    process.Dispose();
                }
            }
        }
    }

    private SecretResponseMask StartProcess(WorkbenchStore db,AgentWindow window,Ticket ticket)
    {
        var start=HostCommand.Resolve(ticket.Server.Command!,ticket.Server.Args);
        start.WorkingDirectory=window.Project;
        start.RedirectStandardInput=start.RedirectStandardOutput=start.RedirectStandardError=true;
        start.StandardInputEncoding=start.StandardOutputEncoding=new UTF8Encoding(false);
        if(ticket.Gateway!=null)
        {
            string[] inherited=["PATH","PATHEXT","SYSTEMROOT","WINDIR","COMSPEC","HOME","USERPROFILE",
                "TMP","TEMP","TMPDIR","LANG","LC_ALL","SSL_CERT_FILE","SSL_CERT_DIR","NODE_EXTRA_CA_CERTS"];
            // Node uses the desktop account's runtime settings, just as when launched directly.
            bool node=string.Equals(Path.GetFileNameWithoutExtension(ticket.Server.Command),"node",StringComparison.OrdinalIgnoreCase);
            foreach(string key in start.Environment.Keys.Where(key=>!inherited.Contains(key,StringComparer.OrdinalIgnoreCase) &&
                !(node && key.Equals("NODE_OPTIONS",StringComparison.OrdinalIgnoreCase))).ToArray())
                start.Environment.Remove(key);
        }
        SecretFileLease? lease=null;
        var injected=new List<string>();
        var leaseTargets=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach(var entry in ticket.Server.Env)
            {
                string value=entry.Value!;
                if(SecretReference.IsReference(value))
                {
                    var reference=SecretReference.Parse(value);
                    value=vault.Resolve(db,ticket.Project,reference,(name,bytes)=>{
                        lease??=new SecretFileLease(startup.Root);
                        string path=lease.Write(name,bytes);
                        string uri=new Uri(path).AbsoluteUri;
                        leaseTargets.UnionWith([path,path.Replace('\\','/'),uri,Uri.UnescapeDataString(uri),
                            Path.GetFileName(lease.DirectoryPath),Path.GetFileName(Path.GetDirectoryName(path))!]);
                        return path;
                    });
                    if(reference.Kind!="file") injected.Add(value);
                }
                start.Environment[entry.Key]=value;
            }
            start.Environment.Remove("FF_P0_WINDOW_GRANT");
            start.Environment.Remove("FF_AGENT_PORT");
            var mask=new SecretResponseMask(injected.ToArray(),leaseTargets.ToArray());
            ticket.Process=Process.Start(start) ?? throw new WorkbenchError("无法启动托管 MCP");
            ticket.Lease=lease;
            return mask;
        }
        catch
        {
            Clean(lease);
            throw;
        }
        finally
        {
            foreach(var entry in ticket.Server.Env) start.Environment.Remove(entry.Key);
        }
    }

    private void StopAndClean(Process process,SecretFileLease? lease)
    {
        Stop(process);
        if(lease!=null && process.WaitForExit(3000)) Clean(lease);
    }

    private void Clean(SecretFileLease? lease)
    {
        try { lease?.Dispose(); }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or WorkbenchError)
        { log.LogWarning("Could not remove an MCP file lease: {Type}",error.GetType().Name); }
    }

    private static async Task CopyResponses(StreamReader source,Stream output,SecretResponseMask mask,CancellationToken ct)
    {
        using var writer=new StreamWriter(output,new UTF8Encoding(false),leaveOpen:true) {AutoFlush=true};
        while(await source.ReadLineAsync(ct) is { } line)
        {
            using var message=JsonDocument.Parse(line);
            using var encoded=new MemoryStream();
            using(var json=new Utf8JsonWriter(encoded)) Redact(message.RootElement,json,mask);
            await writer.WriteLineAsync(Encoding.UTF8.GetString(encoded.GetBuffer(),0,(int)encoded.Length).AsMemory(),ct);
        }
    }

    internal static void Redact(JsonElement value,Utf8JsonWriter writer,SecretResponseMask mask,bool preserveEnvelope=true)
    {
        switch(value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach(var property in value.EnumerateObject())
                {
                    bool envelope=preserveEnvelope && writer.CurrentDepth==1 &&
                        property.Name is "jsonrpc" or "id" or "method" or "result" or "params" or "error";
                    writer.WritePropertyName(envelope ? property.Name : mask.Text(property.Name));
                    if(envelope && property.Name is "jsonrpc" or "id") property.Value.WriteTo(writer);
                    else Redact(property.Value,writer,mask,preserveEnvelope);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach(var item in value.EnumerateArray()) Redact(item,writer,mask,preserveEnvelope);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                string text=mask.Text(value.GetString()!);
                writer.WriteStringValue(preserveEnvelope?text:DiagnosticText.EngineMessage(text));
                break;
            case JsonValueKind.Number when mask.MatchesNumber(value.GetRawText()): writer.WriteStringValue(SecretResponseMask.Hidden); break;
            default: value.WriteTo(writer); break;
        }
    }

    private static void Stop(Process process)
    {
        try { if(!process.HasExited) process.Kill(entireProcessTree:true); }
        catch(InvalidOperationException) when(process.HasExited) { }
    }
}
