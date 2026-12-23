using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FF.AgentCollaboration.Transport;

namespace FF.AgentCollaboration.Protocols;

internal sealed class RemoteFrames(WebSocket socket, byte[] incoming, byte[] outgoing, CancellationToken connection) : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int TagLength = 16;
    private const int MaxFrame = 96 * 1024;
    private readonly AesGcm decrypt = new(incoming,TagLength);
    private readonly AesGcm encrypt = new(outgoing,TagLength);
    private readonly SemaphoreSlim writer = new(1);
    private ulong readCounter, writeCounter;
    private RtcWorker? peer;
    internal void Upgrade(RtcWorker worker)
    {
        // Switch only between complete encrypted messages. Keep both nonce sequences.
        if (pendingRead!=null || peer!=null) throw new InvalidOperationException("传输通道尚未就绪");
        peer=worker;
    }

    internal static string GuestHash(byte[] secret) => Convert.ToHexString(
        SHA256.HashData(Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(secret,"ff-portal-guest-v1"u8)))));

    internal static async Task<RemoteFrames> Accept(WebSocket socket, byte[] secret, Guid room, CancellationToken ct)
    {
        byte[] peer = await Read(socket,ct);
        if (peer.Length != 32) throw new IOException("无效的远程设备握手");
        byte[] host = RandomNumberGenerator.GetBytes(32);
        await socket.SendAsync(host.AsMemory(),WebSocketMessageType.Binary,true,ct);
        byte[] salt = [..peer,..host];
        string prefix = "ff-portal-v1/" + room.ToString("N") + "/";
        return new(socket,
            HKDF.DeriveKey(HashAlgorithmName.SHA256,secret,32,salt,Encoding.ASCII.GetBytes(prefix+"guest")),
            HKDF.DeriveKey(HashAlgorithmName.SHA256,secret,32,salt,Encoding.ASCII.GetBytes(prefix+"host")),ct);
    }

    // One reader. Timing out negotiation must not abort the WebSocket or consume
    // the first relay frame. The proxy resumes the same read before decrypting.
    private Task<byte[]>? pendingRead;

    internal async Task<T> Receive<T>(CancellationToken ct, CancellationToken waitLimit=default)
    {
        var packet = peer==null ? await (pendingRead ??= Read(socket,ct)).WaitAsync(waitLimit) :
            (await peer.Read(ct,132_000)).GetProperty("frame").GetBytesFromBase64();
        pendingRead=null;
        if (packet.Length <= TagLength) throw new IOException("无效的远程数据包");
        var message = new byte[packet.Length - TagLength];
        decrypt.Decrypt(Nonce(++readCounter),packet.AsSpan(0,message.Length),packet.AsSpan(message.Length),message);
        return JsonSerializer.Deserialize<T>(message,Json) ?? throw new IOException("远程数据包为空");
    }

    internal async Task Send(object message, CancellationToken ct)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(message,Json);
        if (plaintext.Length + TagLength > MaxFrame) throw new IOException("远程数据包过大");
        await writer.WaitAsync(ct);
        try
        {
            // A request can cancel before reserving a nonce, never halfway through its frame.
            ct.ThrowIfCancellationRequested();
            var packet = new byte[plaintext.Length + TagLength];
            encrypt.Encrypt(Nonce(++writeCounter),plaintext,packet.AsSpan(0,plaintext.Length),packet.AsSpan(plaintext.Length));
            if(peer==null) await socket.SendAsync(packet.AsMemory(),WebSocketMessageType.Binary,true,connection);
            else await peer.Write(new {frame=packet},connection);
        }
        finally { writer.Release(); }
    }

    private static byte[] Nonce(ulong counter)
    {
        var result = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(result.AsSpan(4),counter);
        return result;
    }

    private static async Task<byte[]> Read(WebSocket socket,CancellationToken ct)
    {
        byte[] result = new byte[MaxFrame];
        int length = 0;
        do
        {
            var frame = await socket.ReceiveAsync(result.AsMemory(length),ct);
            if (frame.MessageType != WebSocketMessageType.Binary) throw new IOException("远程设备已断开");
            length += frame.Count;
            if (frame.EndOfMessage) return result[..length];
        } while (length < result.Length);
        throw new IOException("远程数据包过大");
    }

    public void Dispose()
    {
        writer.Dispose();
        decrypt.Dispose();
        encrypt.Dispose();
    }
}
