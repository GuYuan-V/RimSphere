using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DnsClient;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round47GameRouteTests
{
    [Fact]
    public async Task ActualSrvReplyFromLoopbackDnsIsDecodedWithRootDotAndNetworkByteOrder()
    {
        using var dns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(4000);
        var client = new LookupClient(new LookupClientOptions((IPEndPoint)dns.Client.LocalEndPoint!)
            { Retries = 0, UseCache = false });
        var lookup = GameDiscovery.QueryAsync(client, "_rimsphere._udp.play.example.com", timeout.Token);
        var query = await dns.ReceiveAsync(timeout.Token);
        int end = Array.IndexOf(query.Buffer, (byte)0, 12) + 5;
        Assert.Equal(33, query.Buffer[end - 3]);
        // One SRV answer with a compressed owner and an uncompressed target.
        byte[] response =
        [
            ..query.Buffer[..2], 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0,
            ..query.Buffer[12..end], 0xc0, 12, 0, 33, 0, 1, 0, 0, 0, 60, 0, 24,
            0, 1, 0, 7, 0x64, 0x46, 4, .."fast"u8, 7, .."example"u8, 3, .."com"u8, 0
        ];
        await dns.SendAsync(response, query.RemoteEndPoint, timeout.Token);
        Assert.Equal(new ServiceEntry("fast.example.com", 25670, 1, 7), Assert.Single(await lookup));
    }

    [Fact]
    public async Task PublicListingFakeIpUsesOnlyPublicAnswersAndManualLanNeverRequestsExternalDns()
    {
        var intercepted = IPAddress.Parse("198.18.0.4");
        var valid = IPAddress.Parse("1.1.1.1");
        var lookup = new GameDiscovery
        {
            LookupHost = (_, _) => Task.FromResult(new[] { intercepted }),
            LookupPublic = (name, _) =>
            {
                Assert.Equal("play.example.com", name);
                return Task.FromResult(new[] { valid, IPAddress.Loopback, intercepted });
            }
        };
        Assert.Equal(valid, Assert.Single(await lookup.ResolveAsync("play.example.com", true, default)));
        Assert.Equal(intercepted, Assert.Single(await lookup.ResolveAsync("test.lan", false, default)));
    }

    [Theory]
    [InlineData("wss://Play.Example.com", "wss://play.example.com:443")]
    [InlineData("wss://play.example.com:8443/rimsphere", "wss://play.example.com:8443")]
    [InlineData("wss://[::1]/", "wss://[::1]:443")]
    [InlineData("localhost", "localhost:25670")]
    [InlineData("ws://host", null)]
    [InlineData("wss://host/admin", null)]
    [InlineData("wss://a@host", null)]
    [InlineData("wss://host?key=1", null)]
    public void AddressAndLoginScope(string raw, string? expected)
    {
        Assert.Equal(expected != null, GameAddress.TryParse(raw, out var parsed));
        if (expected == null) return;
        Assert.Equal(expected, parsed.Key);
        var accounts = new ServerAccounts();
        accounts.RememberAccount(raw, "id", "key");
        var restored = new ServerAccounts();
        restored.Load(accounts.Save(), "", "", "");
        Assert.Equal("key", restored.AccountFor(expected).AuthToken);
        if (parsed.Secure)
            Assert.Empty(restored.AccountFor(ServerAccounts.Address(parsed.Host, parsed.Port)).AuthToken);
    }

    [Fact]
    public async Task SrvPriorityTlsAndUdpAreIndependent()
    {
        var lookup = new GameDiscovery((name, _) => Task.FromResult<ServiceEntry[]>(name switch
        {
            "_rimsphere._tcp.play.example.com" => [new("wrong.example.com", 25670, 1, 99), new("edge.example.com", 443, 0, 0)],
            "_rimsphere._udp.play.example.com" => [new("fast.example.com", 32456, 0, 1)],
            _ => throw new Exception(name)
        }))
        {
            LookupHost = (name, _) =>
            {
                Assert.Equal("fast.example.com", name);
                return Task.FromResult<IPAddress[]>([IPAddress.Parse("1.1.1.1")]);
            }
        };
        var route = await lookup.DiscoverAsync(new("play.example.com", 25670, false), true, default);
        Assert.Equal("wss://play.example.com:443", route.Service.Key);
        Assert.Equal("edge.example.com", route.DialHost);
        Assert.True(route.ViaSrv);
        var (dest, viaSrv) = await route.MotionEndpointAsync(new(IPAddress.Loopback, 443), lookup, true, default);
        Assert.True(viaSrv);
        Assert.Equal(32456, dest!.Port);
    }

    [Theory]
    [InlineData("127.0.0.1", 25670)]
    [InlineData("::1", 25670)]
    [InlineData("localhost", 25670)]
    [InlineData("game.lan", 25670)]
    [InlineData("game.example.com", 35770)]
    public async Task LocalAndNonDefaultDirectPortsDoNotProbeDns(string host, int port)
    {
        var lookup = new GameDiscovery((_, _) => throw new Exception("unexpected DNS"));
        var route = await lookup.DiscoverAsync(new(host, port, false), false, default);
        Assert.False(route.ViaSrv);
        var main = new IPEndPoint(IPAddress.Loopback, port);
        Assert.Equal(main, (await route.MotionEndpointAsync(main, lookup, false, default)).Endpoint);
    }

    [Fact]
    public async Task MissingSrvPreservesTcpButNeverGuessesUdpAtTheTlsProxy()
    {
        var lookup = new GameDiscovery((_, _) => Task.FromResult<ServiceEntry[]>([]));
        var direct = await lookup.DiscoverAsync(new("game.example.com", 25670, false), true, default);
        Assert.False(direct.Service.Secure);
        Assert.Equal(25670, direct.DialPort);
        var secure = await lookup.DiscoverAsync(new("game.example.com", 443, true), true, default);
        Assert.True(secure.Service.Secure);
        Assert.Null((await secure.MotionEndpointAsync(new(IPAddress.Loopback, 443), lookup, true, default)).Endpoint);
    }

    [Fact]
    public async Task PublicSrvTargetsAreFilteredAfterResolutionAndRootDisablesService()
    {
        var lookup = new GameDiscovery((_, _) => Task.FromResult<ServiceEntry[]>([new("backend.example.com", 25671, 0, 0)]))
        {
            LookupHost = (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback, IPAddress.IPv6Loopback, IPAddress.Parse("198.18.0.7")]),
            LookupPublic = (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback])
        };
        var route = await lookup.DiscoverAsync(new("game.example.com", 25670, false), true, default);
        Assert.Equal(25671, route.DialPort);
        await Assert.ThrowsAsync<InvalidOperationException>(() => lookup.ResolveAsync(route.DialHost, true, default));
        var unavailable = new GameDiscovery((_, _) => Task.FromResult<ServiceEntry[]>([new("", 0, 0, 0)]));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            unavailable.DiscoverAsync(new("game.example.com", 25670, false), true, default));
    }

    private static async Task<T> Next<T>(RimSphereClientTransport link, CancellationToken ct,
        Func<T, bool>? accept = null) where T : class, IPacket
    {
        T? found = null;
        while (found == null)
        {
            link.DrainEvents(e =>
            {
                if (e.Kind == ClientTransportEventKind.Disconnected) Assert.Fail(e.Message);
                if (e.PacketData is T packet && (accept == null || accept(packet))) found = packet;
            });
            if (found == null) await Task.Delay(10, ct);
        }
        return found;
    }

    private static async Task ProxyAsync(TcpListener listener, X509Certificate2 certificate, int port, CancellationToken ct)
    {
        using var inbound = await listener.AcceptTcpClientAsync(ct);
        using var tls = new SslStream(inbound.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct);
        using var backend = new TcpClient();
        await backend.ConnectAsync(IPAddress.Loopback, port, ct);
        var plain = backend.GetStream();
        await Task.WhenAny(tls.CopyToAsync(plain, ct), plain.CopyToAsync(tls, ct));
    }

    private static X509Certificate2 Certificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=play.example.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("play.example.com");
        request.CertificateExtensions.Add(san.Build());
        // Schannel requires a temporary key container. The certificate is trusted
        // only by this test's HttpMessageInvoker, never added to a system store.
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null);
    }

    [Fact]
    public async Task UntrustedTlsFailsWithoutSendingHelloOrDowngrading()
    {
        using var deadline = new CancellationTokenSource(8000);
        using var certificate = Certificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new RimSphereClientTransport();
        client.Connect("127.0.0.1", port, new HelloPacket(), secure: true);
        using var inbound = await listener.AcceptTcpClientAsync(deadline.Token);
        using var tls = new SslStream(inbound.GetStream());
        try { await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, deadline.Token); }
        catch (Exception e) when (e is System.Security.Authentication.AuthenticationException or IOException) { }
        string? reason = null;
        while (reason == null)
        {
            client.DrainEvents(e =>
            {
                Assert.Equal(ClientTransportEventKind.Disconnected, e.Kind);
                reason = e.Message;
            });
            await Task.Delay(10, deadline.Token);
        }
        Assert.Contains("WSS", reason);
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WssCoopRealMovementSurvivesMissingOrInterruptedUdpRelay(bool withRelay)
    {
        using var deadline = new CancellationTokenSource(18000);
        var ct = deadline.Token;
        using var free = ReplicaDatagramTests.SharedPort(false);
        var origin = (IPEndPoint)free.LocalEndpoint;
        free.Stop();
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = origin.Port, DatabasePath = ":memory:",
            EnableLanDiscovery = false, EnforceModPolicy = false, EnableMotionPreview = true
        }, _ => { });
        server.Start();
        using var certificate = Certificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxyPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var proxy = ProxyAsync(listener, certificate, origin.Port, ct);
        using var relay = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
        var fast = (IPEndPoint)relay.Client.LocalEndPoint!;
        int drop = 0, received = 0;
        async Task ForwardUdp()
        {
            IPEndPoint? client = null;
            try
            {
                while (true)
                {
                    var packet = await relay.ReceiveAsync(ct);
                    Interlocked.Increment(ref received);
                    if (Volatile.Read(ref drop) != 0) continue;
                    bool returning = packet.RemoteEndPoint.Equals(origin);
                    if (!returning) client = packet.RemoteEndPoint;
                    await relay.SendAsync(packet.Buffer, returning ? client! : origin, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        var forward = ForwardUdp();
        var dns = new GameDiscovery((name, _) =>
        {
            Assert.Equal("_rimsphere._udp.play.example.com", name);
            return Task.FromResult<ServiceEntry[]>(withRelay ? [new("fast.example.com", fast.Port, 0, 1)] : []);
        }) { LookupHost = (name, _) => Task.FromResult(new[] { name == "fast.example.com" ? fast.Address : IPAddress.Loopback }) };
        using var guest = new RimSphereClientTransport(dns, () => new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { certificate },
                    RevocationMode = X509RevocationMode.NoCheck
                }
            }
        });
        using var host = new RimSphereClientTransport();
        host.Connect("127.0.0.1", origin.Port, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Owner", RequestedMode = PlayMode.PureCoop });
        await Next<WelcomePacket>(host, ct);
        Assert.True(host.Send(new SettlementRegisterPacket { SettlementKey = "home", SettlementName = "Home", TileId = 7, CoopOpen = true }));
        await Next<SettlementListPacket>(host, ct, p => p.Settlements.Any(s => s.SettlementKey == "home"));
        guest.Connect("play.example.com", proxyPort, new HelloPacket
        {
            GameVersion = "1.7.5041", DisplayName = "Guest", RequestedMode = PlayMode.PureCoop,
            SupportsMotionPreview = true, SupportsWalkRoutes = true
        }, secure: true);
        var login = Next<WelcomePacket>(guest, ct);
        if (await Task.WhenAny(login, proxy) == proxy) await proxy;
        var welcome = await login;
        Assert.StartsWith("WSS", guest.Route);
        Assert.Empty(guest.ResolvedEndpoint);
        Assert.True(guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "home", SupportsCompactRoutes = true }));
        var request = await Next<CoopJoinRequestPacket>(host, ct);
        Assert.True(host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "home", RequesterPlayerId = request.RequesterPlayerId, Approved = true
        }));
        Assert.True((await Next<CoopJoinDecisionPacket>(guest, ct)).Approved);
        Assert.True(host.Send(new ReplicaSnapshotChunkPacket
        {
            SettlementKey = "home", SnapshotId = 7, TotalChunks = 1, TargetViewerId = welcome.AssignedPlayerId
        }));
        await Next<ReplicaSnapshotChunkPacket>(guest, ct);
        void Move(uint seq)
        {
            Assert.True(host.Send(new ReplicaDeltaBatchPacket
            {
                SettlementKey = "home", HostTimeSpeed = 1, HostFrameMs = 8000 + 50 * seq, Sequence = seq,
                PawnDeltas = [new() { ThingId = 42, X = 12 + seq, Z = 12, Flags = 8 }]
            }));
        }
        async Task CheckUdp(uint sequence)
        {
            while (!guest.MotionAvailable) await Task.Delay(10, ct);
            Move(sequence);
            ReplicaMotionPreview? preview = null;
            while (preview == null)
            {
                guest.DrainPreviews(p => preview = p);
                if (preview == null) await Task.Delay(5, ct);
            }
            Assert.Equal(42, Assert.Single(preview.Points).Id);
            Assert.Equal(8000 + 50 * sequence, preview.HostMs);
        }
        if (withRelay)
        {
            await CheckUdp(1);
            Volatile.Write(ref drop, 1);
            while (guest.MotionAvailable) await Task.Delay(15, ct);
        }
        else Assert.Equal(0, Volatile.Read(ref received));
        Assert.False(guest.MotionAvailable);
        Move(2);
        var fallback = await Next<ReplicaDeltaBatchPacket>(guest, ct, p => p.Sequence == 2);
        Assert.Equal(14f, Assert.Single(fallback.PawnDeltas).X);
        if (withRelay)
        {
            Volatile.Write(ref drop, 0);
            await CheckUdp(3);
        }
        guest.Disconnect();
        await proxy.WaitAsync(ct);
        await deadline.CancelAsync();
        await forward;
    }
}
