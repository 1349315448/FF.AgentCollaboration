using System.Text.Json;
using FF.AgentCollaboration.Infrastructure.Storage;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace FF.AgentCollaboration.Application;

internal sealed class ChatChangeTracker
{
    private long revision;

    internal void Refresh(WorkbenchStore state,WorkbenchEvents events)
    {
        var changes = state.ChatChanges(revision);
        if (changes.Count == 0) { events.RefreshState(); return; }
        revision = changes[^1].Revision;
        if (changes.Count == 1 && changes[0].Topic.Length > 0) events.RefreshTopic(changes[0].Topic);
        else events.RefreshPages();
    }
}

// 通道只存“状态已变”，消息正文和认领状态始终由 SQLite 管理。
internal sealed class WorkbenchEvents
{
    private readonly Channel<bool> delivery = Channel.CreateBounded<bool>(1);
    private readonly Dictionary<Channel<bool>,PendingChange> pages = new();
    private readonly string epoch = Guid.NewGuid().ToString("N");
    private long revision;

    // Every subscriber keeps one union of changes since its last frame, never an event backlog.
    private sealed class PendingChange
    {
        internal long From = -1;
        internal bool State = true;
        internal bool Chat = true;
        internal string? Topic;

        internal void Merge(bool state,bool chat,string? topic)
        {
            State |= state;
            if (!chat) return;
            Topic = !Chat || Topic == topic ? topic : null;
            Chat = true;
        }

        internal string Frame(string epoch,long revision)
        {
            var frame = new { epoch,revision,from=From,scope=Chat ? State ? "both" : "chat" : "state",topic=Topic };
            From=revision;
            State=Chat=false;
            Topic=null;
            return JsonSerializer.Serialize(frame);
        }
    }

    internal object Revision()
    {
        lock (pages) return new { epoch,revision };
    }
    private readonly object ownerLock = new();
    private sealed class View(Guid id)
    {
        internal Guid Id { get; } = id;
        internal CancellationTokenSource Lifetime { get; } = new();
        internal int Streams { get; set; }
    }
    internal const string LocalDevice = "local";
    private readonly Dictionary<string, View> owners = new(StringComparer.Ordinal);
    private bool localLocked;
    private CancellationTokenSource localExposure = new();
    internal int? NotifyPort { get; set; }
    internal WindowActivityReconciler WindowActivity { get; }

    internal WorkbenchEvents() => WindowActivity = new(TimeProvider.System, StateChanged);

    internal bool LocalLocked { get { lock (ownerLock) return localLocked; } }
    internal CancellationToken LocalExposure { get { lock (ownerLock) return localExposure.Token; } }

    internal bool HasUnlockedPage
    {
        get { lock (ownerLock) return owners.Any(entry => entry.Value.Streams > 0 && (entry.Key != LocalDevice || !localLocked)); }
    }

    internal void SetLocalLock(bool value)
    {
        CancellationTokenSource? previous = null;
        lock (ownerLock)
        {
            if (localLocked == value) return;
            localLocked = value;
            if (value) previous = localExposure;
            else localExposure = new CancellationTokenSource();
        }
        previous?.Cancel();
        Changed();
    }

    internal Guid OpenPage(string device = LocalDevice)
    {
        var id = Guid.NewGuid();
        View? previous;
        lock (ownerLock)
        {
            owners.TryGetValue(device, out previous);
            owners[device] = new View(id);
        }
        previous?.Lifetime.Cancel();
        RefreshPages();
        return id;
    }

    private View? CurrentView(string device, Guid id, bool resumeAfterRestart)
    {
        if (!owners.TryGetValue(device, out var view) && resumeAfterRestart)
        {
            view = new View(id);
            owners.Add(device, view);
        }
        return view?.Id == id ? view : null;
    }

    internal CancellationToken PageClosed(Guid id, string device = LocalDevice)
    {
        lock (ownerLock) return CurrentView(device,id,false)?.Lifetime.Token ?? new CancellationToken(true);
    }

    internal bool ActivePage(Guid id,string device)
    {
        lock (ownerLock) return (device!=LocalDevice || !localLocked) &&
            CurrentView(device,id,false) is { Streams:>0 } view && !view.Lifetime.IsCancellationRequested;
    }

    internal bool DeviceOnline(string device)
    {
        lock (ownerLock) return owners.TryGetValue(device, out var view) && view.Streams > 0;
    }

    internal int OtherRemoteDevicesOnline(string device)
    {
        lock(ownerLock) return owners.Count(entry=>entry.Key!=device && entry.Key.StartsWith("device:",StringComparison.Ordinal) && entry.Value.Streams>0);
    }

    internal void DisconnectDevice(string device)
    {
        View? view;
        lock (ownerLock)
        {
            if (!owners.TryGetValue(device, out view)) return;
            // 留下新的页面编号，断开的旧页不能自行恢复认领。
            owners[device] = new View(Guid.NewGuid());
        }
        view.Lifetime.Cancel();
        RefreshPages();
    }

    internal void Wake() => delivery.Writer.TryWrite(true);
    internal ValueTask<bool> WaitAsync(CancellationToken ct) => delivery.Reader.ReadAsync(ct);

    internal void Changed()
    {
        Wake();
        RefreshPages();
    }

    internal void RefreshPages()
    {
        Publish(true,true,null);
    }

    internal void StateChanged() { Wake(); RefreshState(); }
    internal void RefreshState() => Publish(true,false,null);
    internal void RefreshTopic(string topic) => Publish(true,true,topic);
    internal void TopicChanged(string topic,bool snapshot=true) { Wake(); Publish(snapshot,true,topic); }

    private void Publish(bool state,bool chat,string? topic)
    {
        lock (pages)
        {
            revision++;
            foreach (var (page,pending) in pages)
            {
                pending.Merge(state,chat,topic);
                page.Writer.TryWrite(true);
            }
        }
    }

    internal async IAsyncEnumerable<string> Subscribe([EnumeratorCancellation] CancellationToken ct, Guid? pageId = null,
        string device = LocalDevice,bool scoped=false)
    {
        var page = Channel.CreateBounded<bool>(1);
        View? view = null;
        if (pageId is Guid id)
        {
            lock (ownerLock)
            {
                view = CurrentView(device, id, resumeAfterRestart:device==LocalDevice);
                if (view != null) view.Streams++;
            }
            if (view == null) { yield return "replaced"; yield break; }
        }
        var pending=new PendingChange();
        lock (pages) pages.Add(page,pending);
        if(device.StartsWith("device:",StringComparison.Ordinal))RefreshPages();
        try
        {
            var closed = view?.Lifetime.Token ?? CancellationToken.None;
            while (!closed.IsCancellationRequested)
            {
                string frame;
                lock (pages)
                {
                    page.Reader.TryRead(out _);
                    frame=scoped ? pending.Frame(epoch,revision) : "state";
                }
                yield return device == LocalDevice && LocalLocked ? "locked" : frame;
                await page.Reader.ReadAsync(ct);
            }
            yield return "replaced";
        }
        finally
        {
            if (view != null) lock (ownerLock) view.Streams--;
            lock (pages) pages.Remove(page);
            if(device.StartsWith("device:",StringComparison.Ordinal))RefreshPages();
        }
    }
}
