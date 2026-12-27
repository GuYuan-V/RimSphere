using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round27FixesTests
{
    private sealed class Peer : IDisposable
    {
        private readonly RimSphereClientTransport _link = new();
        private readonly List<IPacket> _received = [];
        internal string PlayerId { get; private set; } = "";

        internal Peer(int port, string name, PlayMode mode) =>
            _link.Connect("127.0.0.1", port, new HelloPacket
            {
                GameVersion = "1.7.5041",
                DisplayName = name,
                RequestedMode = mode,
                SupportsRoomInfo = true,
                SupportsWalkRoutes = mode == PlayMode.PureCoop,
                SupportsMotionPreview = mode == PlayMode.PureCoop
            });

        internal void Send(IPacket packet) => Assert.True(_link.Send(packet));

        internal async Task<WelcomePacket> WelcomeAsync()
        {
            var w = await Next<WelcomePacket>();
            PlayerId = w.AssignedPlayerId;
            return w;
        }

        internal async Task<T> Next<T>(Func<T, bool>? predicate = null) where T : class, IPacket
        {
            using var timeout = new CancellationTokenSource(5000);
            while (true)
            {
                _link.DrainEvents(e => { if (e.PacketData != null) _received.Add(e.PacketData); });
                var item = _received.OfType<T>().FirstOrDefault(p => predicate == null || predicate(p));
                if (item != null) { _received.Remove(item); return item; }
                await Task.Delay(5, timeout.Token);
            }
        }

        public void Dispose() => _link.Dispose();
    }

    [Fact]
    public void MapSnapshotRoundTripsSpaceAndFoundationAndReadsLegacyTail()
    {
        var snap = new MapSnapshotData
        {
            SettlementKey = "orb_1",
            SettlementName = "轨道飞船",
            SizeX = 4,
            SizeZ = 4,
            HostTileId = 1234,
            HostLayerId = 1,
            HostRenderWorld = true,
            DefTable = ["", "Space", "Substructure"],
            TerrainGrid = Enumerable.Repeat((ushort)1, 16).ToArray(),
            RoofGrid = new ushort[16],
            FogGrid = new byte[16],
            FoundationGrid = [0, 0, 2, 2, 0, 0, 2, 2, 0, 0, 0, 0, 0, 0, 0, 0]
        };
        byte[] encoded = snap.Encode();
        var decoded = MapSnapshotData.Decode(encoded);
        Assert.Equal(1234, decoded.HostTileId);
        Assert.Equal(1, decoded.HostLayerId);
        Assert.True(decoded.HostRenderWorld);
        Assert.Equal(snap.FoundationGrid, decoded.FoundationGrid);

        // Simulate a legacy payload without the trailing 4 fields.
        using var w = new BinaryPackWriter(4096);
        w.WriteString(snap.SettlementKey);
        w.WriteString(snap.SettlementName);
        w.WriteVarInt32(snap.SizeX);
        w.WriteVarInt32(snap.SizeZ);
        w.WriteSingle(snap.HostSimTime);
        w.WriteSingle(snap.DayPercent);
        w.WriteSingle(snap.SunGlow);
        w.WriteVarInt32(snap.HostTicksGame);
        w.WriteVarInt32(snap.HostGameStartAbsTick);
        w.WriteSingle(snap.HostTileLong);
        w.WriteSingle(snap.HostTileLat);
        w.WriteSingle(snap.HostOutdoorTemp);
        w.WriteString(snap.HostWeatherDefName);
        w.WriteList(snap.DefTable, static (bw, s) => bw.WriteString(s));
        GridRleCodec.WriteUInt16Rle(w, snap.TerrainGrid);
        GridRleCodec.WriteUInt16Rle(w, snap.RoofGrid);
        GridRleCodec.WriteByteRle(w, snap.FogGrid);
        w.WriteList(snap.Things, static (bw, t) => t.Write(bw));
        w.WriteList(snap.Pawns, static (bw, p) => p.Write(bw));
        w.WriteList(snap.PawnStates, static (bw, s) => s.Write(bw));
        w.WriteList(snap.Designations, static (bw, d) => d.Write(bw));
        w.WriteList(snap.ColonistScribeThingIds, static (bw, id) => bw.WriteVarInt32(id));
        w.WriteBytes(snap.ColonistScribeBlob);
        w.WriteList(snap.HostAlerts, static (bw, a) => a.Write(bw));
        w.WriteList(snap.HostLetters, static (bw, l) => l.Write(bw));
        w.WriteBool(false);
        ReplicaWorkProgressDto.WriteList(w, null);
        ReplicaColonyStatus.Write(w, null);
        var legacy = MapSnapshotData.Decode(w.ToArray());
        Assert.Equal(-1, legacy.HostTileId);
        Assert.Equal(0, legacy.HostLayerId);
        Assert.False(legacy.HostRenderWorld);
        Assert.Empty(legacy.FoundationGrid);
    }

    [Fact]
    public async Task PureCoopRejectsNonWarDiplomacyAndTransfersWhileKeepingDeclareWarRevocation()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:",
            EnforceModPolicy = false, EnableLanDiscovery = false, EnableMotionPreview = false,
            NewColonyProtectionHours = 0
        }, _ => { }, sessionOnlySettlements: true);
        server.Start();

        using var host = new Peer(server.BoundPort, "Host", PlayMode.Independent);
        using var guest = new Peer(server.BoundPort, "Guest", PlayMode.PureCoop);
        await host.WelcomeAsync();
        await guest.WelcomeAsync();
        host.Send(new SettlementRegisterPacket { SettlementKey = "stl_1", SettlementName = "Base", TileId = 5, CoopOpen = true });
        await guest.Next<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "stl_1"));

        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "stl_1", SupportsCompactRoutes = true });
        await host.Next<CoopJoinRequestPacket>();
        host.Send(new CoopJoinDecisionPacket { TargetSettlementKey = "stl_1", RequesterPlayerId = guest.PlayerId, Approved = true });
        Assert.True((await guest.Next<CoopJoinDecisionPacket>()).Approved);

        foreach (var act in new[] { DiplomacyActionKind.ProposeAlliance, DiplomacyActionKind.BreakAlliance, DiplomacyActionKind.ProposePeace })
        {
            guest.Send(new DiplomacyActionPacket { TargetPlayerId = host.PlayerId, Action = act });
            var notice = await guest.Next<ServerNoticePacket>(n => n.Code == "DIPLOMACY_ERR");
            Assert.True(notice.IsWarning);
        }

        guest.Send(new TransferPreparePacket
        {
            ClientNonce = "tx_1",
            Kind = TransferKind.VisitSupportPawns,
            TargetPlayerId = host.PlayerId,
            TargetSettlementKey = "stl_1",
            PawnUids = ["p1"],
            DeclaredMarketValue = 100,
            PayloadBlob = [1, 2, 3]
        });
        var txRes = await guest.Next<TransferResultPacket>(r => r.ClientNonce == "tx_1");
        Assert.Equal(TransferState.Rejected, txRes.State);

        // DeclareWar must remain functional so server security revocation stays intact.
        guest.Send(new DiplomacyActionPacket { TargetPlayerId = host.PlayerId, Action = DiplomacyActionKind.DeclareWar });
        await guest.Next<ServerNoticePacket>(n => n.Code == "DIPLOMACY_OK");
        Assert.False(server.ReplicaRouter.HasViewer("stl_1", guest.PlayerId));
    }

    [Fact]
    public async Task BroadcastSnapshotReachesFriendlyViewersWithViewportSupportAndExcludesEmptyTarget()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:",
            EnforceModPolicy = false, EnableLanDiscovery = false, EnableMotionPreview = true
        }, _ => { }, sessionOnlySettlements: true);
        server.Start();

        using var host = new Peer(server.BoundPort, "Host", PlayMode.Independent);
        using var g1 = new Peer(server.BoundPort, "G1", PlayMode.PureCoop);
        using var g2 = new Peer(server.BoundPort, "G2", PlayMode.PureCoop);
        await host.WelcomeAsync();
        await g1.WelcomeAsync();
        await g2.WelcomeAsync();
        host.Send(new SettlementRegisterPacket { SettlementKey = "ship", SettlementName = "Gravship", TileId = 9, CoopOpen = true });
        await g1.Next<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "ship"));
        await g2.Next<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "ship"));

        foreach (var g in new[] { g1, g2 })
        {
            g.Send(new CoopJoinRequestPacket { TargetSettlementKey = "ship", SupportsCompactRoutes = true });
            await host.Next<CoopJoinRequestPacket>(r => r.RequesterPlayerId == g.PlayerId);
            host.Send(new CoopJoinDecisionPacket { TargetSettlementKey = "ship", RequesterPlayerId = g.PlayerId, Approved = true });
            Assert.True((await g.Next<CoopJoinDecisionPacket>()).Approved);
        }
        await host.Next<ReplicaStreamStatePacket>(s => s.ViewerCount == 2);

        // Host broadcasts a map-switch snapshot with TargetViewerId == "".
        host.Send(new ReplicaSnapshotChunkPacket
        {
            SettlementKey = "ship",
            TargetViewerId = "",
            SnapshotId = 42,
            ChunkIndex = 0,
            TotalChunks = 1,
            ChunkBytes = [1, 2, 3, 4],
            SupportsViewport = true
        });
        var c1 = await g1.Next<ReplicaSnapshotChunkPacket>(c => c.SnapshotId == 42);
        var c2 = await g2.Next<ReplicaSnapshotChunkPacket>(c => c.SnapshotId == 42);
        Assert.True(c1.SupportsViewport);
        Assert.True(c2.SupportsViewport);
    }

    [Fact]
    public void SettlementRegisterPacketRoundTripsOptionalMapChangedFlag()
    {
        var plain = new SettlementRegisterPacket
        {
            SettlementKey = "k", SettlementName = "Home", TileId = 7, LayerId = 0, CoopOpen = true, MapChanged = false
        };
        var plainBytes = PacketRegistry.SerializePayload(plain);
        var plainRead = Assert.IsType<SettlementRegisterPacket>(PacketRegistry.DeserializePayload(plain.Type, plainBytes));
        Assert.False(plainRead.MapChanged);

        var switched = new SettlementRegisterPacket
        {
            SettlementKey = "k", SettlementName = "Landing", TileId = 1021, LayerId = 0, CoopOpen = true, MapChanged = true
        };
        var switchedBytes = PacketRegistry.SerializePayload(switched);
        var switchedRead = Assert.IsType<SettlementRegisterPacket>(PacketRegistry.DeserializePayload(switched.Type, switchedBytes));
        Assert.True(switchedRead.MapChanged);
        Assert.Equal(1021, switchedRead.TileId);
        Assert.True(switchedBytes.Length > plainBytes.Length);
    }

    [Fact]
    public async Task HostMapSwitchNotifiesCoopViewersToReapplyAndKeepsColonyOpen()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:",
            EnforceModPolicy = false, EnableLanDiscovery = false, EnableMotionPreview = false
        }, _ => { }, sessionOnlySettlements: true);
        server.Start();

        using var host = new Peer(server.BoundPort, "Host", PlayMode.Independent);
        using var guest = new Peer(server.BoundPort, "Guest", PlayMode.PureCoop);
        await host.WelcomeAsync();
        await guest.WelcomeAsync();

        host.Send(new SettlementRegisterPacket { SettlementKey = "ship", SettlementName = "轨道飞船", TileId = 10, LayerId = 1, CoopOpen = true });
        await guest.Next<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "ship" && s.LayerId == 1));

        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "ship" });
        await host.Next<CoopJoinRequestPacket>(r => r.RequesterPlayerId == guest.PlayerId);
        host.Send(new CoopJoinDecisionPacket { TargetSettlementKey = "ship", RequesterPlayerId = guest.PlayerId, Approved = true });
        Assert.True((await guest.Next<CoopJoinDecisionPacket>()).Approved);
        Assert.True(server.ReplicaRouter.HasViewer("ship", guest.PlayerId));

        // Host lands on a new map and sends MapChanged = true.
        host.Send(new SettlementRegisterPacket
        {
            SettlementKey = "ship", SettlementName = "逆重飞船着陆点",
            TileId = 1021, LayerId = 0, CoopOpen = true, MapChanged = true
        });
        var notice = await guest.Next<ServerNoticePacket>(n => n.Code == "HOST_MAP_CHANGED");
        Assert.Contains("逆重飞船着陆点", notice.Message);
        Assert.False(server.ReplicaRouter.HasViewer("ship", guest.PlayerId));

        var updated = await guest.Next<SettlementListPacket>(p =>
            p.Settlements.Any(s => s.SettlementKey == "ship" && s.TileId == 1021 && s.LayerId == 0 && s.CoopOpen));
        Assert.Equal("逆重飞船着陆点", Assert.Single(updated.Settlements).SettlementName);

        // Guest can immediately re-apply and be approved on the new map.
        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "ship" });
        await host.Next<CoopJoinRequestPacket>(r => r.RequesterPlayerId == guest.PlayerId);
        host.Send(new CoopJoinDecisionPacket { TargetSettlementKey = "ship", RequesterPlayerId = guest.PlayerId, Approved = true });
        Assert.True((await guest.Next<CoopJoinDecisionPacket>()).Approved);
        Assert.True(server.ReplicaRouter.HasViewer("ship", guest.PlayerId));
    }
}
