using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class DeviceRepository(StoreSession db)
{
    internal List<(string Room,string Value)> RemoteDevices() =>
        db.Read("SELECT room,value FROM remote_devices",row=>(row.GetString(0),row.GetString(1)));

    internal void CreateRemoteDevice(string room,string value) => db.Exec("INSERT INTO remote_devices VALUES($p0,$p1)",room,value);

    internal bool UpdateRemoteDevice(string room,string before,string after) =>
        db.Exec("UPDATE remote_devices SET value=$p2 WHERE room=$p0 AND value=$p1",room,before,after) == 1;

    internal void DeleteRemoteDevice(string room) => db.Exec("DELETE FROM remote_devices WHERE room=$p0",room);
}
