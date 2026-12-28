using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class EnemyReplicaRoutingTests
{
    private const string Key = "host-map";
    private sealed class Peer(int port, string name, WelcomePacket? previous = null) : IDisposable
    {
        private readonly RimSphereClientTransport _transport = new();
        private readonly List<IPacket> _inbox = [];
        public WelcomePacket Welcome => _inbox.OfType<WelcomePacket>().Single();
        public string Id => Welcome.AssignedPlayerId;
        public void Connect() => _transport.Connect("127.0.0.1", port, new HelloPacket
        {
            GameVersion = "1.7.5041", DisplayName = name, PlayerId = previous?.AssignedPlayerId ?? "",
            AuthToken = previous?.IssuedAuthToken ?? ""
        });
        public void Send(IPacket p) => _transport.Send(p);
        public void Subscribe() => Send(new ReplicaSubscribePacket { TargetSettlementKey = Key });
        public void Disconnect() => _transport.Disconnect();
        public void Dispose() => _transport.Dispose();
        public IEnumerable<T> Read<T>() where T : IPacket
        {
            _transport.DrainEvents(e => { if (e.PacketData != null) _inbox.Add(e.PacketData); });
            return _inbox.OfType<T>().ToArray();
        }
        public async Task<T> Expect<T>(Func<T, bool> predicate, int occurrence = 1) where T : IPacket
        {
            long until = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < until)
            {
                if (Read<T>().Where(predicate).Skip(occurrence - 1).FirstOrDefault() is { } item) return item;
                await Task.Delay(10);
            }
            throw new TimeoutException($"{name}: missing {typeof(T).Name}");
        }
    }

    private static ReplicaSnapshotChunkPacket Snapshot(uint id, string target, bool fogged) => new()
    {
        SnapshotId = id, SettlementKey = Key, TargetViewerId = target, IsHostileFoggedViewer = fogged,
        ChunkIndex = 0, TotalChunks = 1, ChunkBytes = [1, 2, 3]
    };

    private static ReplicaDeltaBatchPacket Delta(uint id, string target = "") =>
        new() { Sequence = id, SettlementKey = Key, TargetViewerId = target };

    [Fact]
    public async Task HostileSpectatorResubscribeReconnectAndRetreatKeepSeparateViews()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:", EnforceModPolicy = false,
            NewColonyProtectionHours = 0, WarPrepMinutes = 0, CombatLogGraceSeconds = 20
        }, _ => { });
        server.Start();
        using var host = new Peer(server.BoundPort, "Host");
        using var ally = new Peer(server.BoundPort, "Viewer");
        using var enemy = new Peer(server.BoundPort, "Invader");
        host.Connect(); ally.Connect(); enemy.Connect();
        await Task.WhenAll(host.Expect<WelcomePacket>(_ => true), ally.Expect<WelcomePacket>(_ => true),
            enemy.Expect<WelcomePacket>(_ => true));
        host.Send(new SettlementRegisterPacket { SettlementKey = Key, SettlementName = "Base", TileId = 81 });
        await ally.Expect<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Key));
        ally.Subscribe(); enemy.Subscribe();
        await host.Expect<ReplicaStreamStatePacket>(p => p.ViewerCount == 2 && p.RequestSnapshot);
        enemy.Send(new DiplomacyActionPacket { TargetPlayerId = host.Id, Action = DiplomacyActionKind.DeclareWar });
        await host.Expect<ReplicaStreamStatePacket>(p => p.ViewerCount == 1 && !p.RequestSnapshot &&
            p.ShouldStream && p.TargetViewerId == enemy.Id);
        Assert.Equal(ally.Id, Assert.Single(server.ReplicaRouter.GetViewers(Key)));
        enemy.Subscribe();
        await enemy.Expect<ServerNoticePacket>(p => p.Code == "PERM_DENIED");
        enemy.Send(new WarAttackRequestPacket
        {
            ClientNonce = "attack", TargetPlayerId = host.Id, TargetSettlementKey = Key,
            PawnUids = [enemy.Id + "_attacker"], DeclaredMarketValue = 2000, PayloadBlob = [4, 8, 9]
        });
        var battle = await enemy.Expect<WarBattleStatusPacket>(p => p.Phase == WarBattlePhase.Active);
        bool Fogged(ReplicaStreamStatePacket p) =>
            p.TargetViewerId == enemy.Id && p.RequestSnapshot && p.IsHostileFoggedViewer;
        await host.Expect<ReplicaStreamStatePacket>(Fogged);
        // A settlement report by anyone except the actual defender must not end fog.
        enemy.Send(new WarSettlementReportPacket { BattleId = battle.BattleId, FinalPhase = WarBattlePhase.EndedAttackerRetreated });
        enemy.Subscribe();
        await host.Expect<ReplicaStreamStatePacket>(Fogged, occurrence: 2);
        host.Send(Snapshot(1, enemy.Id, false)); // pre-war full snapshot still in transit
        host.Send(Snapshot(2, "", false));
        host.Send(Snapshot(3, "", true));
        host.Send(Snapshot(4, enemy.Id, true));
        host.Send(Snapshot(5, ally.Id, true));
        host.Send(Delta(1));
        host.Send(Delta(2, ally.Id));
        var unsafeDelta = Delta(3, enemy.Id);
        unsafeDelta.ColonyStatus = new ReplicaColonyStatus();
        host.Send(unsafeDelta);
        host.Send(Delta(4, enemy.Id));
        host.Send(Delta(5));
        await ally.Expect<ReplicaDeltaBatchPacket>(p => p.Sequence == 5);
        await enemy.Expect<ReplicaDeltaBatchPacket>(p => p.Sequence == 4);
        Assert.Equal(4u, Assert.Single(enemy.Read<ReplicaSnapshotChunkPacket>()).SnapshotId);
        Assert.Equal(2u, Assert.Single(ally.Read<ReplicaSnapshotChunkPacket>()).SnapshotId);
        Assert.Equal(4u, Assert.Single(enemy.Read<ReplicaDeltaBatchPacket>()).Sequence);
        Assert.Equal(new uint[] { 1, 5 }, ally.Read<ReplicaDeltaBatchPacket>().Select(d => d.Sequence));

        enemy.Disconnect();
        await host.Expect<WarBattleStatusPacket>(p => p.Phase == WarBattlePhase.AttackerDisconnectedGrace);
        using var back = new Peer(server.BoundPort, "Invader", enemy.Welcome);
        back.Connect();
        await back.Expect<WelcomePacket>(_ => true);
        await back.Expect<WarBattleStatusPacket>(p => p.Phase == WarBattlePhase.Active);
        await host.Expect<ReplicaStreamStatePacket>(Fogged, occurrence: 3);
        host.Send(Snapshot(6, back.Id, true));
        host.Send(Delta(6, back.Id));
        await back.Expect<ReplicaSnapshotChunkPacket>(p => p.SnapshotId == 6);
        await back.Expect<ReplicaDeltaBatchPacket>(p => p.Sequence == 6);

        back.Send(new ReplicaUnsubscribePacket { TargetSettlementKey = Key });
        await host.Expect<ReplicaStreamStatePacket>(p => p.TargetViewerId == back.Id && !p.RequestSnapshot, occurrence: 3);
        host.Send(Snapshot(7, back.Id, true));
        host.Send(Delta(7, back.Id));
        host.Send(new WarSettlementReportPacket { BattleId = battle.BattleId, FinalPhase = WarBattlePhase.EndedAttackerRetreated });
        await back.Expect<WarBattleStatusPacket>(p => p.Phase == WarBattlePhase.EndedAttackerRetreated);
        host.Send(Delta(8, back.Id));
        host.Send(Snapshot(8, back.Id, false));
        host.Send(Delta(9));
        await ally.Expect<ReplicaDeltaBatchPacket>(p => p.Sequence == 9);
        back.Subscribe();
        await back.Expect<ServerNoticePacket>(p => p.Code == "PERM_DENIED");
        Assert.Equal(6u, Assert.Single(back.Read<ReplicaSnapshotChunkPacket>()).SnapshotId);
        Assert.Equal(6u, Assert.Single(back.Read<ReplicaDeltaBatchPacket>()).Sequence);
        Assert.Equal(ally.Id, Assert.Single(server.ReplicaRouter.GetViewers(Key)));
    }

    [Fact]
    public async Task HostileDelta_AllowsFogOnlyColonyStatus_BlocksIntelColonyStatus()
    {
        Assert.False(new ReplicaColonyStatus().IsFogOnly());
        Assert.True(new ReplicaColonyStatus { FogMask = [0xFF] }.IsFogOnly());
        var withSilver = new ReplicaColonyStatus { FogMask = [0xFF] };
        withSilver.Resources["Silver"] = 10;
        Assert.False(withSilver.IsFogOnly());
        Assert.False(new ReplicaColonyStatus { FogMask = [0xFF], Research = new() }.IsFogOnly());

        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:", EnforceModPolicy = false,
            AllowPvpWar = true, NewColonyProtectionHours = 0, WarPrepMinutes = 0, CombatLogGraceSeconds = 20
        }, _ => { });
        server.Start();

        using var host = new Peer(server.BoundPort, "Host");
        using var enemy = new Peer(server.BoundPort, "Invader");
        host.Connect(); enemy.Connect();
        await Task.WhenAll(host.Expect<WelcomePacket>(_ => true), enemy.Expect<WelcomePacket>(_ => true));
        host.Send(new SettlementRegisterPacket { SettlementKey = Key, SettlementName = "Base", TileId = 81 });
        await enemy.Expect<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Key));

        enemy.Send(new WarAttackRequestPacket
        {
            ClientNonce = "atk_fog_test", TargetPlayerId = host.Id, TargetSettlementKey = Key,
            PawnUids = [enemy.Id + "_p1"], DeclaredMarketValue = 1000, PayloadBlob = [1, 2]
        });
        await enemy.Expect<WarBattleStatusPacket>(p => p.Phase == WarBattlePhase.Active);

        // Fog-only ColonyStatus MUST be delivered to attacker.
        var fogOnly = Delta(11, enemy.Id);
        fogOnly.ColonyStatus = new ReplicaColonyStatus { FogMask = [0xAA, 0x55] };
        host.Send(fogOnly);

        // Empty FogMask or intel-bearing ColonyStatus MUST be dropped.
        var emptyStatus = Delta(12, enemy.Id);
        emptyStatus.ColonyStatus = new ReplicaColonyStatus();
        host.Send(emptyStatus);

        var intelStatus = Delta(13, enemy.Id);
        intelStatus.ColonyStatus = new ReplicaColonyStatus { FogMask = [0xFF] };
        intelStatus.ColonyStatus.Resources["Silver"] = 999;
        host.Send(intelStatus);

        var sentinel = Delta(14, enemy.Id);
        host.Send(sentinel);

        await enemy.Expect<ReplicaDeltaBatchPacket>(p => p.Sequence == 14);
        var received = enemy.Read<ReplicaDeltaBatchPacket>().Select(d => d.Sequence).ToArray();
        Assert.Contains(11u, received);
        Assert.DoesNotContain(12u, received);
        Assert.DoesNotContain(13u, received);
        Assert.Equal(new byte[] { 0xAA, 0x55 }, enemy.Read<ReplicaDeltaBatchPacket>().Single(d => d.Sequence == 11u).ColonyStatus!.FogMask);
    }
}
