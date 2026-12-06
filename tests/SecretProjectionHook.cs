using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

// Test-only projection driver for hosts where the Windows sandbox cannot start ConPTY.
public static class StartupHook
{
    private const BindingFlags Internal=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;

    public static void Initialize()
    {
        string? folder=Environment.GetEnvironmentVariable("FF_TEST_SECRET_PROJECTION");
        if(folder==null) return;
        DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(listener=>{
            if(listener.Name!="Microsoft.Extensions.Hosting") return;
            listener.Subscribe(new Observer<KeyValuePair<string,object?>>(message=>{
                if(message.Key=="HostBuilt" && message.Value is IHost host) _=Watch(host,folder);
            }));
        }));
    }

    private static async Task Watch(IHost host,string folder)
    {
        var assembly=Assembly.Load("FF.AgentCollaboration");
        var launcherType=assembly.GetType("FF.AgentCollaboration.Application.SecretMcpLaunches",true)!;
        var launcher=host.Services.GetRequiredService(launcherType);
        var storeType=assembly.GetType("FF.AgentCollaboration.Infrastructure.Storage.WorkbenchStore",true)!;
        var lifetime=host.Services.GetRequiredService<IHostApplicationLifetime>();
        string input=Path.Combine(folder,"projection-request.json"), output=Path.Combine(folder,"projection-result.json");
        var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
        try
        {
            using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(30));
            while(await timer.WaitForNextTickAsync(lifetime.ApplicationStopping))
            {
                if(!File.Exists(input)) continue;
                try
                {
                    using var request=JsonDocument.Parse(File.ReadAllText(input));
                    File.Delete(input);
                    var fields=request.RootElement;
                    string grant=fields.GetProperty("grant").GetString()!;
                    using var db=(IDisposable)Activator.CreateInstance(storeType,Internal,null,[Path.Combine(folder,"state"),false,null],null)!;
                    object window=storeType.GetMethod("Caller",Internal)!.Invoke(db,[grant])!;
                    string project=(string)window.GetType().GetProperty("Project")!.GetValue(window)!;
                    object servers=fields.TryGetProperty("plugins",out var plugins) && plugins.GetBoolean()
                        ? assembly.GetType("FF.AgentCollaboration.Application.PluginProjection",true)!
                            .GetMethod("Mcps",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[db,window,NullLogger.Instance])!
                        : storeType.GetMethod("ManagedMcps",Internal)!.Invoke(db,null)!;
                    using var launch=(IDisposable)launcherType.GetMethod("Begin",Internal)!.Invoke(launcher,[window,grant])!;
                    var projected=(IEnumerable)launch.GetType().GetMethod("Project",Internal)!.Invoke(launch,[project,servers])!;
                    launch.GetType().GetMethod("Activate",Internal)!.Invoke(launch,null);
                    File.WriteAllText(output+".tmp",JsonSerializer.Serialize(projected,json));
                    File.Move(output+".tmp",output,overwrite:true);
                }
                catch(Exception error)
                {
                    File.WriteAllText(output,JsonSerializer.Serialize(new {error=(error.InnerException??error).Message},json));
                }
            }
        }
        catch(OperationCanceledException) when(lifetime.ApplicationStopping.IsCancellationRequested) { }
    }

    private sealed class Observer<T>(Action<T> receive) : IObserver<T>
    {
        public void OnNext(T value) => receive(value);
        public void OnCompleted() { }
        public void OnError(Exception error) => throw error;
    }
}
