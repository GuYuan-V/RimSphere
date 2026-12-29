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
            AllowPvpWar = false,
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

        // 1. Attacking while server is in global PEACE mode is rejected!
        attacker.Send(new WarAttackRequestPacket
        {
            ClientNonce = "war_peace",
            TargetPlayerId = wDef!.AssignedPlayerId,
            TargetSettlementKey = "stl_def",
            PawnUids = new List<string> { "atk_p1" },
            PayloadBlob = new byte[] { 1, 2 }
        });
        await WaitUntilAsync(() => { Drain(); return atkNotices.Any(n => n.Code == "WAR_DENIED"); }, 3000);

        // 2. Enable global Hostile mode -> Attack succeeds directly without per-pair DeclareWar!
        server.Config.AllowPvpWar = true;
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

    [Fact]
    public void FogOfWarFilter_FlipsAttackerPerspectiveAndCopiesMapMetadata_WithoutLeakingDefenderIntel()
    {
        var full = new MapSnapshotData
        {
            SettlementKey = "stl_def",
            SettlementName = "DefBase",
            SizeX = 20,
            SizeZ = 20,
            HostTileId = 123,
            HostLayerId = 1,
            HostRenderWorld = true,
            TerrainGrid = new ushort[400],
            FoundationGrid = new ushort[400],
            RoofGrid = new ushort[400],
            FogGrid = new byte[400],
            ColonyStatus = new ReplicaColonyStatus(),
            WorkProgress = new List<ReplicaWorkProgressDto> { new() },
            ColonistScribeBlob = new byte[] { 9, 9 },
            ColonistScribeThingIds = new List<int> { 2001 },
            Things = new List<CompactThingRecord>
            {
                new() { ThingId = 50, CellX = 12, CellZ = 10, FactionTag = 1 }, // visible defender turret
                new() { ThingId = 51, CellX = 19, CellZ = 19, FactionTag = 1 }  // out of LOS
            },
            Pawns = new List<CompactPawnLook>
            {
                new() { ThingId = 1001, FactionTag = 3, DisplayName = "Invader" },
                new() { ThingId = 2001, FactionTag = 1, DisplayName = "Defender" },
                new() { ThingId = 2002, FactionTag = 1, DisplayName = "Hidden" }
            },
            PawnStates = new List<CompactPawnDelta>
            {
                new() { ThingId = 1001, X = 10.5f, Z = 10.5f, Flags = ReplicaHostilityFlags.Hostile },
                new() { ThingId = 2001, X = 13.5f, Z = 10.5f, Flags = 0 },
                new() { ThingId = 2002, X = 19.5f, Z = 19.5f, Flags = 0 }
            }
        };
        full.FoundationGrid[5] = 2;

        var owned = new HashSet<int> { 1001 };
        var obs = new List<FogOfWarFilter.ObserverPos> { new(10.5f, 10.5f) };
        var clipped = FogOfWarFilter.ClipSnapshotForAttacker(full, owned, obs, sightRadius: 6f);

        Assert.Equal(123, clipped.HostTileId);
        Assert.Equal(1, clipped.HostLayerId);
        Assert.True(clipped.HostRenderWorld);
        Assert.Equal((ushort)2, clipped.FoundationGrid[5]);
        Assert.Null(clipped.ColonyStatus);
        Assert.Null(clipped.WorkProgress);
        Assert.Empty(clipped.ColonistScribeBlob);

        var turret = Assert.Single(clipped.Things);
        Assert.Equal(50, turret.ThingId);
        Assert.Equal((byte)3, turret.FactionTag);
        Assert.Equal((byte)1, full.Things[0].FactionTag); // original snapshot not mutated

        Assert.Equal(2, clipped.Pawns.Count);
        var invLook = clipped.Pawns.Single(p => p.ThingId == 1001);
        var defLook = clipped.Pawns.Single(p => p.ThingId == 2001);
        Assert.Equal((byte)1, invLook.FactionTag);
        Assert.Equal((byte)3, defLook.FactionTag);
        Assert.False(ReplicaHostilityFlags.IsHostile(clipped.PawnStates.Single(s => s.ThingId == 1001).Flags));
        Assert.True(ReplicaHostilityFlags.IsHostile(clipped.PawnStates.Single(s => s.ThingId == 2001).Flags));

        // Live delta batch also flips perspective without mutating source.
        var batch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "stl_def",
            PawnDeltas = new List<CompactPawnDelta>
            {
                new() { ThingId = 1001, X = 10.5f, Z = 10.5f, Flags = ReplicaHostilityFlags.Hostile },
                new() { ThingId = 2001, X = 13.5f, Z = 10.5f, Flags = 0 }
            }
        };
        var clippedBatch = FogOfWarFilter.ClipDeltaBatch(
            batch, owned, obs, sightRadius: 6f, defenderColonistThingIds: new HashSet<int> { 2001 });
        Assert.False(ReplicaHostilityFlags.IsHostile(clippedBatch.PawnDeltas.Single(p => p.ThingId == 1001).Flags));
        Assert.True(ReplicaHostilityFlags.IsHostile(clippedBatch.PawnDeltas.Single(p => p.ThingId == 2001).Flags));
        Assert.True(ReplicaHostilityFlags.IsHostile(batch.PawnDeltas[0].Flags));
    }

    [Fact]
    public async Task WarSettlementReport_ReleasesDeadPawns_AndFriendlySupportStillBlocksAttack()
    {
        var emptyStatus = new WarBattleStatusPacket { BattleId = "b0", Phase = WarBattlePhase.Active, Summary = "ok" };
        var emptyDecoded = Assert.IsType<WarBattleStatusPacket>(
            PacketRegistry.DeserializePayload(emptyStatus.Type, PacketRegistry.SerializePayload(emptyStatus)));
        Assert.Empty(emptyDecoded.DeadPawnUids);
        Assert.Empty(emptyDecoded.CapturedPawnUids);

        var statusWithSettled = new WarBattleStatusPacket
        {
            BattleId = "b1",
            Phase = WarBattlePhase.EndedAttackerDefeated,
            Summary = "settled",
            DeadPawnUids = new List<string> { "p_dead" },
            CapturedPawnUids = new List<string> { "p_cap" }
        };
        var decodedSettled = Assert.IsType<WarBattleStatusPacket>(
            PacketRegistry.DeserializePayload(statusWithSettled.Type, PacketRegistry.SerializePayload(statusWithSettled)));
        Assert.Equal(new[] { "p_dead" }, decodedSettled.DeadPawnUids);
        Assert.Equal(new[] { "p_cap" }, decodedSettled.CapturedPawnUids);

        var cfg = new ServerConfig
        {
            ServerName = "War Reattack Test",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false,
            AllowPvpWar = true,
            NewColonyProtectionHours = 0,
            PostBattleProtectionHours = 0,
            WarPrepMinutes = 0
        };
        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var def = new RimSphereClientTransport();
        using var atk = new RimSphereClientTransport();
        WelcomePacket? wDef = null, wAtk = null;
        TransferDeliverPacket? defDel = null;
        var atkStatuses = new List<WarBattleStatusPacket>();
        var atkNotices = new List<ServerNoticePacket>();

        void Drain()
        {
            def.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wDef = w;
                else if (ev.PacketData is TransferDeliverPacket d) defDel = d;
            });
            atk.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wAtk = w;
                else if (ev.PacketData is WarBattleStatusPacket ws) atkStatuses.Add(ws);
                else if (ev.PacketData is ServerNoticePacket n) atkNotices.Add(n);
            });
        }

        def.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Def" });
        atk.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Atk" });
        await WaitUntilAsync(() => { Drain(); return wDef != null && wAtk != null; }, 4000);

        def.Send(new SettlementRegisterPacket { SettlementKey = "stl_def2", SettlementName = "Fort", TileId = 555 });
        await WaitUntilAsync(() => server.Database.GetAllSettlements().Any(s => s.SettlementKey == "stl_def2"), 3000);

        string pawnUid = $"{wAtk!.AssignedPlayerId}_p_9";
        atk.Send(new WarAttackRequestPacket
        {
            ClientNonce = "war_r1",
            TargetPlayerId = wDef!.AssignedPlayerId,
            TargetSettlementKey = "stl_def2",
            PawnUids = new List<string> { pawnUid },
            PayloadBlob = new byte[] { 1 }
        });
        await WaitUntilAsync(() => { Drain(); return defDel != null && atkStatuses.Any(s => s.Phase == WarBattlePhase.Active); }, 4000);
        def.Send(new TransferAckPacket { TransferId = defDel!.TransferId, Accepted = true });
        await WaitUntilAsync(() => server.Database.GetPawnLocation(pawnUid) == PawnLocationState.AtRemoteHost, 3000);

        // Defender reports pawn dead -> server releases pawnUid back to Home and echoes DeadPawnUids!
        string battleId = atkStatuses.First(s => s.Phase == WarBattlePhase.Active).BattleId;
        def.Send(new WarSettlementReportPacket
        {
            BattleId = battleId,
            FinalPhase = WarBattlePhase.EndedAttackerDefeated,
            DeadPawnUids = new List<string> { pawnUid },
            Summary = "defeated"
        });
        await WaitUntilAsync(() => { Drain(); return atkStatuses.Any(s => s.Phase == WarBattlePhase.EndedAttackerDefeated); }, 3000);
        Assert.Equal(PawnLocationState.Home, server.Database.GetPawnLocation(pawnUid));
        Assert.Contains(pawnUid, atkStatuses.First(s => s.Phase == WarBattlePhase.EndedAttackerDefeated).DeadPawnUids);

        // Immediate re-attack succeeds cleanly!
        atkStatuses.Clear();
        defDel = null;
        atk.Send(new WarAttackRequestPacket
        {
            ClientNonce = "war_r2",
            TargetPlayerId = wDef.AssignedPlayerId,
            TargetSettlementKey = "stl_def2",
            PawnUids = new List<string> { pawnUid },
            PayloadBlob = new byte[] { 2 }
        });
        await WaitUntilAsync(() => { Drain(); return defDel != null && atkStatuses.Any(s => s.Phase == WarBattlePhase.Active); }, 4000);
        Assert.Contains(atkStatuses, s => s.Phase == WarBattlePhase.Active);

        // Friendly support pawn MUST still block attacking.
        string supportUid = $"{wAtk.AssignedPlayerId}_p_sup";
        var prep = server.Database.TryPrepareTransfer(wAtk.AssignedPlayerId, "Atk", new TransferPreparePacket
        {
            ClientNonce = "sup_block_1",
            Kind = TransferKind.VisitSupportPawns,
            TargetPlayerId = wDef.AssignedPlayerId,
            TargetSettlementKey = "stl_def2",
            PawnUids = new List<string> { supportUid },
            PayloadBlob = new byte[] { 3 }
        }, 100000);
        Assert.True(prep.Ok);
        server.Database.AckTransfer(prep.TransferId, wDef.AssignedPlayerId, accepted: true);
        Assert.True(server.Database.HasFriendlySupportPawnsAtSettlement(wAtk.AssignedPlayerId, "stl_def2"));

        atkNotices.Clear();
        atk.Send(new WarAttackRequestPacket
        {
            ClientNonce = "war_blocked_by_sup",
            TargetPlayerId = wDef.AssignedPlayerId,
            TargetSettlementKey = "stl_def2",
            PawnUids = new List<string> { $"{wAtk.AssignedPlayerId}_p_other" },
            PayloadBlob = new byte[] { 4 }
        });
        await WaitUntilAsync(() => { Drain(); return atkNotices.Any(n => n.Code == "WAR_DENIED"); }, 3000);
        Assert.Contains(atkNotices, n => n.Code == "WAR_DENIED");
    }

    [Fact]
    public void FogOfWarFilter_PreservesDraftAndFireAtWillFlags_WhileFlippingHostilityBits()
    {
        var observers = new List<FogOfWarFilter.ObserverPos> { new(10.5f, 10.5f) };
        var ownedIds = new HashSet<int> { 101 };
        var batch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "stl_def_flags",
            Sequence = 12,
            PawnDeltas = new List<CompactPawnDelta>
            {
                // Attacker's own invader on defender map: Drafted (0x01) + Hostile-to-defender (0x10) + FireAtWill (0x20)
                new() { ThingId = 101, X = 10.5f, Z = 10.5f, Flags = 0x01 | 0x10 | 0x20 },
                // Defender pawn: not hostile to defender (0x00), standing inside LOS
                new() { ThingId = 202, X = 14.5f, Z = 10.5f, Flags = 0x00 }
            }
        };

        var clipped = FogOfWarFilter.ClipDeltaBatch(
            batch,
            ownedIds,
            observers,
            24.0f,
            (_, _) => false,
            defenderColonistThingIds: new HashSet<int> { 202 });
        var own = Assert.Single(clipped.PawnDeltas, p => p.ThingId == 101);
        var def = Assert.Single(clipped.PawnDeltas, p => p.ThingId == 202);

        Assert.Equal(0x01, own.Flags & 0x01); // Drafted preserved
        Assert.Equal(0x20, own.Flags & 0x20); // FireAtWill preserved
        Assert.Equal(0x00, own.Flags & 0x10); // Own invader is NOT hostile to attacker
        Assert.Equal(0x10, def.Flags & 0x10); // Defender IS hostile to attacker
    }

    [Fact]
    public void FogOfWarFilter_StationaryDefenderRemainsVisibleAcrossEmptyDeltaTicks()
    {
        var observers = new List<FogOfWarFilter.ObserverPos> { new(10.5f, 10.5f) };
        bool IsOpaque(int x, int z) => false;

        // Even when a quiet tick emits zero PawnDeltas, direct LOS scanning stays true consistently.
        for (int tick = 0; tick < 5; tick++)
        {
            Assert.True(FogOfWarFilter.IsPointVisible(14.5f, 12.5f, observers, FogOfWarFilter.DefaultAttackerSightRadius, IsOpaque));
        }
        // Outside sight radius stays false consistently.
        Assert.False(FogOfWarFilter.IsPointVisible(50.5f, 50.5f, observers, FogOfWarFilter.DefaultAttackerSightRadius, IsOpaque));
    }

    [Fact]
    public void RemoteGizmoDescriptor_RoundTripsDraftFireAtWillAndPickup()
    {
        var original = new RemoteReplyPacket
        {
            RequestId = "giz_inv_1",
            SettlementKey = "stl_war",
            TargetPlayerId = "p_atk",
            Success = true,
            Gizmos = new List<RemoteGizmoDescriptor>
            {
                new()
                {
                    GizmoKey = RemoteGizmoDescriptor.DraftKey,
                    Label = "取消征召",
                    TargetMode = GizmoTargetMode.Toggle,
                    ToggleState = true,
                    HotKeyDefName = "Command_ColonistDraft",
                    Groupable = true,
                    GroupKey = 81729172,
                    Order = -30f
                },
                new()
                {
                    GizmoKey = RemoteGizmoDescriptor.FireAtWillKey,
                    Label = "自由开火",
                    TargetMode = GizmoTargetMode.Toggle,
                    ToggleState = true,
                    Groupable = true,
                    GroupKey = 81729173,
                    Order = -29f
                },
                new()
                {
                    GizmoKey = "invader:pickup",
                    Label = "拾取战利品",
                    TargetMode = GizmoTargetMode.TargetThing,
                    Order = -22f
                }
            }
        };

        var payload = PacketRegistry.SerializePayload(original);
        var decoded = PacketRegistry.DeserializePayload(original.Type, payload);
        var roundTrip = Assert.IsType<RemoteReplyPacket>(decoded);
        Assert.Equal(3, roundTrip.Gizmos.Count);
        Assert.Equal(RemoteGizmoDescriptor.DraftKey, roundTrip.Gizmos[0].GizmoKey);
        Assert.True(roundTrip.Gizmos[0].ToggleState);
        Assert.Equal(RemoteGizmoDescriptor.FireAtWillKey, roundTrip.Gizmos[1].GizmoKey);
        Assert.Equal("invader:pickup", roundTrip.Gizmos[2].GizmoKey);
        Assert.Equal(GizmoTargetMode.TargetThing, roundTrip.Gizmos[2].TargetMode);
    }

    [Fact]
    public void FogOfWarFilter_DamagePulse_PreservesVisibleVictimAndStripsHidden()
    {
        var observers = new List<FogOfWarFilter.ObserverPos> { new(10.5f, 10.5f) };
        var ownedIds = new HashSet<int> { 1001 };
        bool IsWall(int x, int z) => x == 15 && z is >= 0 and <= 25;

        var batch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "stl_dmg",
            Sequence = 15,
            CombatVisuals = new List<CombatVisualEvent>
            {
                new() { Kind = CombatVisualKind.DamagePulse, SourceThingId = 2001, StartX = 13.5f, StartZ = 10.5f, TargetX = 13.5f, TargetZ = 10.5f, Value = 18.5f },
                new() { Kind = CombatVisualKind.DamagePulse, SourceThingId = 2002, StartX = 18.5f, StartZ = 10.5f, TargetX = 18.5f, TargetZ = 10.5f, Value = 42.0f },
                new() { Kind = CombatVisualKind.DamagePulse, SourceThingId = 2003, StartX = 60.5f, StartZ = 60.5f, TargetX = 60.5f, TargetZ = 60.5f, Value = 9.0f }
            }
        };

        var clipped = FogOfWarFilter.ClipDeltaBatch(batch, ownedIds, observers, 24.0f, IsWall);
        var dmg = Assert.Single(clipped.CombatVisuals);
        Assert.Equal(CombatVisualKind.DamagePulse, dmg.Kind);
        Assert.Equal(2001, dmg.SourceThingId);
        Assert.Equal(18.5f, dmg.Value);
    }

    [Fact]
    public async Task AdminOffline_NewPlayerJoiningEmptyServer_NeverPromotedToSuperAdmin()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Admin Offline Guard Server",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        WelcomePacket? w1 = null;
        using (var first = new RimSphereClientTransport())
        {
            first.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "FirstAdmin" });
            await WaitUntilAsync(() =>
            {
                first.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) w1 = w; });
                return w1 != null;
            }, 3000);
            Assert.NotNull(w1);
            Assert.Equal(PlayerRole.SuperAdmin, w1!.Role);
        }

        // Wait until the server has 0 online players.
        await WaitUntilAsync(() => server.GetOnlinePlayersSnapshot().Count == 0, 3000);
        Assert.Empty(server.GetOnlinePlayersSnapshot());

        // Now a brand-new regular player connects to the empty server.
        WelcomePacket? w2 = null;
        using (var second = new RimSphereClientTransport())
        {
            second.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "NormalJoiner" });
            await WaitUntilAsync(() =>
            {
                second.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) w2 = w; });
                return w2 != null;
            }, 3000);
            Assert.NotNull(w2);
            Assert.Equal(PlayerRole.Player, w2!.Role);
            Assert.NotEqual(w1!.AssignedPlayerId, w2.AssignedPlayerId);
        }
    }

    [Fact]
    public async Task OfflineClaimedTile_RemainsBlockedForStartingSiteReserve()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Offline Land Guard Server",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        var tile = new HomeTile(0, 123);
        WelcomePacket? w1 = null;
        using (var owner = new RimSphereClientTransport())
        {
            owner.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "TileOwner" });
            await WaitUntilAsync(() =>
            {
                owner.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) w1 = w; });
                return w1 != null;
            }, 3000);

            owner.Send(new LandPacket { Op = LandOp.Query });
            await Task.Delay(50);
            owner.Send(new LandPacket
            {
                Op = LandOp.Register,
                Registration = new SettlementRegisterPacket { SettlementKey = "stl_off", SettlementName = "OwnerBase", TileId = 123, LayerId = 0 },
                Claims = new List<LandClaim> { new(tile, "OwnerBase") }
            });
            await WaitUntilAsync(() => server.Database.GetLand(tile) != null, 3000);
        }

        // Wait until owner is fully offline.
        await WaitUntilAsync(() => server.GetOnlinePlayersSnapshot().Count == 0, 3000);

        LandPacket? reply = null;
        using (var newcomer = new RimSphereClientTransport())
        {
            WelcomePacket? w2 = null;
            newcomer.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Newcomer" });
            await WaitUntilAsync(() =>
            {
                newcomer.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) w2 = w; });
                return w2 != null;
            }, 3000);

            newcomer.Send(new LandPacket { Op = LandOp.Query });
            await Task.Delay(50);
            newcomer.Send(new LandPacket { Op = LandOp.Reserve, Request = 7, Site = tile });
            await WaitUntilAsync(() =>
            {
                newcomer.DrainEvents(ev =>
                {
                    if (ev.PacketData is LandPacket lp && lp.Op is LandOp.Granted or LandOp.Denied)
                        reply = lp;
                });
                return reply != null;
            }, 3000);
        }

        Assert.NotNull(reply);
        Assert.Equal(LandOp.Denied, reply!.Op);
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
