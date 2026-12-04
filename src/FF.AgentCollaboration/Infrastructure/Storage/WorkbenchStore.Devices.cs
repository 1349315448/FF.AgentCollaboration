namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeDevices() => Exec("""
        CREATE TABLE IF NOT EXISTS remote_devices(room TEXT PRIMARY KEY, value TEXT NOT NULL);
        """);

    internal List<(string Room,string Value)> RemoteDevices() =>
        Read("SELECT room,value FROM remote_devices",row=>(row.GetString(0),row.GetString(1)));

    internal void CreateRemoteDevice(string room,string value) => Exec("INSERT INTO remote_devices VALUES($p0,$p1)",room,value);

    internal bool UpdateRemoteDevice(string room,string before,string after) =>
        Exec("UPDATE remote_devices SET value=$p2 WHERE room=$p0 AND value=$p1",room,before,after) == 1;

    internal void DeleteRemoteDevice(string room) => Exec("DELETE FROM remote_devices WHERE room=$p0",room);
}
