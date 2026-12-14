using FF.AgentCollaboration.Application;
using Microsoft.Extensions.Hosting;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class DesktopLifetime
{
    internal static void Attach(IHostApplicationLifetime lifetime)
    {
        void Notify(DesktopNotice notice)
        {
            try { Console.WriteLine($"FF_DESKTOP {notice}"); }
            catch (IOException) { lifetime.StopApplication(); }
        }
        DesktopNotices.Raised+=Notify;
        lifetime.ApplicationStopping.Register(()=>DesktopNotices.Raised-=Notify);
        // Only the desktop launcher holds the write end. EOF also covers a shell crash.
        _=Task.Run(()=>
        {
            try
            {
                while (Console.ReadLine() is { } line && line!="FF_DESKTOP_STOP") { }
            }
            catch (IOException) { }
            if (!lifetime.ApplicationStopping.IsCancellationRequested) lifetime.StopApplication();
        });
    }
}
