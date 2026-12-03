using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Engines;

// Large V4 snapshots arrive as CRC32-checked slices of a single UTF-8 JSON frame.
internal sealed class ZCodeWireFrames
{
    private sealed record Assembly(int Size,string Checksum,byte[]?[] Parts)
    {
        internal int Bytes,Count;
    }
    private readonly Dictionary<string,Assembly> pending=[];
    private int reserved;
    internal void Clear() { pending.Clear(); reserved=0; }

    internal JsonNode? Read(JsonNode wire)
    {
        if ((string?)wire["kind"]!="fragment") return wire["frame"] ?? wire;
        int count=(int?)wire["fragmentCount"]??0, index=(int?)wire["fragmentIndex"]??-1, size=(int?)wire["logicalBytes"]??0;
        if (count is <1 or >1024 || index<0 || index>=count || size<count || size>16*1024*1024 ||
            (string?)wire["logicalFrameId"] is not {Length:>0} id || (string?)wire["checksum"]?["algorithm"]!="crc32" ||
            (string?)wire["checksum"]?["value"] is not {Length:8} checksum || (string?)wire["dataBase64"] is not {} data)
            throw new IOException("ZCode 分片元数据不完整");
        if (!pending.TryGetValue(id,out var frame))
        {
            if (pending.Count>=32 || reserved+size>32*1024*1024) throw new IOException("ZCode 分片超出缓存上限");
            pending.Add(id,frame=new(size,checksum,new byte[count][]));
            reserved+=size;
        }
        if (count!=frame.Parts.Length || size!=frame.Size || checksum!=frame.Checksum || data.Length>2*1024*1024)
            throw new IOException("ZCode 分片信息不一致");
        byte[] bytes;
        try { bytes=Convert.FromBase64String(data); }
        catch (FormatException e) { throw new IOException("ZCode 分片编码异常",e); }
        if (frame.Parts[index] is {} previous)
        {
            if (!previous.AsSpan().SequenceEqual(bytes)) throw new IOException("ZCode 重复分片内容不同");
            return null;
        }
        frame.Parts[index]=bytes;
        frame.Bytes+=bytes.Length;
        if (frame.Bytes>size) throw new IOException("ZCode 分片长度异常");
        if (++frame.Count<count) return null;
        pending.Remove(id);
        reserved-=size;
        if (frame.Bytes!=size) throw new IOException("ZCode 帧长度异常");
        using var body=new MemoryStream(size);
        foreach (var part in frame.Parts) body.Write(part!);
        uint crc=uint.MaxValue;
        foreach (byte b in body.GetBuffer().AsSpan(0,size))
        {
            crc^=b;
            for (int bit=0;bit<8;bit++) crc=(crc>>1)^((crc&1)==0 ? 0u : 0xedb88320u);
        }
        if ((~crc).ToString("x8")!=checksum) throw new IOException("ZCode 帧校验失败");
        body.Position=0;
        return JsonNode.Parse(body) ?? throw new IOException("ZCode 帧为空");
    }
}
