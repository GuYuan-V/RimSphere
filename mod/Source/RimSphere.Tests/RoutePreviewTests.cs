using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class RoutePreviewTests
{
    private static ReplicaDeltaBatchPacket Frame(int count) => new()
    {
        SettlementKey = "home", HostFrameMs = 5321, HostTimeSpeed = 1, Sequence = 1,
        PawnDeltas = Enumerable.Range(0, count).Select(i => new CompactPawnDelta
        {
            ThingId = int.MaxValue - i, X = 2.25f, Z = 7.875f, Flags = 8, WalkRoute = 0x9999991au
        }).ToList()
    };

    [Theory]
    [InlineData(5, true, true, 0)]
    [InlineData(6, false, true, 0)]
    [InlineData(6, true, false, 1)]
    [InlineData(6, true, true, 2)]
    public void OnlyNegotiatedViewersAdvertiseRouteFormat(int version, bool motion, bool routes, int format)
    {
        var hello = new HelloPacket { ProtocolVersion = (ushort)version, SupportsMotionPreview = motion, SupportsWalkRoutes = routes };
        byte[] bytes = PacketRegistry.SerializePayload(hello);
        hello.SupportsMotionPreview = false;
        Assert.Equal(PacketRegistry.SerializePayload(hello).Length + (format == 0 ? 0 : 1), bytes.Length);
        if (format != 0) Assert.Equal((byte)format, bytes[^1]);
        var read = Assert.IsType<HelloPacket>(PacketRegistry.DeserializePayload(PacketType.Hello, bytes));
        Assert.Equal(format != 0, read.SupportsMotionPreview);
        Assert.Equal(format == 2, read.SupportsWalkRoutes);
    }

    [Theory]
    [InlineData(false, false, 0x80)]
    [InlineData(true, false, 0x81)]
    [InlineData(true, true, 0x82)]
    [InlineData(false, true, 0x83)]
    public void ModernViewersNegotiateMotionAndRoutesIndependently(bool motion, bool routes, int expected)
    {
        var hello = new HelloPacket
        {
            SupportsRoomInfo = true, SupportsMotionPreview = motion, SupportsWalkRoutes = routes
        };
        byte[] bytes = PacketRegistry.SerializePayload(hello);
        Assert.Equal((byte)expected, bytes[^1]);
        var read = Assert.IsType<HelloPacket>(PacketRegistry.DeserializePayload(PacketType.Hello, bytes));
        Assert.True(read.SupportsRoomInfo);
        Assert.Equal(motion, read.SupportsMotionPreview);
        Assert.Equal(routes, read.SupportsWalkRoutes);
    }

    [Fact]
    public void FormatMarkerPreventsTruncationFromDowngradingToCoordinateOnly()
    {
        var frame = Frame(5);
        frame.PawnDeltas[1].Flags = 0;
        frame.PawnDeltas[2].Flags |= 2;
        frame.PawnDeltas[3].Flags |= 4;
        frame.PawnDeltas[4].WalkRoute = 0;
        byte[] plain = ReplicaMotionPreview.Encode(frame, 3)!;
        var original = ReplicaMotionPreview.Decode(plain, 12)!;
        Assert.False(original.HasWalkRoutes);
        Assert.All(original.Points, p => Assert.Equal(0u, p.WalkRoute));
        byte[] routed = Assert.Single(ReplicaMotionPreview.EncodeWithRoutes(frame, 3)!);
        var updated = ReplicaMotionPreview.Decode(routed, 13)!;
        Assert.True(updated.HasWalkRoutes);
        Assert.Equal(0x9999991au, updated.Points[0].WalkRoute);
        Assert.All(updated.Points.Skip(1), p => Assert.Equal(0u, p.WalkRoute));
        Assert.Equal(plain.Length + 4 * frame.PawnDeltas.Count, routed.Length);
        for (int i = 0; i < routed.Length; i++)
            Assert.Null(ReplicaMotionPreview.Decode(routed.AsSpan(0, i), 0));
        Assert.Null(ReplicaMotionPreview.Decode([.. routed, 0], 0));
    }

    [Fact]
    public void LargeGroupUsesBoundedIndependentlyReadablePartsWithTheSameTimestamp()
    {
        var frame = Frame(512);
        frame.SettlementKey = new string('中', 128);
        frame.HostFrameMs = long.MaxValue;
        Assert.Null(ReplicaMotionPreview.Encode(frame, 1));
        var parts = ReplicaMotionPreview.EncodeWithRoutes(frame, uint.MaxValue)!;
        Assert.InRange(parts.Count, 2, 12);
        var ids = new List<int>();
        foreach (var part in parts)
        {
            Assert.InRange(part.Length, 1, 1050);
            var preview = ReplicaMotionPreview.Decode(part, 100)!;
            Assert.True(preview.Matches(frame.SettlementKey, uint.MaxValue));
            Assert.Equal(frame.HostFrameMs, preview.HostMs);
            foreach (var point in preview.Points)
            {
                Assert.Equal(2.25f, point.X);
                Assert.Equal(7.875f, point.Z);
                Assert.Equal(0x9999991au, point.WalkRoute);
                ids.Add(point.Id);
            }
        }
        Assert.Equal(frame.PawnDeltas.Select(p => p.ThingId), ids);
        frame.PawnDeltas[^1].ThingId = 0;
        Assert.Null(ReplicaMotionPreview.EncodeWithRoutes(frame, 1));
    }

    [Fact]
    public void NoRoutePacketsForOtherViewsPausedOrOversizedUpdates()
    {
        var frame = Frame(1);
        Assert.Null(ReplicaMotionPreview.EncodeWithRoutes(frame, 0));
        frame.TargetViewerId = "observer";
        Assert.Null(ReplicaMotionPreview.EncodeWithRoutes(frame, 1));
        frame.TargetViewerId = "";
        frame.HostTimeSpeed = 0;
        Assert.Null(ReplicaMotionPreview.EncodeWithRoutes(frame, 1));
        Assert.Null(ReplicaMotionPreview.EncodeWithRoutes(Frame(0), 1));
        Assert.Null(ReplicaMotionPreview.EncodeWithRoutes(Frame(1400), 1));
    }

    private static async Task<T> WaitFor<T>(RimSphereClientTransport link, CancellationToken token,
        Func<T, bool>? matches = null) where T : class, IPacket
    {
        T? packet = null;
        while (true)
        {
            link.DrainEvents(ev =>
            {
                if (ev.PacketData is T candidate && (matches == null || matches(candidate))) packet ??= candidate;
            });
            if (packet != null) return packet;
            await Task.Delay(10, token);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TcpViewersCanMixRoutesAndCoordinatesAndReportViewport(bool modernHost)
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:", EnableLanDiscovery = false,
            EnforceModPolicy = false, EnableMotionPreview = false
        }, _ => { });
        server.Start();
        using var timeout = new CancellationTokenSource(10000);
        var token = timeout.Token;
        using var host = new RimSphereClientTransport();
        using var coordinates = new RimSphereClientTransport();
        using var routed = new RimSphereClientTransport();
        host.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041", DisplayName = "Owner", RequestedMode = PlayMode.Independent,
            SupportsRoomInfo = modernHost
        });
        await WaitFor<WelcomePacket>(host, token);
        Assert.True(host.Send(new SettlementRegisterPacket { SettlementKey = "home", SettlementName = "Home", TileId = 7, CoopOpen = true }));
        await WaitFor<SettlementListPacket>(host, token, p => p.Settlements.Any(s => s.SettlementKey == "home"));

        async Task<ReplicaStreamStatePacket> Join(RimSphereClientTransport guest, bool routes)
        {
            guest.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041", DisplayName = routes ? "Routed" : "Coordinates",
                RequestedMode = PlayMode.PureCoop, SupportsRoomInfo = true,
                SupportsMotionPreview = false, SupportsWalkRoutes = routes
            });
            var welcome = await WaitFor<WelcomePacket>(guest, token);
            Assert.Empty(welcome.MotionTicket);
            Assert.True(guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "home" }));
            var request = await WaitFor<CoopJoinRequestPacket>(host, token);
            Assert.Equal(welcome.AssignedPlayerId, request.RequesterPlayerId);
            Assert.True(host.Send(new CoopJoinDecisionPacket
            {
                TargetSettlementKey = "home", RequesterPlayerId = request.RequesterPlayerId,
                Approved = true, GrantedPermissions = ColonyPermissionFlags.DefaultCoopMember
            }));
            Assert.True((await WaitFor<CoopJoinDecisionPacket>(guest, token)).Approved);
            return await WaitFor<ReplicaStreamStatePacket>(host, token, p => p.TargetViewerId == welcome.AssignedPlayerId);
        }

        var first = await Join(coordinates, false);
        Assert.Equal(modernHost ? ReplicaPositionMode.ViewportCoordinates : ReplicaPositionMode.Coordinates, first.PositionMode);
        if (modernHost)
        {
            Assert.True(host.Send(new ReplicaSnapshotChunkPacket
            {
                SettlementKey = "home", SnapshotId = 9, TotalChunks = 1,
                TargetViewerId = first.TargetViewerId, SupportsViewport = true
            }));
            Assert.True((await WaitFor<ReplicaSnapshotChunkPacket>(coordinates, token)).SupportsViewport);
            Assert.True(coordinates.Send(new ReplicaViewportPacket
            {
                SettlementKey = "home", SnapshotId = 9, Active = true, MinX = 1, MaxX = 3, MinZ = 1, MaxZ = 4
            }));
            Assert.Equal(first.TargetViewerId, (await WaitFor<ReplicaViewportPacket>(host, token)).ViewerId);
        }
        var mixed = await Join(routed, true);
        Assert.Equal(modernHost ? ReplicaPositionMode.FullRateWithRoutes : ReplicaPositionMode.Coordinates, mixed.PositionMode);
        Assert.Equal(2, mixed.ViewerCount);
        Assert.True(coordinates.Send(new ReplicaUnsubscribePacket { TargetSettlementKey = "home" }));
        var remaining = await WaitFor<ReplicaStreamStatePacket>(host, token, p => !p.RequestSnapshot && p.ViewerCount == 1);
        Assert.Equal(ReplicaPositionMode.AdaptiveRoutes, remaining.PositionMode);
    }

    [Fact]
    public async Task SameHostSendsDifferentPreviewFormatsToApprovedNewAndOldViewers()
    {
        using var free = ReplicaDatagramTests.SharedPort(false);
        int port = ((System.Net.IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = port, DatabasePath = ":memory:", EnableLanDiscovery = false, EnforceModPolicy = false
        }, _ => { });
        server.Start();
        using var timeout = new CancellationTokenSource(10000);
        var token = timeout.Token;
        using var host = new RimSphereClientTransport();
        using var modern = new RimSphereClientTransport();
        using var legacy = new RimSphereClientTransport();
        host.Connect("127.0.0.1", port, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Owner", RequestedMode = PlayMode.PureCoop });
        await WaitFor<WelcomePacket>(host, token);
        Assert.True(host.Send(new SettlementRegisterPacket { SettlementKey = "home", SettlementName = "Home", TileId = 7, CoopOpen = true }));
        await WaitFor<SettlementListPacket>(host, token, p => p.Settlements.Any(s => s.SettlementKey == "home"));
        foreach (var guest in new[] { modern, legacy })
        {
            guest.Connect("127.0.0.1", port, new HelloPacket
            {
                GameVersion = "1.7.5041", DisplayName = guest == modern ? "Modern" : "Legacy",
                RequestedMode = PlayMode.PureCoop, SupportsMotionPreview = true, SupportsWalkRoutes = guest == modern
            });
            var welcome = await WaitFor<WelcomePacket>(guest, token);
            Assert.True(guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "home" }));
            var request = await WaitFor<CoopJoinRequestPacket>(host, token);
            Assert.Equal(welcome.AssignedPlayerId, request.RequesterPlayerId);
            Assert.True(host.Send(new CoopJoinDecisionPacket
            {
                TargetSettlementKey = "home", RequesterPlayerId = request.RequesterPlayerId,
                Approved = true, GrantedPermissions = ColonyPermissionFlags.DefaultCoopMember
            }));
            Assert.True((await WaitFor<CoopJoinDecisionPacket>(guest, token)).Approved);
            var stream = await WaitFor<ReplicaStreamStatePacket>(host, token, p => p.TargetViewerId == welcome.AssignedPlayerId);
            Assert.Equal(guest == modern, stream.AllowRouteCadence);
            Assert.True(host.Send(new ReplicaSnapshotChunkPacket
            {
                SettlementKey = "home", SnapshotId = 9, TotalChunks = 1, TargetViewerId = welcome.AssignedPlayerId
            }));
            await WaitFor<ReplicaSnapshotChunkPacket>(guest, token);
            while (!guest.MotionAvailable) await Task.Delay(10, token);
        }
        var frame = Frame(96);
        Assert.True(host.Send(frame));
        foreach (var guest in new[] { modern, legacy })
        {
            Assert.Equal(frame.Sequence, (await WaitFor<ReplicaDeltaBatchPacket>(guest, token)).Sequence);
            var seen = new List<ReplicaMotionPreview.Point>();
            while (seen.Count < frame.PawnDeltas.Count)
            {
                guest.DrainPreviews(part =>
                {
                    Assert.True(part.Matches("home", 9));
                    Assert.Equal(guest == modern, part.HasWalkRoutes);
                    seen.AddRange(part.Points);
                });
                await Task.Delay(5, token);
            }
            Assert.Equal(frame.PawnDeltas.Select(p => p.ThingId), seen.Select(p => p.Id));
            Assert.All(seen, p => Assert.Equal(guest == modern ? 0x9999991au : 0u, p.WalkRoute));
        }
    }
}
