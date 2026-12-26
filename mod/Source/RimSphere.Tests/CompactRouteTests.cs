using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class CompactRouteTests
{
    private static ReplicaDeltaBatchPacket Frame(int n = 5) => new()
    {
        SettlementKey = "home", HostTimeSpeed = 1, HostFrameMs = 8200, Sequence = 1,
        PawnDeltas = Enumerable.Range(0, n).Select(i => new CompactPawnDelta
        {
            ThingId = int.MaxValue - i, X = 4.25f, Z = 8.75f, Flags = 8, WalkRoute = 0x6666661a
        }).ToList()
    };

    [Fact]
    public void JoinRequestUsesAnOptionalByteWithoutChangingTheRouteHello()
    {
        var req = new CoopJoinRequestPacket { TargetSettlementKey = "home", Message = "一起玩" };
        var old = PacketRegistry.SerializePayload(req);
        req.SupportsCompactRoutes = true;
        var newer = PacketRegistry.SerializePayload(req);
        Assert.Equal(old, newer[..^1]);
        Assert.Equal(1, newer[^1]);
        CoopJoinRequestPacket Read(byte[] bytes) =>
            Assert.IsType<CoopJoinRequestPacket>(PacketRegistry.DeserializePayload(req.Type, bytes));
        Assert.False(Read(old).SupportsCompactRoutes);
        Assert.True(Read(newer).SupportsCompactRoutes);
        Assert.Equal("一起玩", Read(newer).Message);
        Assert.False(Read([..old, 2]).SupportsCompactRoutes);
        Assert.False(Read([..newer, 1]).SupportsCompactRoutes);
    }

    [Fact]
    public void HomogeneousPartsRemainWireCompatibleWithOlderViewers()
    {
        var frame = Frame(64);
        Assert.Equal(Assert.Single(ReplicaMotionPreview.EncodeWithRoutes(frame, 7)!),
            Assert.Single(ReplicaMotionPreview.EncodeCompact(frame, 7)!));
        foreach (var p in frame.PawnDeltas) p.WalkRoute = 0;
        var plain = Assert.Single(ReplicaMotionPreview.EncodeCompact(frame, 7)!);
        Assert.Equal(ReplicaMotionPreview.Encode(frame, 7), plain);
        Assert.False(ReplicaMotionPreview.Decode(plain, 0)!.HasWalkRoutes);
        Assert.Equal(4 * 64, Assert.Single(ReplicaMotionPreview.EncodeWithRoutes(frame, 7)!).Length - plain.Length);
    }

    [Fact]
    public void MixedLayoutOnlyPaysForWalkersAndSurvivesIdentifierBoundaries()
    {
        int[] ids = [1, 63, 64, 8191, 8192, 1048575, 1048576, 134217727, 134217728, int.MaxValue];
        var frame = Frame(ids.Length);
        for (int i = 0; i < ids.Length; i++) frame.PawnDeltas[i].ThingId = ids[i];
        frame.PawnDeltas[1].Flags = 0;
        frame.PawnDeltas[2].Flags |= 2;
        frame.PawnDeltas[3].Flags |= 4;
        frame.PawnDeltas[4].WalkRoute = 0;
        var baseline = ReplicaMotionPreview.Encode(frame, 7)!;
        var compact = Assert.Single(ReplicaMotionPreview.EncodeCompact(frame, 7)!);
        Assert.Equal(baseline.Length + 1 + 4 * (ids.Length - 4), compact.Length);
        var decoded = ReplicaMotionPreview.Decode(compact, 123)!;
        Assert.True(decoded.HasWalkRoutes);
        Assert.Equal(ids, decoded.Points.Select(p => p.Id));
        for (int i = 0; i < ids.Length; i++)
        {
            var point = decoded.Points[i];
            Assert.Equal(4.25f, point.X);
            Assert.Equal(8.75f, point.Z);
            Assert.Equal(i is >= 1 and <= 4 ? 0u : 0x6666661au, point.WalkRoute);
        }
        for (int i = 0; i < compact.Length; i++) Assert.Null(ReplicaMotionPreview.Decode(compact.AsSpan(0, i), 0));
        Assert.Null(ReplicaMotionPreview.Decode([..compact, 0], 0));
    }

    [Fact]
    public void MixedPartsMayArriveIndependentlyAndNeverContainTargetedData()
    {
        var frame = Frame(512);
        frame.SettlementKey = new string('中', 128);
        frame.HostFrameMs = long.MaxValue;
        for (int i = 0; i < 512; i += 2) frame.PawnDeltas[i].WalkRoute = 0;
        var parts = ReplicaMotionPreview.EncodeCompact(frame, uint.MaxValue)!;
        Assert.InRange(parts.Count, 2, 12);
        Assert.True(parts.Count < ReplicaMotionPreview.EncodeWithRoutes(frame, uint.MaxValue)!.Count);
        var points = new Dictionary<int, uint>();
        foreach (var bytes in parts.AsEnumerable().Reverse())
        {
            Assert.InRange(bytes.Length, 1, 1050);
            var part = ReplicaMotionPreview.Decode(bytes, 123)!;
            Assert.True(part.Matches(frame.SettlementKey, uint.MaxValue));
            Assert.Equal(frame.HostFrameMs, part.HostMs);
            foreach (var p in part.Points) points.Add(p.Id, p.WalkRoute);
        }
        Assert.Equal(512, points.Count);
        Assert.All(frame.PawnDeltas, p => Assert.Equal(p.WalkRoute, points[p.ThingId]));
        frame.TargetViewerId = "opponent";
        Assert.Null(ReplicaMotionPreview.EncodeCompact(frame, 7));
        frame.TargetViewerId = "";
        frame.HostTimeSpeed = 0;
        Assert.Null(ReplicaMotionPreview.EncodeCompact(frame, 7));
        frame.HostTimeSpeed = 1;
        frame.PawnDeltas[^1].ThingId = 0;
        Assert.Null(ReplicaMotionPreview.EncodeCompact(frame, 7));
        Assert.Null(ReplicaMotionPreview.EncodeCompact(Frame(1400), 7));
    }

    [Fact]
    public async Task EarlierViewerKeepsPaddedRouteFormatNextToCompactViewer()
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
        async Task<T> Next<T>(RimSphereClientTransport link, Func<T, bool>? ok = null) where T : class, IPacket
        {
            T? match = null;
            while (true)
            {
                link.DrainEvents(ev =>
                {
                    if (ev.PacketData is T packet && (ok == null || ok(packet))) match ??= packet;
                });
                if (match != null) return match;
                await Task.Delay(10, token);
            }
        }
        using var host = new RimSphereClientTransport();
        using var compact = new RimSphereClientTransport();
        using var padded = new RimSphereClientTransport();
        host.Connect("127.0.0.1", port, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Owner", RequestedMode = PlayMode.PureCoop });
        await Next<WelcomePacket>(host);
        Assert.True(host.Send(new SettlementRegisterPacket { SettlementKey = "home", SettlementName = "Home", TileId = 7, CoopOpen = true }));
        await Next<SettlementListPacket>(host, list => list.Settlements.Any(s => s.SettlementKey == "home"));
        foreach (var guest in new[] { compact, padded })
        {
            guest.Connect("127.0.0.1", port, new HelloPacket
            {
                GameVersion = "1.7.5041", DisplayName = guest == compact ? "Compact" : "Previous",
                RequestedMode = PlayMode.PureCoop, SupportsMotionPreview = true, SupportsWalkRoutes = true
            });
            var welcome = await Next<WelcomePacket>(guest);
            Assert.True(guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "home", SupportsCompactRoutes = guest == compact }));
            var request = await Next<CoopJoinRequestPacket>(host);
            Assert.False(request.SupportsCompactRoutes);
            Assert.True(host.Send(new CoopJoinDecisionPacket
            {
                TargetSettlementKey = "home", RequesterPlayerId = request.RequesterPlayerId, Approved = true
            }));
            Assert.True((await Next<CoopJoinDecisionPacket>(guest)).Approved);
            Assert.True(host.Send(new ReplicaSnapshotChunkPacket
            {
                SettlementKey = "home", SnapshotId = 7, TotalChunks = 1, TargetViewerId = welcome.AssignedPlayerId
            }));
            await Next<ReplicaSnapshotChunkPacket>(guest);
            while (!guest.MotionAvailable) await Task.Delay(10, token);
        }
        var frame = Frame();
        foreach (var p in frame.PawnDeltas) p.WalkRoute = 0;
        Assert.True(host.Send(frame));
        foreach (var guest in new[] { compact, padded })
        {
            ReplicaMotionPreview? preview = null;
            while (preview == null)
            {
                guest.DrainPreviews(part => preview = part);
                if (preview == null) await Task.Delay(5, token);
            }
            Assert.Equal(guest == padded, preview.HasWalkRoutes);
            Assert.Equal(frame.PawnDeltas.Count, preview.Points.Length);
            Assert.All(preview.Points, p => Assert.Equal(0u, p.WalkRoute));
        }
    }
}
