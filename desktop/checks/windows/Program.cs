using System.Text.Json;
using System.IO;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var url = new Uri(args[0]);
        if (url.Scheme != "http" || url.Host != "127.0.0.1" || url.Port == 5186 || url.AbsolutePath != "/")
            throw new ArgumentException("Use an isolated loopback workbench");
        var result = 1;
        using var form = new Form { ShowInTaskbar=false, Opacity=0, Width=1100, Height=800 };
        using var browser = new WebView2 { Dock=DockStyle.Fill };
        form.Controls.Add(browser);
        form.Shown += async (_,_) =>
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null,args[1]);
                Console.WriteLine("WebView2 " + env.BrowserVersionString);
                await browser.EnsureCoreWebView2Async(env);
                var core = browser.CoreWebView2;
                var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                core.ProcessFailed += (_,e) => {
                    Console.Error.WriteLine($"Process failure: {e.ProcessFailedKind}, 0x{e.ExitCode:x8}");
                    if(e.ProcessFailedKind==CoreWebView2ProcessFailedKind.BrowserProcessExited)
                        ready.TrySetResult(false);
                };
                core.NavigationStarting += (_,e) => {
                    Console.WriteLine("Navigation "+e.Uri);
                    e.Cancel = new Uri(e.Uri).Authority != url.Authority;
                };
                core.DOMContentLoaded += (_,e) => ready.TrySetResult(true);
                core.NavigationCompleted += (_,e) => {
                    Console.WriteLine(e.WebErrorStatus);
                    ready.TrySetResult(e.IsSuccess);
                };
                core.Navigate(url.AbsoluteUri);
                if (!await ready.Task.WaitAsync(TimeSpan.FromSeconds(25))) throw new Exception("Navigation failed");
                var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"probe.js"));
                await core.ExecuteScriptAsync("window.probeProject="+JsonSerializer.Serialize(args[2])+";"+script);
                for (int i=0;i<150 && await core.ExecuteScriptAsync("window.probeReady===true")!="true";i++)
                    await Task.Delay(100);
                await core.CallDevToolsProtocolMethodAsync("Input.imeSetComposition",
                    """{"text":"中文","selectionStart":2,"selectionEnd":2}""");
                await core.CallDevToolsProtocolMethodAsync("Input.insertText","""{"text":"中文"}""");
                await Task.Delay(500);
                var json = await core.ExecuteScriptAsync("window.probeResult");
                Console.WriteLine(json);
                using var report = JsonDocument.Parse(json);
                if (new[]{"xterm","ime","sse","clipboard","upload","csp"}.All(k=>
                    report.RootElement.TryGetProperty(k,out var v) && v.ValueKind==JsonValueKind.True)) result=0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { form.Close(); }
        };
        Application.Run(form);
        return result;
    }
}
