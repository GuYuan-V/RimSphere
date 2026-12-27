using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace RimSphere.Transport;

// WebSocket messages carry the existing length-prefixed game stream. One reader,
// one writer. No text, extensions, HTTP redirects, or arbitrary request paths.
internal sealed class GameWebSocket(WebSocket socket, IDisposable? owner = null) : Stream
{
    internal const string Path = "/rimsphere";

    internal static async Task<RimSphereConnection> ConnectAsync(string host, int port,
        IPAddress[] addresses, CancellationToken ct, SocketsHttpHandler? handler = null)
    {
        IPEndPoint? peer = null;
        handler ??= new SocketsHttpHandler();
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        handler.UseProxy = false;
        // Dial only the checked addresses. The URI, Host header and TLS
        // certificate name always refer to the user-entered service name.
        handler.ConnectCallback = async (_, token) =>
        {
            var tcp = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await tcp.ConnectAsync(addresses, port, token).ConfigureAwait(false);
                peer = (IPEndPoint)tcp.RemoteEndPoint!;
                return new NetworkStream(tcp, ownsSocket: true);
            }
            catch { tcp.Dispose(); throw; }
        };
        var invoker = new HttpMessageInvoker(handler);
        var ws = new ClientWebSocket();
        try
        {
            await ws.ConnectAsync(new UriBuilder("wss", host, port, Path).Uri, invoker, ct).ConfigureAwait(false);
            return new RimSphereConnection(new GameWebSocket(ws, invoker), peer!);
        }
        catch
        {
            ws.Dispose();
            invoker.Dispose();
            throw;
        }
    }

    // The TLS endpoint (e.g. a reverse proxy or Tunnel) forwards HTTP/1.1
    // upgrades to the ordinary game listener. Never trust forwarding headers.
    internal static async Task<GameWebSocket?> AcceptAsync(TcpClient tcp, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var prefix = new byte[4];
        while (true)
        {
            int count = await tcp.Client.ReceiveAsync(prefix, SocketFlags.Peek, token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            if (!"GET "u8.StartsWith(prefix.AsSpan(0, count))) return null;
            if (count == prefix.Length) break;
            await Task.Delay(5, token).ConfigureAwait(false);
        }

        var stream = tcp.GetStream();
        byte[] header = new byte[8192];
        int used = 0;
        while (true)
        {
            if (used == header.Length) throw new InvalidDataException("WebSocket request too long.");
            int n = await stream.ReadAsync(header.AsMemory(used), token).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            used += n;
            int end = header.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
            if (end < 0) continue;
            if (end + 4 != used) throw new InvalidDataException("Unexpected pipelined request.");
            break;
        }

        string[] lines = Encoding.ASCII.GetString(header, 0, used - 4).Split("\r\n");
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0 || !fields.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim()))
                throw new InvalidDataException("Invalid WebSocket headers.");
        }
        if (lines[0] != $"GET {Path} HTTP/1.1" || fields.ContainsKey("Origin") ||
            !fields.ContainsKey("Host") || fields.ContainsKey("Transfer-Encoding") ||
            fields.GetValueOrDefault("Content-Length", "0") != "0" ||
            !string.Equals(fields.GetValueOrDefault("Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase) ||
            !fields.GetValueOrDefault("Connection", "").Split(',').Any(x => x.Trim().Equals("Upgrade", StringComparison.OrdinalIgnoreCase)) ||
            fields.GetValueOrDefault("Sec-WebSocket-Version") != "13" ||
            !fields.TryGetValue("Sec-WebSocket-Key", out string? key) ||
            !Convert.TryFromBase64String(key, new byte[16], out int length) || length != 16)
            throw new InvalidDataException("Expected RimSphere WebSocket upgrade.");

        // RFC 6455 section 4.2.2 requires this exact handshake transform.
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var reply = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
            $"Connection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
        await stream.WriteAsync(reply, token).ConfigureAwait(false);
        return new GameWebSocket(WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(30)));
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return 0;
            if (result.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException("Expected binary data.");
            if (result.Count != 0) return result.Count;
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        socket.SendAsync(buffer, WebSocketMessageType.Binary, true, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            socket.Dispose();
            owner?.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
