using System.Net.Http;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round45PublicDirectoryTests
{
    [Fact]
    public async Task EmptyDefaultUrl_SkipsNetworkCleanly()
    {
        Assert.Equal(ProtocolConstants.DefaultPublicDirectoryUrl, string.Empty);
        var (rooms, status) = await PublicDirectoryClient.FetchAsync(ProtocolConstants.DefaultPublicDirectoryUrl);
        Assert.Empty(rooms);
        Assert.Equal(string.Empty, status);
    }

    [Fact]
    public async Task DirectoryServer_HttpEndToEnd_DomainOnlyNoSrv_TokenProtection_AndUnlist()
    {
        await using var dir = new PublicDirectoryServer("127.0.0.1", 0);
        dir.Start();
        string baseUrl = $"http://127.0.0.1:{dir.BoundPort}";

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        string health = await http.GetStringAsync(baseUrl + "/health");
        Assert.Contains("\"ok\":true", health);

        // Register bare domain with NON-DEFAULT port 25680
        var hb = new PublicDirectoryHeartbeatRequest
        {
            ServerToken = "tok_server_alpha_12345",
            PublicHost = "play.example.com",
            GamePort = 25680,
            ServerName = "星环公网测试服",
            ServerDescription = "域名直连测试",
            OnlinePlayers = 3,
            MaxPlayers = 32,
            PasswordProtected = false,
            ProtocolVersion = ProtocolConstants.ProtocolVersion
        };
        var (ok, _) = await PublicDirectoryClient.SendHeartbeatAsync(baseUrl, hb);
        Assert.True(ok);

        // Hijack attempt with wrong token -> 403
        var hijack = new PublicDirectoryHeartbeatRequest
        {
            ServerToken = "tok_attacker_99999",
            PublicHost = "play.example.com",
            GamePort = 25680,
            ServerName = "Fake",
            ProtocolVersion = ProtocolConstants.ProtocolVersion
        };
        var (hijackOk, hijackDetail) = await PublicDirectoryClient.SendHeartbeatAsync(baseUrl, hijack);
        Assert.False(hijackOk);
        Assert.Contains("403", hijackDetail);

        // Client fetches list -> clean display hides port, cached resolver maps bare domain -> 25680!
        var (rooms, status) = await PublicDirectoryClient.FetchAsync(baseUrl);
        Assert.Single(rooms);
        Assert.Contains("1 个服务器", status);
        var room = rooms[0];
        Assert.Equal("play.example.com", room.HostAddress);
        Assert.Equal(25680, room.TcpPort);
        Assert.Equal("play.example.com", PublicDirectoryClient.FormatDisplayHost(room.HostAddress, room.TcpPort, preferDomainOnly: true));
        Assert.True(PublicDirectoryClient.TryResolveCachedPort("play.example.com", out string resolved));
        Assert.Equal("play.example.com:25680", resolved);

        // Private / local IP rejected by real directory server
        var priv = new PublicDirectoryHeartbeatRequest
        {
            ServerToken = "tok_private_12345",
            PublicHost = "192.168.1.5",
            GamePort = 25670,
            ServerName = "LAN",
            ProtocolVersion = ProtocolConstants.ProtocolVersion
        };
        var (privOk, privDetail) = await PublicDirectoryClient.SendHeartbeatAsync(baseUrl, priv);
        Assert.False(privOk);
        Assert.Contains("400", privDetail);

        // Unlist removes entry immediately
        hb.Unlist = true;
        var (unlistOk, _) = await PublicDirectoryClient.SendHeartbeatAsync(baseUrl, hb);
        Assert.True(unlistOk);
        var (afterRooms, _) = await PublicDirectoryClient.FetchAsync(baseUrl);
        Assert.Empty(afterRooms);
    }

    [Fact]
    public async Task ServerHost_SelfRegistersInProcess_WithoutExternalDirectoryUrl()
    {
        var cfg = new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false,
            EnableLanDiscovery = false,
            EnablePublicDirectoryHost = true,
            PublicDirectoryPort = 0,
            AdvertiseToPublicDirectory = true,
            PublicAddress = "play.example.com",
            PublicDirectoryUrl = "",
            ServerName = "自托管目录服",
            ServerDescription = "进程内自登记"
        };
        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();
        Assert.True(server.BoundDirectoryPort > 0);

        long until = Environment.TickCount64 + 3000;
        List<LanServerBeacon> rooms = [];
        while (Environment.TickCount64 < until)
        {
            (rooms, _) = await PublicDirectoryClient.FetchAsync($"http://127.0.0.1:{server.BoundDirectoryPort}");
            if (rooms.Count > 0) break;
            await Task.Delay(50);
        }

        Assert.Single(rooms);
        Assert.Equal("play.example.com", rooms[0].HostAddress);
        Assert.Equal(server.BoundPort, rooms[0].TcpPort);
        Assert.Equal("自托管目录服", rooms[0].ServerName);
    }

    [Fact]
    public void ServerConfigExport_RoundTrips_AllPublicDirectoryFields()
    {
        var portable = new ServerConfigExport.PortableServerConfig
        {
            ServerName = "DirTest",
            AdvertiseToPublicDirectory = true,
            PublicAddress = "play.example.com",
            PublicDirectoryUrl = "http://list.example.com:25672",
            EnablePublicDirectoryHost = true,
            PublicDirectoryPort = 25699
        };
        string json = ServerConfigExport.Serialize(portable, includePassword: false);
        Assert.True(ServerConfigExport.TryDeserialize(json, out var parsed, out string err), err);
        Assert.NotNull(parsed);
        Assert.True(parsed!.AdvertiseToPublicDirectory);
        Assert.Equal("play.example.com", parsed.PublicAddress);
        Assert.Equal("http://list.example.com:25672", parsed.PublicDirectoryUrl);
        Assert.True(parsed.EnablePublicDirectoryHost);
        Assert.Equal(25699, parsed.PublicDirectoryPort);
    }
}
