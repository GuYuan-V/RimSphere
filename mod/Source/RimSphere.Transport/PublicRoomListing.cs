using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RimSphere.Protocol;

namespace RimSphere.Transport;

// An untrusted, display-only Steam listing. Never serialize the server config,
// save, identity or password. Only resolve DNS after the player presses Connect.
public static class PublicRoomListing
{
    public const string MarkerKey = "rimsphere_protocol";
    public const string MarkerValue = "rw17-v6";
    public const int NameLimit = 48, DescriptionLimit = 160;
    private sealed record Entry(string Address, string Name, string Description, bool Locked, int Online, int Capacity);

    public static string Text(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return new string(value.Where(c => c != '<' && c != '>' && !char.IsControl(c)
            && char.GetUnicodeCategory(c) != UnicodeCategory.Format).Take(limit).ToArray()).Trim().TrimEndHighSurrogate();
    }

    private static string TrimEndHighSurrogate(this string s) =>
        s.Length > 0 && char.IsHighSurrogate(s[^1]) ? s[..^1] : s;

    public static bool IsFakeIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 198 && b[1] is 18 or 19;
    }

    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return (b[0] & 0xe0) == 0x20 && ip.ScopeId == 0 &&
                !(b[0] == 0x20 && b[1] == 1 && b[2] == 0x0d && b[3] == 0xb8);
        return b[0] is not (0 or 10 or 127 or >= 224)
            && !(b[0] == 100 && b[1] is >= 64 and <= 127)
            && !(b[0] == 169 && b[1] == 254)
            && !(b[0] == 172 && b[1] is >= 16 and <= 31)
            && !(b[0] == 192 && (b[1] == 168 || b[1] == 0 && b[2] is 0 or 2))
            && !(b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100))
            && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
    }

    public static bool TryEndpoint(string? address, out string host, out int port)
    {
        if (!ServerAccounts.TryParseAddress(address, out host, out port)) return false;
        if (IPAddress.TryParse(host, out var ip)) return IsPublic(ip);
        try { host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host).ToLowerInvariant().TrimEnd('.'); }
        catch (ArgumentException) { return false; }
        int dot = host.LastIndexOf('.');
        return host.Length <= 253 && dot > 0 && host[(dot + 1)..] is not ("localhost" or "local" or "internal" or "lan" or "invalid" or "home")
            && host[(dot + 1)..].Any(char.IsAsciiLetter);
    }

    public static string Encode(LanServerBeacon room) => JsonSerializer.Serialize(new Entry(
        ServerAccounts.Address(room.HostAddress, room.TcpPort), Text(room.ServerName, NameLimit),
        Text(room.ServerDescription, DescriptionLimit), room.PasswordProtected, room.OnlinePlayers, room.MaxPlayers));

    public static bool TryDecode(string? data, out LanServerBeacon room)
    {
        room = new();
        if (data is not { Length: > 0 and <= 2048 }) return false;
        try
        {
            var e = JsonSerializer.Deserialize<Entry>(data);
            if (e == null || !TryEndpoint(e.Address, out var host, out int port) ||
                e.Online is < -1 or > 65535 || e.Capacity is < 0 or > 65535) return false;
            room = new LanServerBeacon
            {
                ServerName = Text(e.Name, NameLimit), ServerDescription = Text(e.Description, DescriptionLimit),
                HostAddress = host, TcpPort = port, PasswordProtected = e.Locked,
                OnlinePlayers = e.Online, MaxPlayers = e.Capacity
            };
            return room.ServerName.Length > 0;
        }
        catch (JsonException) { return false; }
    }
}
