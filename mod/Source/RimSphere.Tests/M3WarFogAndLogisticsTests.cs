using System.Text;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class M3WarFogAndLogisticsTests
{
    [Fact]
    public void FogOfWarFilter_PhysicallyStripsUnexposedDefenderUnitsAndWallsLos_AntiMapHack()
    {
        // Attacker stands at (10, 10). Solid wall runs vertically at x = 15 (z = 0..25).
        // Defender A stands at (13, 10) -> in clear LOS within sight radius -> VISIBLE!
        // Defender B stands at (18, 10) -> behind solid granite wall -> BLOCKED (physically removed)!
        // Defender C stands at (45, 10) -> out of sight radius -> BLOCKED!
        var attackers = new List<FogOfWarFilter.ObserverPos> { new(10.5f, 10.5f) };
        var attackerOwned = new HashSet<int> { 1001 };
        bool IsWall(int x, int z) => x == 15 && z is >= 0 and <= 25;

        var fullDelta = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "stl_defender",
            Sequence = 7,
            PawnDeltas = new List<CompactPawnDelta>
            {
                new() { ThingId = 1001, X = 10.5f, Z = 10.5f, HealthPercent = 100 }, // attacker own pawn
                new() { ThingId = 2001, X = 13.5f, Z = 10.5f, HealthPercent = 100 }, // visible defender
                new() { ThingId = 2002, X = 18.5f, Z = 10.5f, HealthPercent = 100 }, // hidden behind wall!
                new() { ThingId = 2003, X = 45.5f, Z = 10.5f, HealthPercent = 100 }  // far away in base!
            },
            CombatVisuals = new List<CombatVisualEvent>
            {
                new() { Kind = CombatVisualKind.ProjectileLaunch, SourceThingId = 2001, StartX = 13.5f, StartZ = 10.5f, TargetX = 10.5f, TargetZ = 10.5f },
                new() { Kind = CombatVisualKind.Explosion, SourceThingId = 2003, StartX = 45.5f, StartZ = 10.5f, TargetX = 45.5f, TargetZ = 10.5f }
            }
        };

        var clipped = FogOfWarFilter.ClipDeltaBatch(fullDelta, attackerOwned, attackers, 18.5f, IsWall);

        Assert.Equal(2, clipped.PawnDeltas.Count);
        Assert.Contains(clipped.PawnDeltas, p => p.ThingId == 1001);
        Assert.Contains(clipped.PawnDeltas, p => p.ThingId == 2001);
        Assert.DoesNotContain(clipped.PawnDeltas, p => p.ThingId == 2002); // wall-occluded unit NEVER leaked!
        Assert.DoesNotContain(clipped.PawnDeltas, p => p.ThingId == 2003); // far defender NEVER leaked!
        Assert.Single(clipped.CombatVisuals);
        Assert.Equal(2001, clipped.CombatVisuals[0].SourceThingId);
    }

    [Fact]
    public async Task WarBattle_AntiCombatLog_OfflineProtectionAndReputationPenalty()
    {
        var cfg = new ServerConfig
        {
            ServerName = "M3 War Arbitration Server",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false,
            NewColonyProtectionHours = 0,
            WarPrepMinutes = 0,
            CombatLogGraceSeconds = 1, // fast deterministic timeout for test
            CombatLogReputationPenalty = 25
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var defender = new RimSphereClientTransport();
        using var attacker = new RimSphereClientTransport();

        WelcomePacket? wDef = null, wAtk = null;
        var atkStatuses = new List<WarBattleStatusPacket>();
        var defStreamStates = new List<ReplicaStreamStatePacket>();
        TransferDeliverPacket? defGotInvaders = null;
        var atkNotices = new List<ServerNoticePacket>();

        void Drain()
        {
            defender.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wDef = w;
                else if (ev.PacketData is ReplicaStreamStatePacket st) defStreamStates.Add(st);
                else if (ev.PacketData is TransferDeliverPacket d) defGotInvaders = d;
            });
            attacker.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wAtk = w;
                else if (ev.PacketData is WarBattleStatusPacket ws) atkStatuses.Add(ws);
                else if (ev.PacketData is ServerNoticePacket n) atkNotices.Add(n);
            });
        }

        defender.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Defender" });
        attacker.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Attacker" });
        await WaitUntilAsync(() => { Drain(); return wDef != null && wAtk != null; }, 4000);

        defender.Send(new SettlementRegisterPacket { SettlementKey = "stl_def", SettlementName = "Citadel", TileId = 808 });
        await WaitUntilAsync(() => server.Database.GetAllSettlements().Any(s => s.SettlementKey == "stl_def"), 3000);

        // 1. Attacking while NEUTRAL is rejected!
        attacker.Send(new WarAttackRequestPacket
        {
            ClientNonce = "war_neutral",
            TargetPlayerId = wDef!.AssignedPlayerId,
            TargetSettlementKey = "stl_def",
            PawnUids = new List<string> { "atk_p1" },
            PayloadBlob = new byte[] { 1, 2 }
        });
        await WaitUntilAsync(() => { Drain(); return atkNotices.Any(n => n.Code == "WAR_DENIED"); }, 3000);

        // 2. Declare War -> Attack succeeds -> Defender receives invaders AND HostileFogged stream request!
        attacker.Send(new DiplomacyActionPacket { TargetPlayerId = wDef.AssignedPlayerId, Action = DiplomacyActionKind.DeclareWar });
        await WaitUntilAsync(() => server.Database.GetRelationBetween(wAtk!.AssignedPlayerId, wDef.AssignedPlayerId) == DiplomacyRelation.Hostile, 3000);

        string invaderUid = $"{wAtk!.AssignedPlayerId}_p_77";
        attacker.Send(new WarAttackRequestPacket
        {
            ClientNonce = "war_go_1",
            TargetPlayerId = wDef.AssignedPlayerId,
            TargetSettlementKey = "stl_def",
            PawnUids = new List<string> { invaderUid },
            DeclaredMarketValue = 6000,
            Summary = "Assault Squad",
            PayloadBlob = new byte[] { 3, 4, 5 }
        });

        await WaitUntilAsync(() =>
        {
            Drain();
            return defGotInvaders != null
                && defStreamStates.Any(s => s.IsHostileFoggedViewer && s.TargetViewerId == wAtk.AssignedPlayerId)
                && atkStatuses.Any(s => s.Phase == WarBattlePhase.Active);
        }, 4000);

        defender.Send(new TransferAckPacket { TransferId = defGotInvaders!.TransferId, Accepted = true });
        await WaitUntilAsync(() => server.Database.GetPawnLocation(invaderUid) == PawnLocationState.AtRemoteHost, 3000);

        // 3. Defender pulls ethernet mid-battle (combat log)!
        defender.Disconnect();

        // Wait for grace period (1s) -> server rules Defender Forfeit!
        await WaitUntilAsync(() =>
        {
            Drain();
            return atkStatuses.Any(s => s.Phase == WarBattlePhase.EndedDefenderForfeitCombatLog);
        }, 5000);

        Assert.Equal(75, server.Database.GetPlayerReputation(wDef.AssignedPlayerId)); // 100 - 25 penalty
        Assert.Equal(PawnLocationState.Home, server.Database.GetPawnLocation(invaderUid)); // Attacker pawns freed!
        Assert.Contains(server.Database.GetRecentAuditLogs(10), l => l.Category == "COMBAT_LOG_FORFEIT");

        // 4. Defender reconnects later -> immediately receives PawnRevokedPacket to destroy old invader copy!
        using var defenderBack = new RimSphereClientTransport();
        PawnRevokedPacket? revoked = null;
        defenderBack.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            PlayerId = wDef.AssignedPlayerId,
            AuthToken = wDef.IssuedAuthToken,
            DisplayName = "Defender"
        });
        await WaitUntilAsync(() =>
        {
            defenderBack.DrainEvents(ev => { if (ev.PacketData is PawnRevokedPacket r) revoked = r; });
            return revoked != null;
        }, 4000);

        Assert.NotNull(revoked);
        Assert.Contains(invaderUid, revoked!.PawnUids);
    }

    [Fact]
    public async Task PrisonerRansom_PayRansom_ReturnsPawnAndPaysOfflineCaptorSilver()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Ransom Test Server",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var captor = new RimSphereClientTransport();
        using var owner = new RimSphereClientTransport();

        WelcomePacket? wCap = null, wOwn = null;
        RansomListPacket? ownerRansoms = null;
        TransferDeliverPacket? ownerGotPawnBack = null;

        void Drain()
        {
            captor.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) wCap = w; });
            owner.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wOwn = w;
                else if (ev.PacketData is RansomListPacket rl && rl.Ransoms.Count > 0) ownerRansoms = rl;
                else if (ev.PacketData is TransferDeliverPacket d && d.Kind == TransferKind.PawnReturn) ownerGotPawnBack = d;
            });
        }

        captor.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Captor" });
        owner.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Owner" });
        await WaitUntilAsync(() => { Drain(); return wCap != null && wOwn != null; }, 4000);

        captor.Send(new RansomActionPacket
        {
            Action = RansomActionKind.Create,
            OwnerPlayerId = wOwn!.AssignedPlayerId,
            PawnUid = "own_p_5",
            PawnName = "CapturedHero",
            RansomSilver = 2500,
            PawnPayloadBlob = new byte[] { 11, 22, 33 }
        });

        await WaitUntilAsync(() => { Drain(); return ownerRansoms != null; }, 3000);
        string ransomId = ownerRansoms!.Ransoms[0].RansomId;

        // Captor logs offline -> Owner pays ransom -> Owner gets pawn back immediately!
        captor.Disconnect();
        await Task.Delay(120);

        owner.Send(new RansomActionPacket { Action = RansomActionKind.Pay, RansomId = ransomId });
        await WaitUntilAsync(() => { Drain(); return ownerGotPawnBack != null; }, 3000);
        Assert.Contains("own_p_5", ownerGotPawnBack!.PawnUids);

        // Captor reconnects later -> receives offline SILVER:2500 payout!
        using var captorBack = new RimSphereClientTransport();
        TransferDeliverPacket? silver = null;
        captorBack.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            PlayerId = wCap!.AssignedPlayerId,
            AuthToken = wCap.IssuedAuthToken,
            DisplayName = "Captor"
        });
        await WaitUntilAsync(() =>
        {
            captorBack.DrainEvents(ev => { if (ev.PacketData is TransferDeliverPacket d) silver = d; });
            return silver != null;
        }, 4000);

        Assert.Equal("SILVER:2500", Encoding.UTF8.GetString(silver!.PayloadBlob));
    }

    [Fact]
    public async Task RemoteLogistics_PermissionEnforced_AndWorkMatrixRoundtrip()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Logistics Server",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var host = new RimSphereClientTransport();
        using var coop = new RimSphereClientTransport();

        WelcomePacket? wHost = null, wCoop = null;
        RemoteLogisticsQueryPacket? hostGotQuery = null;
        List<RemoteLogisticsMutatePacket> edits = new();
        RemoteLogisticsSnapshotPacket? coopGotSnap = null;
        ServerNoticePacket? coopDenied = null;
        CoopJoinRequestPacket? pending = null;
        CoopJoinDecisionPacket? granted = null;
        PermissionUpdatePacket? rights = null;

        void Drain()
        {
            host.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wHost = w;
                else if (ev.PacketData is RemoteLogisticsQueryPacket q) hostGotQuery = q;
                else if (ev.PacketData is RemoteLogisticsMutatePacket edit) edits.Add(edit);
                else if (ev.PacketData is CoopJoinRequestPacket join) pending = join;
            });
            coop.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wCoop = w;
                else if (ev.PacketData is RemoteLogisticsSnapshotPacket s) coopGotSnap = s;
                else if (ev.PacketData is ServerNoticePacket n && n.Code == "PERM_DENIED") coopDenied = n;
                else if (ev.PacketData is CoopJoinDecisionPacket join) granted = join;
                else if (ev.PacketData is PermissionUpdatePacket update) rights = update;
            });
        }

        host.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Host" });
        coop.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "CoopMember" });
        await WaitUntilAsync(() => { Drain(); return wHost != null && wCoop != null; }, 4000);

        host.Send(new SettlementRegisterPacket { SettlementKey = "stl_logi", SettlementName = "Factory", TileId = 333, CoopOpen = true });
        await WaitUntilAsync(() => server.Database.GetAllSettlements().Any(s => s.SettlementKey == "stl_logi"), 3000);

        // Unauthorized query blocked.
        coop.Send(new RemoteLogisticsQueryPacket { RequestId = "q1", SettlementKey = "stl_logi", Kind = LogisticsKind.WorkPriorities });
        await WaitUntilAsync(() => { Drain(); return coopDenied != null; }, 3000);
        Assert.NotNull(coopDenied);
        Assert.Null(hostGotQuery);

        // Controlling pawns does not also grant the logistics panel.
        coop.Send(new CoopJoinRequestPacket { TargetSettlementKey = "stl_logi" });
        await WaitUntilAsync(() => { Drain(); return pending != null; }, 3000);
        Assert.Equal(wCoop!.AssignedPlayerId, pending!.RequesterPlayerId);
        host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "stl_logi", RequesterPlayerId = pending.RequesterPlayerId, Approved = true,
            GrantedPermissions = ColonyPermissionFlags.View | ColonyPermissionFlags.ControlHostPawns
        });
        await WaitUntilAsync(() => { Drain(); return granted != null; }, 3000);
        Assert.True(granted!.Approved);
        coopDenied = null;
        coop.Send(new RemoteLogisticsQueryPacket { RequestId = "q-control", SettlementKey = "stl_logi", Kind = LogisticsKind.WorkPriorities });
        await WaitUntilAsync(() => { Drain(); return coopDenied != null; }, 3000);
        Assert.NotNull(coopDenied);
        Assert.Null(hostGotQuery);

        async Task DenyMutation(RemoteLogisticsMutatePacket edit)
        {
            coopDenied = null;
            coop.Send(edit);
            await WaitUntilAsync(() => { Drain(); return coopDenied != null; }, 3000);
            Assert.NotNull(coopDenied);
        }
        var schedule = new RemoteLogisticsMutatePacket
        {
            SettlementKey = "stl_logi", Kind = LogisticsKind.WorkPriorities, SenderPlayerId = wHost!.AssignedPlayerId,
            PawnId = 10, Action = ReplicaWorkSchedule.ChangeHours, DefName = "Sleep", IntValue = 2
        };
        await DenyMutation(schedule);

        // An approved member with logistics alone can change hours and receive the snapshot.
        host.Send(new PermissionUpdatePacket
        {
            SettlementKey = "stl_logi",
            TargetPlayerId = wCoop!.AssignedPlayerId,
            Permissions = ColonyPermissionFlags.ManageLogistics
        });
        await WaitUntilAsync(() => { Drain(); return rights != null; }, 3000);
        Assert.Equal(ColonyPermissionFlags.View | ColonyPermissionFlags.ManageLogistics, rights!.Permissions);
        await DenyMutation(new RemoteLogisticsMutatePacket
            { SettlementKey = "stl_logi", Kind = LogisticsKind.WorkbenchBills, Action = "DeleteBill" });
        await DenyMutation(new RemoteLogisticsMutatePacket
            { SettlementKey = "stl_logi", Kind = LogisticsKind.WorkPriorities, Action = "DeleteBill" });
        coop.Send(schedule);

        coop.Send(new RemoteLogisticsQueryPacket { RequestId = "q2", SettlementKey = "stl_logi", Kind = LogisticsKind.WorkPriorities });
        await WaitUntilAsync(() => { Drain(); return hostGotQuery != null; }, 3000);
        Assert.Equal(wCoop.AssignedPlayerId, Assert.Single(edits).SenderPlayerId);

        host.Send(new RemoteLogisticsSnapshotPacket
        {
            RequestId = "q2",
            SettlementKey = "stl_logi",
            TargetPlayerId = hostGotQuery!.SenderPlayerId,
            Kind = LogisticsKind.WorkPriorities,
            WorkTypeDefs = new List<string> { "Doctor", "Construction" },
            WorkTypeLabels = new List<string> { "医生", "建造" },
            WorkRows = new List<RemoteWorkRowDto>
            {
                new() { PawnId = 10, PawnName = "Builder1", Priorities = new List<byte> { 2, 1 } }
            }
        });

        await WaitUntilAsync(() => { Drain(); return coopGotSnap != null; }, 3000);
        Assert.Single(coopGotSnap!.WorkRows);
        Assert.Equal("Builder1", coopGotSnap.WorkRows[0].PawnName);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25);
        }
    }
}
