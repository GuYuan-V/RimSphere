using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RimSphere.Protocol;

namespace RimSphere.Transport;

/// <summary>Client identities scoped to the exact host and game port, never to a display name or resolved IP.</summary>
public sealed class ServerAccounts
{
    private sealed class Identity
    {
        public string PlayerId { get; set; } = "";
        public string AuthToken { get; set; } = "";
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Identity> _accounts = new(StringComparer.Ordinal);

    public (string PlayerId, string AuthToken) AccountFor(string? address)
    {
        if (!TryParseAddress(address, out var host, out int port)) return ("", "");
        string key = Address(host, port);
        lock (_gate)
        {
            if (_accounts.TryGetValue(key, out var account))
                return (account.PlayerId, account.AuthToken);
        }
        return ("", "");
    }

    public void RememberAccount(string? address, string? playerId, string? authToken)
    {
        if (string.IsNullOrWhiteSpace(playerId) || string.IsNullOrWhiteSpace(authToken) ||
            !TryParseAddress(address, out var host, out int port)) return;
        string key = Address(host, port);
        lock (_gate)
            _accounts[key] = new Identity { PlayerId = playerId, AuthToken = authToken };
    }

    public string Save()
    {
        lock (_gate) return JsonSerializer.Serialize(_accounts);
    }

    public void Load(string? saved, string? legacyAddress, string? legacyPlayerId, string? legacyAuthToken)
    {
        lock (_gate)
        {
            _accounts.Clear();
            // Only old profiles have no account table. Never fall back to these
            // fields after a switch, even when the new table is empty or corrupt.
            if (saved == null)
            {
                RememberAccount(legacyAddress, legacyPlayerId, legacyAuthToken);
                return;
            }
            try
            {
                var accounts = JsonSerializer.Deserialize<Dictionary<string, Identity?>>(saved);
                if (accounts == null) return;
                foreach (var (address, account) in accounts)
                    if (account != null) RememberAccount(address, account.PlayerId, account.AuthToken);
            }
            catch (JsonException)
            {
                // Malformed settings must never be included in a log or handshake.
            }
        }
    }

    public static string Address(string host, int port)
    {
        if (host.Contains(':')) host = $"[{host}]";
        return FormattableString.Invariant($"{host}:{port}");
    }

    public static bool TryParseAddress(string? raw, out string host, out int port)
    {
        host = "";
        port = ProtocolConstants.DefaultPort;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string value = raw.Trim();
        if (value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) return false;

        bool bracketed = value[0] == '[';
        int end = bracketed ? value.IndexOf(']') : value.IndexOf(':');
        if (bracketed && end < 2) return false;
        bool ipv6 = bracketed || end != value.LastIndexOf(':');
        // Without brackets, an IPv6 literal is always the host, never a host
        // plus an inferred port. Reformat it with brackets before persistence.
        int separator = bracketed ? end + 1 : ipv6 || end < 0 ? value.Length : end;
        if (separator < value.Length && (value[separator] != ':' ||
            !int.TryParse(value.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
            port is < 1 or > 65535)) return false;
        string name = bracketed ? value[1..end] : value[..separator];
        if (ipv6)
        {
            int scope = name.IndexOf('%');
            if (scope >= 0 && !uint.TryParse(name.AsSpan(scope + 1), NumberStyles.None,
                    CultureInfo.InvariantCulture, out _)) return false;
            if (!IPAddress.TryParse(name, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6) return false;
            host = ip.ToString();
            return true;
        }
        if (Uri.CheckHostName(name) is not (UriHostNameType.Dns or UriHostNameType.IPv4)) return false;
        host = name.All(char.IsAscii) ? name.ToLowerInvariant() : name;
        return true;
    }
}
