using System.Buffers.Binary;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GlDrive.Services.Remote;

// One reader and one serialized writer per ephemeral session. Counters are implicit.
internal sealed class Wire : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly AesGcm inbound, outbound;
    internal byte[] Hash { get; }
    private ulong read, written;
    private readonly SemaphoreSlim sendLock = new(1);
    private readonly WebSocket socket;
    internal Wire(WebSocket socket, byte[] secret, byte[] hash, bool desktop = true)
    {
        this.socket = socket;
        Hash = hash;
        AesGcm Direction(string info)
        {
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, hash, Encoding.ASCII.GetBytes(info));
            try { return new AesGcm(key, 16); } finally { CryptographicOperations.ZeroMemory(key); }
        }
        try {
            inbound = Direction(desktop ? "phone-to-pc" : "pc-to-phone");
            outbound = Direction(desktop ? "pc-to-phone" : "phone-to-pc");
        } finally { CryptographicOperations.ZeroMemory(secret); }
    }

    internal static byte[] Point(ECParameters key) => [4, ..key.Q.X!, ..key.Q.Y!];
    internal static ECParameters Import(byte[] point)
    {
        if (point.Length != 65 || point[0] != 4) throw new CryptographicException();
        return new() { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = point[1..33], Y = point[33..] } };
    }
    internal static async Task<Wire> Handshake(WebSocket socket, ECDsa identity, CancellationToken ct)
    {
        var hello = JsonSerializer.Deserialize<JsonElement>(await ReadFrame(socket, 2048, ct));
        if (hello.GetProperty("v").GetInt32() != 1 || hello.GetProperty("type").GetString() != "hello")
            throw new InvalidDataException();
        var phone = hello.GetProperty("key").GetBytesFromBase64();
        using var peer = ECDiffieHellman.Create(Import(phone));
        using var own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var key = Point(own.ExportParameters(false));
        var hash = SHA256.HashData((byte[])[.."GlDrive Remote v1"u8, ..phone, ..key]);
        var ack = JsonSerializer.SerializeToUtf8Bytes(new { type = "hello_ack", v = 1, key, signature = identity.SignHash(hash) });
        await socket.SendAsync(ack.AsMemory(), WebSocketMessageType.Binary, true, ct);
        return new Wire(socket, own.DeriveRawSecretAgreement(peer.PublicKey), hash);
    }
    internal static async Task<byte[]> ReadFrame(WebSocket socket, int max, CancellationToken ct)
    {
        using var data = new MemoryStream();
        var buffer = new byte[Math.Min(max,16384)];
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (received.MessageType != WebSocketMessageType.Binary || data.Length + received.Count > max)
                throw new InvalidDataException();
            data.Write(buffer, 0, received.Count);
            if (received.EndOfMessage) return data.ToArray();
        }
    }
    private static byte[] Nonce(ulong value)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), value);
        return nonce;
    }
    internal async Task<JsonElement> Receive(CancellationToken ct, int max = 65536)
    {
        var data = await ReadFrame(socket, max + 16, ct);
        if (data.Length < 16) throw new InvalidDataException();
        var plain = new byte[data.Length - 16];
        inbound.Decrypt(Nonce(checked(read++)), data.AsSpan(0,plain.Length), data.AsSpan(plain.Length), plain, Hash);
        return JsonSerializer.Deserialize<JsonElement>(plain);
    }
    internal async Task Send(object value, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > 4 * 1024 * 1024 + 1024) throw new InvalidDataException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await sendLock.WaitAsync(deadline.Token);
        try {
            var frame = new byte[bytes.Length+16];
            outbound.Encrypt(Nonce(checked(written++)), bytes, frame.AsSpan(0,bytes.Length), frame.AsSpan(bytes.Length), Hash);
            await socket.SendAsync(frame.AsMemory(),WebSocketMessageType.Binary,true,deadline.Token);
        } catch { socket.Abort(); throw; }
        finally { sendLock.Release(); }
    }
    public void Dispose() { inbound.Dispose(); outbound.Dispose(); sendLock.Dispose(); }
}

internal static class Upgrade
{
    internal static async Task<WebSocket> Accept(Stream stream, CancellationToken token)
    {
        var bytes = new byte[8192];
        int n = 0;
        while (n < bytes.Length) {
            if (await stream.ReadAsync(bytes.AsMemory(n,1),token) != 1) throw new EndOfStreamException();
            if (++n >= 4 && bytes.AsSpan(n-4,4).SequenceEqual("\r\n\r\n"u8)) break;
        }
        var lines = Encoding.ASCII.GetString(bytes,0,n).Split("\r\n");
        if (n == bytes.Length || lines[0] != "GET /remote HTTP/1.1") throw new InvalidDataException();
        var headers = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1).Where(x=>x.Length>0)) {
            int i = line.IndexOf(':');
            if (i < 1 || line[..i].Any(char.IsWhiteSpace) || !headers.TryAdd(line[..i],line[(i+1)..].Trim()))
                throw new InvalidDataException();
        }
        if (!headers.ContainsKey("Host") || headers.ContainsKey("Transfer-Encoding") ||
            headers.GetValueOrDefault("Content-Length","0") != "0" || headers.ContainsKey("Origin") ||
            !headers["Upgrade"].Equals("websocket",StringComparison.OrdinalIgnoreCase) ||
            !headers["Connection"].Split(',').Any(x=>x.Trim().Equals("Upgrade",StringComparison.OrdinalIgnoreCase)) ||
            headers["Sec-WebSocket-Version"] != "13" || Convert.FromBase64String(headers["Sec-WebSocket-Key"]).Length != 16)
            throw new InvalidDataException();
        string key = headers["Sec-WebSocket-Key"]+"258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key)));
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"),token);
        return WebSocket.CreateFromStream(stream, new WebSocketCreationOptions {
            IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(40)
        });
    }
}
