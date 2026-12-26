namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeDevices() => Exec("""
        CREATE TABLE IF NOT EXISTS remote_devices(room TEXT PRIMARY KEY, value TEXT NOT NULL);
        """);

    internal List<(string Room,string Value)> RemoteDevices() =>
        ReadSnapshot(() => new DeviceRepository(Db).RemoteDevices());

    internal void CreateRemoteDevice(string room,string value) =>
        Atomic(() => new DeviceRepository(Db).CreateRemoteDevice(room, value));

    internal bool UpdateRemoteDevice(string room,string before,string after) =>
        Atomic(() => new DeviceRepository(Db).UpdateRemoteDevice(room, before, after));

    internal void DeleteRemoteDevice(string room) =>
        Atomic(() => new DeviceRepository(Db).DeleteRemoteDevice(room));
}
