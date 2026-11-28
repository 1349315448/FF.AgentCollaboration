using Microsoft.AspNetCore.Http.Features;

namespace FF.AgentCollaboration.Signaling;

// One signaling instance owns this directory. Room tickets confine transfers to the two participants.
internal sealed class SignalingFileRelay(InvitationRooms rooms,string root,long maxBytes,long quotaBytes)
{
    private readonly Lock gate=new();
    private readonly Dictionary<string,long> reservations=[];
    private string Uploading => Path.Combine(root,"uploading");
    private string Ready => Path.Combine(root,"ready");
    private DateTimeOffset nextCleanup;
    private static readonly TimeSpan Lifetime=TimeSpan.FromDays(1);

    internal async Task<IResult> Upload(Guid id,Guid file,HttpContext context)
    {
        string? ticket=SignalingSocket.Bearer(context.Request);
        if (rooms.PairedRole(id,ticket) is not bool host) return Results.Unauthorized();
        if (context.Request.ContentLength is not long length || length>maxBytes || length<0)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        var body=context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (body is {IsReadOnly:false}) body.MaxRequestBodySize=maxBytes;
        string key=Key(id,file,host);
        string temporary=Path.Combine(Uploading,key+".part");
        lock(gate)
        {
            Cleanup();
            if (Find(key) is string prior)
                return new FileInfo(prior).Length==length ? Results.NoContent() : Results.Conflict();
            long used=Directory.Exists(Ready)
                ? Directory.EnumerateFiles(Ready,"*.blob",SearchOption.AllDirectories).Sum(path=>new FileInfo(path).Length) : 0;
            if (reservations.ContainsKey(key)) return Results.Conflict();
            if (used+reservations.Values.Sum()+length>quotaBytes) return Results.StatusCode(507);
            reservations.Add(key,length);
        }
        try
        {
            PrivateDirectory(Uploading);
            var options=new FileStreamOptions {Mode=FileMode.Create,Access=FileAccess.Write,Share=FileShare.None};
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
            await using(var output=new FileStream(temporary,options))
            {
                await context.Request.Body.CopyToAsync(output,context.RequestAborted);
                if (output.Length!=length) return Results.BadRequest();
            }
            if (rooms.PairedRole(id,ticket)!=host) return Results.Unauthorized();
            lock(gate)
            {
                string directory=Path.Combine(Ready,DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"));
                PrivateDirectory(directory);
                File.SetLastWriteTimeUtc(temporary,DateTime.UtcNow);
                File.Move(temporary,Path.Combine(directory,key+".blob"));
            }
            return Results.NoContent();
        }
        finally
        {
            lock(gate)
            {
                reservations.Remove(key);
                File.Delete(temporary);
            }
        }
    }

    internal IResult Download(Guid id,Guid file,HttpRequest request)
    {
        if (rooms.PairedRole(id,SignalingSocket.Bearer(request)) is not bool host) return Results.Unauthorized();
        lock(gate)
        {
            Cleanup();
            if (Find(Key(id,file,!host)) is not string path) return Results.NotFound();
            return Results.File(new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete),
                "application/octet-stream",enableRangeProcessing:true);
        }
    }

    internal async Task Maintain(CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do { lock(gate) Cleanup(); } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private string? Find(string key)
    {
        var now=DateTimeOffset.UtcNow;
        foreach (var date in new[]{now,now-Lifetime})
        {
            string path=Path.Combine(Ready,date.ToString("yyyy-MM-dd"),key+".blob");
            if (File.Exists(path) && File.GetLastWriteTimeUtc(path)>now.UtcDateTime-Lifetime) return path;
        }
        return null;
    }

    private void Cleanup()
    {
        var now=DateTimeOffset.UtcNow;
        if (now<nextCleanup) return;
        nextCleanup=now.AddMinutes(1);
        if (Directory.Exists(Uploading))
            foreach (string path in Directory.EnumerateFiles(Uploading,"*.part"))
                if (!reservations.ContainsKey(Path.GetFileNameWithoutExtension(path)) &&
                    File.GetLastWriteTimeUtc(path)<now.UtcDateTime.AddMinutes(-30)) File.Delete(path);
        if (Directory.Exists(Ready))
            foreach (string directory in Directory.EnumerateDirectories(Ready))
            {
                foreach (string path in Directory.EnumerateFiles(directory,"*.blob"))
                    if (File.GetLastWriteTimeUtc(path)<=now.UtcDateTime-Lifetime) File.Delete(path);
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
    }

    private static string Key(Guid room,Guid file,bool host) => $"{room:N}-{file:N}-{(host?"host":"guest")}";

    private static void PrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
    }
}
