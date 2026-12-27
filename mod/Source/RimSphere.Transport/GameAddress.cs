using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DnsClient;
using RimSphere.Protocol;

namespace RimSphere.Transport;

/// <summary>Keep the service name (accounts, TLS, reconnects) separate from the dial target.</summary>
public readonly record struct GameAddress(string Host, int Port, bool Secure)
{
    public string Key => (Secure ? "wss://" : "") + ServerAccounts.Address(Host, Port);

    public static bool TryParse(string? raw, out GameAddress address)
    {
        address = default;
        string text = raw?.Trim() ?? "";
        bool secure = text.StartsWith("wss://", StringComparison.OrdinalIgnoreCase);
        if (secure)
        {
            text = text[6..];
            if (text.EndsWith(GameWebSocket.Path, StringComparison.Ordinal))
                text = text[..^GameWebSocket.Path.Length];
            else if (text.EndsWith('/')) text = text[..^1];
        }
        if (!ServerAccounts.TryParseAddress(text, out string host, out int port)) return false;
        if (secure && !PublicDirectoryClient.HasExplicitPort(text)) port = 443;
        address = new GameAddress(host, port, secure);
        return true;
    }
}

internal readonly record struct ServiceEntry(string Target, int Port, int Priority, int Weight);
internal sealed record GameRoute(GameAddress Service, string DialHost, int DialPort, bool ViaSrv, string? MotionDomain)
{
    public string Label => (Service.Secure ? "WSS" : "TCP") + (ViaSrv ? " · SRV" : "") + $" · {DialPort}";

    // Never send a UDP probe to the HTTP proxy by guessing its port.
    public async Task<(IPEndPoint? Endpoint, bool ViaSrv)> MotionEndpointAsync(IPEndPoint main,
        GameDiscovery discovery, bool publicOnly, CancellationToken ct)
    {
        if (MotionDomain == null ||
            await discovery.LookupAsync("_rimsphere._udp." + MotionDomain, ct).ConfigureAwait(false) is not { } entry)
            return (Service.Secure ? null : main, false);
        if (!GameDiscovery.Usable(entry)) return (null, false);
        if (entry.Target.Equals(DialHost, StringComparison.OrdinalIgnoreCase))
            return (new IPEndPoint(main.Address, entry.Port), true);
        var addresses = await discovery.ResolveAsync(entry.Target, publicOnly, ct).ConfigureAwait(false);
        var family = DatagramPeer.Normalized(main.Address).AddressFamily;
        return (new IPEndPoint(addresses.FirstOrDefault(a => a.AddressFamily == family) ?? addresses[0], entry.Port), true);
    }
}

internal sealed class GameDiscovery
{
    // https://www.cloudflare.com/ips-v4 and /ips-v6. Only infer the protocol
    // for the default game service, never override SRV, IPs or custom ports.
    private static readonly IPNetwork[] EdgeRanges = new[]
    {
        "173.245.48.0/20","103.21.244.0/22","103.22.200.0/22","103.31.4.0/22",
        "141.101.64.0/18","108.162.192.0/18","190.93.240.0/20","188.114.96.0/20",
        "197.234.240.0/22","198.41.128.0/17","162.158.0.0/15","104.16.0.0/13",
        "104.24.0.0/14","172.64.0.0/13","131.0.72.0/22","2400:cb00::/32",
        "2606:4700::/32","2803:f800::/32","2405:b500::/32","2405:8100::/32",
        "2a06:98c0::/29","2c0f:f248::/32"
    }.Select(IPNetwork.Parse).ToArray();

    internal async Task<GameRoute> SelectTransportAsync(GameRoute route, IPAddress[] addresses, CancellationToken ct)
    {
        if (route.Service.Secure || route.ViaSrv || route.MotionDomain == null ||
            route.DialPort != ProtocolConstants.DefaultPort) return route;
        // Fake-IP is a routing handle. Ask only for the eligible public name,
        // and keep dialing the system's addresses so the user's TUN rules apply.
        var answers = addresses;
        if (answers.Length > 0 && answers.All(PublicRoomListing.IsFakeIp))
            answers = await LookupPublic(route.DialHost, ct).ConfigureAwait(false);
        if (answers.Length == 0 || !answers.All(a => EdgeRanges.Any(net => net.Contains(a)))) return route;
        return route with { Service = new GameAddress(route.Service.Host, 443, true), DialPort = 443 };
    }

    private static readonly Lazy<LookupClient> Resolver = new(() => new LookupClient(new LookupClientOptions
    {
        Timeout = TimeSpan.FromMilliseconds(900), Retries = 0, UseCache = true,
        MaximumCacheTimeout = TimeSpan.FromMinutes(2), UseTcpFallback = true
    }));

    private readonly Func<string, CancellationToken, Task<ServiceEntry[]>> _query;
    internal Func<string, CancellationToken, Task<IPAddress[]>> LookupHost { get; init; } = Dns.GetHostAddressesAsync;
    internal Func<string, CancellationToken, Task<IPAddress[]>> LookupPublic { get; init; } = PublicDnsAsync;
    private static readonly HttpClient PublicDns = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    }) { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = 65536 };

    internal GameDiscovery(Func<string, CancellationToken, Task<ServiceEntry[]>>? query = null) =>
        _query = query ?? ((name, ct) => QueryAsync(Resolver.Value, name, ct));

    internal static async Task<ServiceEntry[]> QueryAsync(LookupClient client, string name, CancellationToken ct)
    {
        var response = await client.QueryAsync(name + ".", QueryType.SRV, cancellationToken: ct).ConfigureAwait(false);
        return response.Answers.SrvRecords()
            .Where(r => r.DomainName.Value.TrimEnd('.').Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(r => new ServiceEntry(r.Target.Value.TrimEnd('.'), r.Port, r.Priority, r.Weight)).ToArray();
    }

    internal async Task<ServiceEntry?> LookupAsync(string name, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        ServiceEntry[] entries;
        try { entries = await _query(name, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (Exception e) when (!ct.IsCancellationRequested &&
            e is DnsResponseException or SocketException or OperationCanceledException or IOException or InvalidOperationException)
        {
            return null; // Existing servers with no SRV support keep their original endpoint.
        }
        if (entries.Length == 0) return null;
        int best = entries.Min(r => r.Priority);
        var group = entries.Where(r => r.Priority == best).ToArray();
        int total = group.Sum(r => r.Weight);
        int pick = Random.Shared.Next(total == 0 ? group.Length : total);
        return group.First(r => (pick -= total == 0 ? 1 : r.Weight) < 0);
    }

    internal static bool Usable(ServiceEntry entry) => entry.Port is > 0 and <= 65535 &&
        !IPAddress.TryParse(entry.Target, out _) &&
        !entry.Target.Contains(':') && PublicRoomListing.TryEndpoint(entry.Target, out _, out _);

    internal async Task<GameRoute> DiscoverAsync(GameAddress input, bool publicOnly, CancellationToken ct)
    {
        bool eligible = PublicRoomListing.TryEndpoint(ServerAccounts.Address(input.Host, input.Port), out string domain, out _);
        if (publicOnly && !eligible) throw new InvalidOperationException("这个公开房间的地址无效。");
        if (!eligible || IPAddress.TryParse(domain, out _) ||
            (!input.Secure && input.Port != ProtocolConstants.DefaultPort))
            return new(input, input.Host, input.Port, false, null);

        var main = input.Secure && input.Port != 443 ? null :
            await LookupAsync("_rimsphere._tcp." + domain, ct).ConfigureAwait(false);
        if (input.Secure && main?.Port != 443) main = null;
        var service = input;
        if (main is { } target)
        {
            if (!Usable(target)) throw new InvalidOperationException("游戏 SRV 记录未提供有效的服务地址。");
            // 443 in a RimSphere service record advertises a TLS WebSocket.
            if (target.Port == 443) service = new GameAddress(input.Host, 443, true);
        }
        return new(service, main?.Target ?? domain, main?.Port ?? input.Port, main.HasValue, domain);
    }

    internal async Task<IPAddress[]> ResolveAsync(string host, bool publicOnly, CancellationToken ct)
    {
        var addresses = await LookupHost(host, ct).ConfigureAwait(false);
        if (publicOnly)
        {
            bool intercepted = addresses.Any(PublicRoomListing.IsFakeIp);
            addresses = addresses.Where(PublicRoomListing.IsPublic).ToArray();
            // Public listings cannot dial a synthetic or private address. Only retry
            // public names with a synthetic reply, never send LAN names or credentials.
            if (addresses.Length == 0 && intercepted && !IPAddress.TryParse(host, out _) &&
                PublicRoomListing.TryEndpoint(host, out string domain, out _))
                addresses = (await LookupPublic(domain, ct).ConfigureAwait(false)).Where(PublicRoomListing.IsPublic).ToArray();
        }
        if (addresses.Length == 0) throw new InvalidOperationException(publicOnly
            ? "该房间没有可用的公网地址。请检查 DNS 或代理的域名解析规则。"
            : "无法解析游戏地址。");
        return addresses;
    }

    private static async Task<IPAddress[]> PublicDnsAsync(string domain, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://cloudflare-dns.com/dns-query?name=" + Uri.EscapeDataString(domain) + "&type=A");
        request.Headers.Accept.ParseAdd("application/dns-json");
        try
        {
            using var response = await PublicDns.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (json.RootElement.GetProperty("Status").GetInt32() != 0 ||
                !json.RootElement.TryGetProperty("Answer", out var answer)) return [];
            return answer.EnumerateArray().Where(a => a.GetProperty("type").GetInt32() == 1)
                .Select(a => IPAddress.Parse(a.GetProperty("data").GetString()!)).ToArray();
        }
        catch (Exception e) when (!ct.IsCancellationRequested &&
            e is HttpRequestException or OperationCanceledException or JsonException or FormatException or KeyNotFoundException)
        {
            return [];
        }
    }
}
