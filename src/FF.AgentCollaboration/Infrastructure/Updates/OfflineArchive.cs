using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FF.AgentCollaboration.Updates;

// 只读取固定长度的封装头。还原后必须验签和核对整包摘要，校验前绝不解压。
internal static class OfflineArchive
{
    private static UpdateFailure Invalid()=>new("未找到离线签名，请选择支持本地更新的官方工作台压缩包。");
    private static int Length(byte[] bytes,int offset)=>BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));

    internal static async Task<LocalUpdate> Read(ManagedUpdates updates,Stream body,CancellationToken ct)
    {
        var root=UpdateSupervisor.Root??throw new UpdateFailure("请通过受管启动器打开工作台");
        var file=new FileStream(Path.Combine(root,Guid.NewGuid().ToString("N")+".upload"),FileMode.CreateNew,
            FileAccess.ReadWrite,FileShare.None,65536,FileOptions.Asynchronous|FileOptions.DeleteOnClose);
        try
        {
            await ManagedUpdates.CopyBounded(body,file,ManagedUpdates.ArchiveLimit,ct);
            if(file.Length<22)throw Invalid();
            var header=new byte[16];
            file.Position=0;
            await file.ReadExactlyAsync(header,ct);
            long start=0;
            byte[] proof;
            if(header.AsSpan(0,4).SequenceEqual("PK\x03\x04"u8))
            {
                file.Position=file.Length-6;
                var footer=new byte[6];
                await file.ReadExactlyAsync(footer,ct);
                int n=Length(footer,0);
                long end=file.Length-6-n;
                if(!footer.AsSpan(2).SequenceEqual("FF01"u8) || end<22 || n is 0 or >=16384)throw Invalid();
                file.Position=end-22;
                var record=new byte[22];
                await file.ReadExactlyAsync(record,ct);
                if(!record.AsSpan(0,4).SequenceEqual("PK\x05\x06"u8) || Length(record,20)!=n+6)throw Invalid();
                proof=new byte[n];
                await file.ReadExactlyAsync(proof,ct);
                file.SetLength(end);
                file.Position=end-2;
                await file.WriteAsync(new byte[2],ct);
            }
            else if(header[0]==31 && header[1]==139 && header[2]==8 && (header[3]&6)==4)
            {
                int n=Length(header,14);
                if(n is 0 or >=16384 || Length(header,10)!=n+4 || header[12]!='F' || header[13]!='F')throw Invalid();
                proof=new byte[n];
                await file.ReadExactlyAsync(proof,ct);
                // 从扩展头末尾向前还原 gzip 前十字节，无需挪动后面的压缩数据。
                start=n+6;
                header[3]&=0xfb;
                file.Position=start;
                await file.WriteAsync(header.AsMemory(0,10),ct);
            }
            else throw Invalid();
            var (release,asset)=await updates.VerifyManifest(proof,"ff-offline-v1",ct);
            if(asset==null || OperatingSystem.IsWindows()!=(start==0))
                throw new UpdateFailure("安装包与当前系统或处理器架构不匹配");
            if(!updates.Newer(release.Version))throw new UpdateFailure("请选择比当前版本更新的工作台安装包");
            file.Position=start;
            var digest=await SHA256.HashDataAsync(file,ct);
            if(!CryptographicOperations.FixedTimeEquals(digest,Convert.FromHexString(asset.Sha256)))
                throw new UpdateFailure("安装包校验失败，请检查系统架构或重新下载原始压缩包");
            file.Position=start;
            return new(release.Version,asset,file);
        }
        catch { await file.DisposeAsync(); throw; }
    }
}
