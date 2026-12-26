using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class GroupFileRepository(StoreSession db)
{
    internal GroupFileRef[] QueueGroupFiles(string packet,string post,string[] paths,bool temporary)
    {
        if (paths.Length==0) return [];
        if (paths.Length>20) throw new WorkbenchError("每条消息最多附带 20 个文件");
        var queued=db.Read("""
            SELECT count(*),coalesce(sum(coalesce(f.disk_size,length(f.content))),0) FROM fed_send_file f
            WHERE f.dispatch IN (
                SELECT id FROM fed_outbox WHERE state IN ('awaiting_user','pending','sending')
                UNION ALL SELECT id FROM fed_group_mail WHERE delivery='pending'
            )
            """,r=>(Count:r.GetInt64(0),Bytes:r.GetInt64(1))).Single();
        var files=new List<GroupFileRef>();
        long size=0;
        // 整批先验名，避免后一个附件被拒后，前面的文件已写入发件目录。
        var attachments=paths.Distinct(ProjectFolders.Comparer).Select(path=>{
            string originalName=Path.GetFileName(path);
            return (path,name:PeerFileRepository.SafePeerName(new ChatUploadRepository(db).ChatUploadPath(post,path)?originalName[3..]:originalName, outgoing:true));
        }).ToArray();
        foreach(var (path,name) in attachments)
        {
            using var stream=ProjectFileBrowser.OpenVerified(path);
            size+=stream.Length;
            if (size>(temporary?WorkbenchStore.TemporaryChatLimit:WorkbenchStore.ChatUploadLimit) || size+queued.Bytes>2L*WorkbenchStore.TemporaryChatLimit || files.Count+queued.Count>=250)
                throw new WorkbenchError("待发送附件已达到上限");
            string id=Guid.NewGuid().ToString("N");
            StageGroupFile(id,name,stream);
            db.Exec("INSERT INTO fed_send_file(id,dispatch,name,content,disk_size,temporary) VALUES($p0,$p1,$p2,X'',$p3,$p4)",id,packet,name,stream.Length,temporary);
            files.Add(new(id,name,temporary));
        }
        return files.ToArray();
    }

    internal void CheckGroupUpload(string id,string token,string node,GroupFileRoute route)
    {
        var link=new GroupRosterRepository(db).AuthorizeGroup(id,token,node);
        CheckGroupIncomingFile(link,route);
    }

    internal void CheckGroupIncomingFile(GroupRosterRepository.GroupLink link,GroupFileRoute route)
    {
        var grant=new PeerAccessRepository(db).Grant(link.Id);
        if (!grant.GroupAllowsUpload || !new GroupReceiptRepository(db).GroupCanReceive(link,grant,route.Sender,route.Recipient))
            throw new FederationException(403,"upload_disabled");
    }

    internal void StageGroupUpload(string id,GroupFileRoute route,string file)
    {
        CheckGroupIncomingFile(new GroupRosterRepository(db).Group(id),route);
        if (db.Exec("INSERT OR IGNORE INTO fed_group_upload VALUES($p0,$p1,$p2,$p3)",file,route.Message,route.Sender,route.Recipient)==0 &&
            !db.Read("""
                SELECT 1 FROM fed_group_upload WHERE file=$p0 AND message=$p1 AND sender IS $p2 AND recipient IS $p3
                """,r=>true,file,route.Message,route.Sender,route.Recipient).Any())
            throw new FederationException(409,"upload_id_conflict");
    }

    private string GroupOutbox => Path.Combine(db.Root,"federation-outbox");

    private void StageGroupFile(string id,string name,FileStream input)
    {
        if (name.EndsWith(".md",StringComparison.OrdinalIgnoreCase))
        {
            WorkbenchStore.PeerAttachmentBytes(input,name,CancellationToken.None).GetAwaiter().GetResult();
            input.Position=0;
        }
        StorageDirectories.CreatePrivateDirectory(GroupOutbox);
        using var guard=WorkspaceDirectoryGuard.Open(GroupOutbox);
        string path=Path.Combine(GroupOutbox,id);
        using var file=guard.Create(path);
        input.CopyTo(file);
    }

    internal Stream OpenGroupFile(string id,byte[]? legacyContent) => legacyContent!=null
        ? new MemoryStream(legacyContent,writable:false)
        : ProjectFileBrowser.OpenVerified(Path.Combine(GroupOutbox,WorkbenchInput.Id(id)));

    internal GroupOutgoingFile[] OutgoingGroupFiles(string dispatch) => db.Read("""
        SELECT id,name,CASE WHEN disk_size IS NULL THEN content END FROM fed_send_file WHERE dispatch=$p0 ORDER BY rowid
        """,r=>new GroupOutgoingFile(r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:(byte[])r[2]),dispatch).ToArray();

    internal void CleanGroupOutbox()
    {
        if (!Directory.Exists(GroupOutbox)) return;
        using var guard=WorkspaceDirectoryGuard.Open(GroupOutbox);
        foreach (string path in Directory.EnumerateFiles(GroupOutbox))
            if (Guid.TryParseExact(Path.GetFileName(path),"N",out _) &&
                File.GetLastWriteTimeUtc(path)<DateTime.UtcNow.AddMinutes(-30) &&
                !db.Read("SELECT 1 FROM fed_send_file WHERE id=$p0",_=>true,Path.GetFileName(path)).Any())
                guard.Delete(path);
    }

    internal (string Name,Stream Content,bool Temporary) GroupOutboundFile(string id,string token,string node,string file)
    {
        var link=new GroupRosterRepository(db).AuthorizeGroup(id,token,node);
        var item=db.Read("""
            SELECT f.name,CASE WHEN f.disk_size IS NULL THEN f.content END,m.packet FROM fed_send_file f JOIN fed_group_mail m ON m.id=f.dispatch
            WHERE f.id=$p0 AND m.link=$p1 AND m.incoming=0 AND m.delivery='pending' AND m.checked>0
            """,r=>(Name:r.GetString(0),Bytes:r.IsDBNull(1)?null:(byte[])r[1],Packet:GroupRosterRepository.GroupDecode<GroupPacket>(r.GetString(2))),WorkbenchInput.Id(file),id).SingleOrDefault();
        if (item.Name==null) throw new FederationException(404,"file_expired");
        if (new GroupReceiptRepository(db).OutboundGroupDenial(link,new GroupRosterRepository(db).LocalGroupRoster(link,new PeerAccessRepository(db).Grant(link.Id)),item.Packet!)!=null)
            throw new FederationException(403,"upload_disabled");
        return (item.Name,OpenGroupFile(file,item.Bytes),item.Packet!.Files.Single(part=>part.Id==file).Temporary);
    }
}
