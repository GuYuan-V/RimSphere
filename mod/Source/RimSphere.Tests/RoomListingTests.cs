using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class RoomListingTests
{
    [Theory]
    [InlineData("Play.Example.COM:35770", "play.example.com", 35770)]
    [InlineData("example.org", "example.org", 25670)]
    [InlineData("8.8.8.8:1234", "8.8.8.8", 1234)]
    [InlineData("[2606:4700:4700::1111]:443", "2606:4700:4700::1111", 443)]
    public void ValidPublicAddressesAreParsedWithoutDialling(string input, string expected, int expectedPort)
    {
        Assert.True(PublicRoomListing.TryEndpoint(input, out var host, out int port));
        Assert.Equal(expected, host);
        Assert.Equal(expectedPort, port);
    }

    [Theory]
    [InlineData("localhost:25670")]
    [InlineData("game.localhost")]
    [InlineData("game.local")]
    [InlineData("game.lan")]
    [InlineData("127.0.0.1:25670")]
    [InlineData("0.0.0.0")]
    [InlineData("192.168.1.1")]
    [InlineData("172.31.255.255")]
    [InlineData("10.5.1.2")]
    [InlineData("100.64.0.1")]
    [InlineData("169.254.1.1")]
    [InlineData("203.0.113.42")]
    [InlineData("224.0.0.1")]
    [InlineData("[::1]:25670")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("2001:db8::1")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    [InlineData("user@game.example.com")]
    [InlineData("game.example.com:65536")]
    [InlineData("game.example.com:0")]
    [InlineData("https://game.example.com")]
    public void LocalReservedOrMalformedEndpointsAreRejected(string address) =>
        Assert.False(PublicRoomListing.TryEndpoint(address, out _, out _));

    [Fact]
    public void ListingHasOnlyPublicFieldsAndSanitizesDisplayText()
    {
        var source = new LanServerBeacon
        {
            HostAddress = "play.example.org", TcpPort = 25670, ServerName = "  星\r\n环\u202e<>  ",
            ServerDescription = "  限时\t共管  ", OnlinePlayers = 2, MaxPlayers = 8,
            PasswordProtected = true, GameVersion = "not-for-publication", RequiredCoreMods = 17
        };
        string encoded = PublicRoomListing.Encode(source);
        using var data = JsonDocument.Parse(encoded);
        Assert.Equal(new[] { "Address", "Capacity", "Description", "Locked", "Name", "Online" },
            data.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(source.GameVersion, encoded);
        Assert.True(PublicRoomListing.TryDecode(encoded, out var received));
        Assert.Equal("星环", received.ServerName);
        Assert.Equal("限时共管", received.ServerDescription);
        Assert.True(received.PasswordProtected);
        Assert.Equal((2, 8), (received.OnlinePlayers, received.MaxPlayers));
        Assert.Equal(("play.example.org", 25670), (received.HostAddress, received.TcpPort));

        source.ServerName = new string('名', PublicRoomListing.NameLimit - 1) + "🌟";
        source.ServerDescription = new string('文', PublicRoomListing.DescriptionLimit + 20);
        Assert.True(PublicRoomListing.TryDecode(PublicRoomListing.Encode(source), out received));
        Assert.Equal(new string('名', PublicRoomListing.NameLimit - 1), received.ServerName);
        Assert.Equal(PublicRoomListing.DescriptionLimit, received.ServerDescription.Length);
        Assert.False(PublicRoomListing.TryDecode(new string(' ', 2049), out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("bad json")]
    [InlineData("""{"Address":"localhost:25670","Name":"Game"}""")]
    [InlineData("""{"Address":"example.com","Name":"<>"}""")]
    [InlineData("""{"Address":"example.com","Name":"Game","Online":-2}""")]
    [InlineData("""{"Address":"example.com","Name":"Game","Capacity":65536}""")]
    public void RejectInvalidSteamListings(string? json) =>
        Assert.False(PublicRoomListing.TryDecode(json, out _));

    [Theory]
    [InlineData(5, true, true, true, 0)]
    [InlineData(6, false, false, false, 0)]
    [InlineData(6, false, false, true, 128)]
    [InlineData(6, true, false, false, 1)]
    [InlineData(6, true, false, true, 129)]
    [InlineData(6, true, true, false, 2)]
    [InlineData(6, true, true, true, 130)]
    [InlineData(6, false, true, true, 131)]
    public void RoomInfoNegotiationLeavesTheMotionBitsIntact(int version, bool motion, bool routes,
        bool info, int flags)
    {
        var hello = new HelloPacket
        {
            ProtocolVersion = (ushort)version, SupportsMotionPreview = motion,
            SupportsWalkRoutes = routes, SupportsRoomInfo = info
        };
        var bytes = PacketRegistry.SerializePayload(hello);
        var old = PacketRegistry.SerializePayload(new HelloPacket { ProtocolVersion = (ushort)version });
        Assert.Equal(old.Length + (flags == 0 ? 0 : 1), bytes.Length);
        if (flags != 0) Assert.Equal((byte)flags, bytes[^1]);
        var decoded = Assert.IsType<HelloPacket>(PacketRegistry.DeserializePayload(hello.Type, bytes));
        Assert.Equal((flags & 128) != 0, decoded.SupportsRoomInfo);
        Assert.Equal((flags & 3) is 1 or 2, decoded.SupportsMotionPreview);
        Assert.Equal((flags & 3) is 2 or 3, decoded.SupportsWalkRoutes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void WelcomeKeepsLegacyAndModernTicketsSeparateFromTheRoomInfo(bool motion, bool info)
    {
        var welcome = new WelcomePacket
        {
            ServerName = "测试服", MotionTicket = motion ? Enumerable.Range(1, 32).Select(i => (byte)i).ToArray() : [],
            ServerDescription = info ? new string('文', PublicRoomListing.DescriptionLimit) : "",
            ServerCapacity = info ? 20 : 0, RequiresPassword = info
        };
        var bytes = PacketRegistry.SerializePayload(welcome);
        var result = Assert.IsType<WelcomePacket>(PacketRegistry.DeserializePayload(welcome.Type, bytes));
        Assert.Equal(welcome.MotionTicket, result.MotionTicket);
        Assert.Equal(welcome.ServerName, result.ServerName);
        Assert.Equal(welcome.ServerDescription, result.ServerDescription);
        Assert.Equal(welcome.ServerCapacity, result.ServerCapacity);
        Assert.Equal(welcome.RequiresPassword, result.RequiresPassword);
        Assert.False(result.SupportsWorldPointer);
        if (info)
        {
            welcome.SupportsWorldPointer = true;
            var current = PacketRegistry.SerializePayload(welcome);
            Assert.Equal(bytes, current[..^1]);
            var modern = Assert.IsType<WelcomePacket>(PacketRegistry.DeserializePayload(welcome.Type, current));
            Assert.True(modern.SupportsWorldPointer);
            Assert.Equal(welcome.MotionTicket, modern.MotionTicket);
        }
    }

    [Fact]
    public async Task PublicConnectionNeverReachesALocalListener()
    {
        using var timeout = new CancellationTokenSource(8000);
        using var listener = ReplicaDatagramTests.SharedPort(false);
        using var client = new RimSphereClientTransport();
        client.Connect("localhost", ((IPEndPoint)listener.LocalEndpoint).Port, new HelloPacket(), requirePublicAddress: true);
        var events = new List<ClientTransportEvent>();
        while (events.Count == 0)
        {
            client.DrainEvents(events.Add);
            await Task.Delay(5, timeout.Token);
        }
        Assert.Equal(ClientTransportEventKind.Disconnected, Assert.Single(events).Kind);
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task LanListingDoesNotAffectDirectDnsConnections(bool visible, bool modern)
    {
        using var timeout = new CancellationTokenSource(10000);
        var ct = timeout.Token;
        int discoveryPort;
        using (var free = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            discoveryPort = ((IPEndPoint)free.Client.LocalEndPoint!).Port;
        var config = new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:",
            EnableLanDiscovery = visible, LanDiscoveryPort = discoveryPort, EnableMotionPreview = false,
            EnforceModPolicy = false, ServerName = "测试服", ServerDescription = "周末联机",
            MaxPlayers = 9, Password = "test-only"
        };
        await using var server = new RimSphereServerHost(config, _ => { });
        server.Start();
        if (visible)
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            await udp.SendAsync(Encoding.UTF8.GetBytes(LanDiscoveryResponder.ProbeMagic),
                new IPEndPoint(IPAddress.Loopback, discoveryPort), ct);
            var response = await udp.ReceiveAsync(ct);
            var beacon = JsonSerializer.Deserialize<LanServerBeacon>(response.Buffer);
            Assert.NotNull(beacon);
            Assert.Equal(server.BoundPort, beacon.TcpPort);
            Assert.Equal(config.ServerDescription, beacon.ServerDescription);
            Assert.True(beacon.PasswordProtected);
            Assert.DoesNotContain(config.Password, Encoding.UTF8.GetString(response.Buffer));
        }
        else
        {
            // A hidden server must leave the discovery port unbound.
            using var free = new UdpClient(new IPEndPoint(IPAddress.Any, discoveryPort));
        }
        using var client = new RimSphereClientTransport();
        client.Connect("localhost", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041", DisplayName = "Guest", SupportsRoomInfo = modern,
            Password = config.Password
        });
        WelcomePacket? welcome = null;
        while (welcome == null)
        {
            client.DrainEvents(ev =>
            {
                Assert.NotEqual(ClientTransportEventKind.Disconnected, ev.Kind);
                Assert.IsNotType<RejectPacket>(ev.PacketData);
                if (ev.PacketData is WelcomePacket packet) welcome = packet;
            });
            await Task.Delay(5, ct);
        }
        Assert.Equal(config.ServerName, welcome.ServerName);
        Assert.Equal(modern ? config.ServerDescription : "", welcome.ServerDescription);
        Assert.Equal(modern ? config.MaxPlayers : 0, welcome.ServerCapacity);
        Assert.Equal(modern, welcome.RequiresPassword);
        Assert.Equal(modern, welcome.SupportsWorldPointer);
    }
}
