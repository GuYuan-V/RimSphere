using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RimSphere.Protocol;
using RimSphere.Transport;

namespace RimSphere.Server;

/// <summary>
/// Zero-privilege, unlimited-request HTTP/1.1 Public Server Directory embedded inside RimSphere.Server.
/// Uses raw TcpListener (no HttpListener/URLACL/admin required) so it runs identically on Windows and Linux.
/// </summary>
public sealed class PublicDirectoryServer : IAsyncDisposable
{
    public const int EntryTtlSeconds = 90;
    public const int MaxEntries = 500;
    private const int MaxHeaderBytes = 8192;
    private const int MaxBodyBytes = 4096;
    private const int MaxPostsPerMinutePerIp = 60;
    private const int MaxConcurrentConnections = 64;

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private sealed class StoredEntry
    {
        public required PublicDirectoryEntry Entry { get; set; }
        public required string TokenHash { get; set; }
        public long LastSeenUnix { get; set; }
    }

    private sealed class RateWindow
    {
        public long WindowStartUnix;
        public int Count;
    }

    private readonly TcpListener _listener;
    private readonly Action<string> _log;
    private readonly bool _allowLoopbackForTests;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _concurrency = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly object _gate = new();
    private readonly Dictionary<string, StoredEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RateWindow> _postRates = new(StringComparer.Ordinal);
    private Task? _acceptTask;

    public int BoundPort { get; private set; }

    public int LiveCount
    {
        get
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (_gate)
            {
                PruneExpiredLocked(now);
                return _entries.Count;
            }
        }
    }

    public PublicDirectoryServer(string bindAddress, int port, Action<string>? log = null, bool allowLoopbackForTests = false)
    {
        _log = log ?? (_ => { });
        _allowLoopbackForTests = allowLoopbackForTests;
        IPAddress ip = IPAddress.TryParse(bindAddress, out var parsed) ? parsed : IPAddress.Any;
        _listener = new TcpListener(ip, port);
    }

    public void Start()
    {
        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _log($"[RimSphere.Directory] HTTP directory listening on {((IPEndPoint)_listener.LocalEndpoint).Address}:{BoundPort}");
    }

    public (int StatusCode, string Message) UpsertLocal(PublicDirectoryHeartbeatRequest req) =>
        ProcessHeartbeat(req, isLocal: true);

    public void RemoveLocal(string host, int port, string serverToken)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(serverToken)) return;
        if (!PublicDirectoryClient.TryNormalizePublicEndpoint(
                ServerAccounts.Address(host, port), port, out string cleanHost, out int resolvedPort, _allowLoopbackForTests))
            return;
        string id = ServerAccounts.Address(cleanHost, resolvedPort);
        string hash = HashToken(serverToken);
        lock (_gate)
        {
            if (_entries.TryGetValue(id, out var existing) && FixedEquals(existing.TokenHash, hash))
                _entries.Remove(id);
        }
    }

    public PublicDirectoryListResponse BuildListResponse()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_gate)
        {
            PruneExpiredLocked(now);
            return new PublicDirectoryListResponse
            {
                ProtocolVersion = ProtocolConstants.ProtocolVersion,
                ServerUnixTime = now,
                Servers = _entries.Values
                    .Select(s => s.Entry)
                    .OrderByDescending(e => e.OnlinePlayers)
                    .ThenBy(e => e.ServerName, StringComparer.OrdinalIgnoreCase)
                    .ToList()
            };
        }
    }

    // Refresh the directory listing for a reporting server.
    private (int StatusCode, string Message) ProcessHeartbeat(PublicDirectoryHeartbeatRequest? req, bool isLocal)
    {
        if (req == null)
            return (400, "Invalid JSON payload.");
        if (string.IsNullOrWhiteSpace(req.ServerToken) || req.ServerToken.Trim().Length is < 8 or > 128)
            return (400, "ServerToken must be 8-128 characters.");
        if (!PublicDirectoryClient.TryNormalizePublicEndpoint(req.PublicHost, req.GamePort, out string cleanHost, out int gamePort, _allowLoopbackForTests))
            return (400, "PublicHost must be a valid public IP or domain name.");
        if (req.ProtocolVersion != ProtocolConstants.ProtocolVersion)
            return (400, $"ProtocolVersion mismatch (expected {ProtocolConstants.ProtocolVersion}).");

        string id = ServerAccounts.Address(cleanHost, gamePort);
        string tokenHash = HashToken(req.ServerToken.Trim());
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        lock (_gate)
        {
            PruneExpiredLocked(now);
            if (_entries.TryGetValue(id, out var existing))
            {
                if (!FixedEquals(existing.TokenHash, tokenHash))
                    return (403, "Endpoint is already registered with a different token.");
                if (req.Unlist)
                {
                    _entries.Remove(id);
                    return (200, "unlisted");
                }
            }
            else if (req.Unlist)
            {
                return (200, "not_listed");
            }
            else if (_entries.Count >= MaxEntries && !isLocal)
            {
                return (503, "Directory is full.");
            }

            string cleanName = PublicRoomListing.Text(req.ServerName, PublicRoomListing.NameLimit);
            if (cleanName.Length == 0)
                return (400, "ServerName is required.");

            var entry = new PublicDirectoryEntry
            {
                ServerId = id,
                PublicHost = cleanHost,
                GamePort = gamePort,
                ServerName = cleanName,
                ServerDescription = PublicRoomListing.Text(req.ServerDescription, PublicRoomListing.DescriptionLimit),
                GameVersionPrefix = PublicRoomListing.Text(req.GameVersionPrefix, 16),
                ProtocolVersion = req.ProtocolVersion,
                OnlinePlayers = Math.Clamp(req.OnlinePlayers, 0, 65535),
                MaxPlayers = Math.Clamp(req.MaxPlayers, 1, 65535),
                PasswordProtected = req.PasswordProtected,
                RequiredModsCount = Math.Clamp(req.RequiredModsCount, 0, 4096),
                LastHeartbeatUnix = now
            };
            _entries[id] = new StoredEntry
            {
                Entry = entry,
                TokenHash = tokenHash,
                LastSeenUnix = now
            };
            return (200, "ok");
        }
    }

    private void PruneExpiredLocked(long nowUnix)
    {
        List<string>? dead = null;
        foreach (var (k, v) in _entries)
        {
            if (nowUnix - v.LastSeenUnix > EntryTtlSeconds)
                (dead ??= new()).Add(k);
        }
        if (dead != null)
            foreach (string k in dead) _entries.Remove(k);
    }

    private bool AllowPostFromIp(string ip)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_gate)
        {
            if (_postRates.Count > 2048)
            {
                var stale = _postRates.Where(kv => now - kv.Value.WindowStartUnix > 120).Select(kv => kv.Key).ToList();
                foreach (var k in stale) _postRates.Remove(k);
            }
            if (!_postRates.TryGetValue(ip, out var win) || now - win.WindowStartUnix >= 60)
            {
                _postRates[ip] = new RateWindow { WindowStartUnix = now, Count = 1 };
                return true;
            }
            if (win.Count >= MaxPostsPerMinutePerIp) return false;
            win.Count++;
            return true;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { continue; }

            if (!await _concurrency.WaitAsync(0, ct).ConfigureAwait(false))
            {
                client.Dispose();
                continue;
            }

            _ = Task.Run(async () =>
            {
                try { await HandleConnectionAsync(client, ct).ConfigureAwait(false); }
                finally
                {
                    client.Dispose();
                    _concurrency.Release();
                }
            }, CancellationToken.None);
        }
    }

    // Handle one public directory request.
    private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(TimeSpan.FromSeconds(5));
            using NetworkStream stream = client.GetStream();

            var req = await ReadHttpRequestAsync(stream, ioCts.Token).ConfigureAwait(false);
            if (req == null)
            {
                await WriteJsonAsync(stream, 400, "Bad Request", """{"ok":false,"error":"Malformed HTTP request"}""", null, ioCts.Token).ConfigureAwait(false);
                return;
            }

            string path = req.Path;
            int q = path.IndexOf('?');
            if (q >= 0) path = path[..q];

            if (string.Equals(req.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                await WriteOptionsAsync(stream, ioCts.Token).ConfigureAwait(false);
                return;
            }

            if (string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                if (path is "/" or "/health")
                {
                    string json = JsonSerializer.Serialize(new { ok = true, service = "RimSphere.Directory", servers = LiveCount, protocol = ProtocolConstants.ProtocolVersion });
                    await WriteJsonAsync(stream, 200, "OK", json, "no-store", ioCts.Token).ConfigureAwait(false);
                    return;
                }
                if (path is "/api/v1/servers" or "/servers")
                {
                    string json = JsonSerializer.Serialize(BuildListResponse(), JsonOpts);
                    await WriteJsonAsync(stream, 200, "OK", json, "public, max-age=5", ioCts.Token).ConfigureAwait(false);
                    return;
                }
                await WriteJsonAsync(stream, 404, "Not Found", """{"ok":false,"error":"Not found"}""", null, ioCts.Token).ConfigureAwait(false);
                return;
            }

            if (string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase) &&
                path is "/api/v1/heartbeat" or "/heartbeat")
            {
                string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
                if (!AllowPostFromIp(remoteIp))
                {
                    await WriteJsonAsync(stream, 429, "Too Many Requests", """{"ok":false,"error":"Rate limit exceeded"}""", null, ioCts.Token).ConfigureAwait(false);
                    return;
                }
                PublicDirectoryHeartbeatRequest? hb;
                try
                {
                    hb = JsonSerializer.Deserialize<PublicDirectoryHeartbeatRequest>(req.Body, JsonOpts);
                }
                catch (JsonException)
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", """{"ok":false,"error":"Invalid JSON"}""", null, ioCts.Token).ConfigureAwait(false);
                    return;
                }
                var (status, msg) = ProcessHeartbeat(hb, isLocal: false);
                string statusText = status switch { 200 => "OK", 400 => "Bad Request", 403 => "Forbidden", 503 => "Service Unavailable", _ => "Error" };
                string json = JsonSerializer.Serialize(new { ok = status == 200, message = msg });
                await WriteJsonAsync(stream, status, statusText, json, "no-store", ioCts.Token).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(stream, 405, "Method Not Allowed", """{"ok":false,"error":"Method not allowed"}""", null, ioCts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private sealed record HttpRequest(string Method, string Path, string Body);

    private static async Task<HttpRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        int total = 0;
        int headerEnd = -1;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n == 0) return null;
            total += n;
            headerEnd = FindHeaderEnd(buffer.AsSpan(0, total));
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null;

        string headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        string[] start = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (start.Length < 2) return null;

        int contentLength = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(lines[i][15..].Trim(), out contentLength) || contentLength < 0 || contentLength > MaxBodyBytes)
                    return null;
                break;
            }
        }

        int bodyStart = headerEnd + 4;
        int already = total - bodyStart;
        if (contentLength == 0)
            return new HttpRequest(start[0], start[1], string.Empty);

        var bodyBytes = new byte[contentLength];
        int copied = Math.Min(already, contentLength);
        if (copied > 0) Buffer.BlockCopy(buffer, bodyStart, bodyBytes, 0, copied);
        while (copied < contentLength)
        {
            int n = await stream.ReadAsync(bodyBytes.AsMemory(copied, contentLength - copied), ct).ConfigureAwait(false);
            if (n == 0) return null;
            copied += n;
        }
        return new HttpRequest(start[0], start[1], Encoding.UTF8.GetString(bodyBytes));
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == (byte)'\r' && span[i + 1] == (byte)'\n' &&
                span[i + 2] == (byte)'\r' && span[i + 3] == (byte)'\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteOptionsAsync(NetworkStream stream, CancellationToken ct)
    {
        const string resp =
            "HTTP/1.1 204 No Content\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
            "Access-Control-Allow-Headers: Content-Type\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(
        NetworkStream stream,
        int code,
        string reason,
        string json,
        string? cacheControl,
        CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {code} {reason}\r\n");
        sb.Append("Content-Type: application/json; charset=utf-8\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        if (!string.IsNullOrEmpty(cacheControl))
            sb.Append($"Cache-Control: {cacheControl}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        byte[] header = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("RimSphereDir::" + token)));

    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        if (_acceptTask != null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { }
        }
        _concurrency.Dispose();
        _cts.Dispose();
    }
}
