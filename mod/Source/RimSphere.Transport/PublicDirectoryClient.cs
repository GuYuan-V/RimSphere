using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using RimSphere.Protocol;

namespace RimSphere.Transport;

/// <summary>
/// HTTP public directory and advertised port cache. Game service discovery runs only on connect.
/// </summary>
public static class PublicDirectoryClient
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.None
    })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, int> HostPortCache = new(StringComparer.OrdinalIgnoreCase);

    public static string NormalizeDirectoryBaseUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim();
        if (!s.Contains("://", StringComparison.Ordinal))
            s = "http://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return string.Empty;
        if (uri.Scheme is not ("http" or "https")) return string.Empty;
        if (string.IsNullOrWhiteSpace(uri.Host)) return string.Empty;
        return s.TrimEnd('/');
    }

    public static bool TryNormalizePublicEndpoint(
        string? rawAddress,
        int fallbackPort,
        out string cleanHost,
        out int resolvedPort,
        bool allowLoopbackForTests = false)
    {
        cleanHost = string.Empty;
        resolvedPort = fallbackPort is >= 1 and <= 65535 ? fallbackPort : ProtocolConstants.DefaultPort;
        if (string.IsNullOrWhiteSpace(rawAddress)) return false;

        string trimmed = rawAddress.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal) || trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            return false;

        bool hasExplicitPort = HasExplicitPort(trimmed);
        if (!ServerAccounts.TryParseAddress(trimmed, out string parsedHost, out int parsedPort))
            return false;

        int candidatePort = hasExplicitPort ? parsedPort : resolvedPort;
        if (candidatePort is < 1 or > 65535) return false;

        if (allowLoopbackForTests && IPAddress.TryParse(parsedHost, out var ip) && IPAddress.IsLoopback(ip))
        {
            cleanHost = ip.ToString();
            resolvedPort = candidatePort;
            return true;
        }

        string combined = ServerAccounts.Address(parsedHost, candidatePort);
        return PublicRoomListing.TryEndpoint(combined, out cleanHost, out resolvedPort);
    }

    public static bool HasExplicitPort(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string v = raw.Trim();
        if (v[0] == '[')
        {
            int end = v.IndexOf(']');
            return end >= 2 && end + 1 < v.Length && v[end + 1] == ':';
        }
        int first = v.IndexOf(':');
        return first > 0 && first == v.LastIndexOf(':');
    }

    /// <summary>
    /// Formats a public server endpoint cleanly: hides the port for domain names (or default port)
    /// so players see e.g. "play.example.com".
    /// </summary>
    public static string FormatDisplayHost(string host, int port, bool preferDomainOnly)
    {
        if (string.IsNullOrWhiteSpace(host)) return string.Empty;
        bool isIp = IPAddress.TryParse(host, out _);
        if (preferDomainOnly && !isIp)
            return host;
        if (port == ProtocolConstants.DefaultPort)
            return host;
        return ServerAccounts.Address(host, port);
    }

    public static void CacheHostPort(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535) return;
        lock (CacheGate)
            HostPortCache[host.Trim().ToLowerInvariant()] = port;
    }

    public static bool TryResolveCachedPort(string? rawInput, out string resolvedAddress)
    {
        resolvedAddress = string.Empty;
        if (string.IsNullOrWhiteSpace(rawInput) || HasExplicitPort(rawInput))
            return false;
        if (!ServerAccounts.TryParseAddress(rawInput, out string host, out _))
            return false;
        lock (CacheGate)
        {
            if (HostPortCache.TryGetValue(host, out int port) && port is >= 1 and <= 65535)
            {
                resolvedAddress = ServerAccounts.Address(host, port);
                return true;
            }
        }
        return false;
    }

    // Request the public list for the current directory endpoint.
    public static async Task<(List<LanServerBeacon> Rooms, string Status)> FetchAsync(
        string? directoryUrl,
        CancellationToken ct = default)
    {
        string baseUrl = NormalizeDirectoryBaseUrl(directoryUrl);
        if (baseUrl.Length == 0)
            return ([], string.Empty);

        try
        {
            using var resp = await Http.GetAsync(baseUrl + "/api/v1/servers", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return ([], $"公网列表拉取失败（HTTP {(int)resp.StatusCode}）");

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var payload = JsonSerializer.Deserialize<PublicDirectoryListResponse>(json, JsonOpts);
            if (payload?.Servers == null || payload.Servers.Count == 0)
                return ([], "公网列表暂无公开服务器。");

            var rooms = new List<LanServerBeacon>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in payload.Servers)
            {
                if (entry == null || entry.ProtocolVersion != ProtocolConstants.ProtocolVersion)
                    continue;
                if (!PublicRoomListing.TryEndpoint(ServerAccounts.Address(entry.PublicHost, entry.GamePort), out var host, out int port))
                    continue;
                string key = ServerAccounts.Address(host, port);
                if (!seen.Add(key)) continue;
                string name = PublicRoomListing.Text(entry.ServerName, PublicRoomListing.NameLimit);
                if (name.Length == 0) continue;

                CacheHostPort(host, port);
                rooms.Add(new LanServerBeacon
                {
                    ServerName = name,
                    ServerDescription = PublicRoomListing.Text(entry.ServerDescription, PublicRoomListing.DescriptionLimit),
                    HostAddress = host,
                    TcpPort = port,
                    OnlinePlayers = Math.Max(0, entry.OnlinePlayers),
                    MaxPlayers = Math.Clamp(entry.MaxPlayers, 0, 65535),
                    PasswordProtected = entry.PasswordProtected,
                    GameVersion = PublicRoomListing.Text(entry.GameVersionPrefix, 16),
                    RequiredCoreMods = Math.Max(0, entry.RequiredModsCount)
                });
            }

            return (rooms, rooms.Count == 0 ? "公网列表暂无兼容版本的服务器。" : $"公网列表：找到 {rooms.Count} 个服务器");
        }
        catch (OperationCanceledException)
        {
            return ([], "公网列表连接超时，请稍后重试。");
        }
        catch (Exception ex)
        {
            return ([], $"公网列表暂不可用：{ex.Message}");
        }
    }

    public static async Task<(bool Ok, string Detail)> SendHeartbeatAsync(
        string? directoryUrl,
        PublicDirectoryHeartbeatRequest payload,
        CancellationToken ct = default)
    {
        string baseUrl = NormalizeDirectoryBaseUrl(directoryUrl);
        if (baseUrl.Length == 0)
            return (false, "Public directory URL is empty.");

        try
        {
            string body = JsonSerializer.Serialize(payload, JsonOpts);
            using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/v1/heartbeat")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            using var resp = await Http.SendAsync(req, cts.Token).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode
                ? (true, text)
                : (false, $"HTTP {(int)resp.StatusCode}: {text}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
