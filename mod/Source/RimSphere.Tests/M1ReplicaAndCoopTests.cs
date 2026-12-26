using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class M1ReplicaAndCoopTests
{
    [Fact]
    public void MapSnapshot_250x250ColonyWith2000Things_CompressesUnder35KB()
    {
        const int size = 250;
        int cells = size * size; // 62,500 cells
        var lookup = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var snap = new MapSnapshotData
        {
            SettlementKey = "stl_mega_base",
            SettlementName = "Starlight Bastion",
            SizeX = size,
            SizeZ = size,
            HostSimTime = 4200f,
            DayPercent = 0.5f,
            SunGlow = 1f,
            TerrainGrid = new ushort[cells],
            RoofGrid = new ushort[cells],
            FogGrid = new byte[cells]
        };

        ushort soil = snap.InternDef("Soil", lookup);
        ushort richSoil = snap.InternDef("SoilRich", lookup);
        ushort stoneTile = snap.InternDef("TileGranite", lookup);
        ushort roofConstructed = snap.InternDef("RoofConstructed", lookup);

        for (int z = 0; z < size; z++)
        {
            for (int x = 0; x < size; x++)
            {
                int idx = z * size + x;
                if (x is >= 90 and <= 150 && z is >= 90 and <= 150)
                {
                    snap.TerrainGrid[idx] = stoneTile;
                    snap.RoofGrid[idx] = roofConstructed;
                }
                else if (x is >= 60 and <= 85 && z is >= 90 and <= 130)
                {
                    snap.TerrainGrid[idx] = richSoil;
                }
                else
                {
                    snap.TerrainGrid[idx] = soil;
                }
                snap.FogGrid[idx] = (x < 20 && z < 20) ? (byte)1 : (byte)0;
            }
        }

        ushort wallDef = snap.InternDef("Wall", lookup);
        ushort granite = snap.InternDef("BlocksGranite", lookup);
        ushort bedDef = snap.InternDef("Blueprint_DoubleBed", lookup);
        ushort wood = snap.InternDef("WoodLog", lookup);

        for (int i = 0; i < 2000; i++)
        {
            bool isBlueprint = i % 5 == 0;
            snap.Things.Add(new CompactThingRecord
            {
                ThingId = 5000 + i,
                DefIdx = isBlueprint ? bedDef : wallDef,
                StuffIdx = isBlueprint ? wood : granite,
                CellX = (ushort)(90 + (i % 60)),
                CellZ = (ushort)(90 + (i / 60)),
                Rotation = (byte)(i % 4),
                StackCount = 1,
                HitPoints = isBlueprint ? -1 : 450,
                Flags = isBlueprint ? (byte)0x04 : (byte)0,
                FactionTag = 1,
                AuthorName = isBlueprint ? "ArchitectB" : string.Empty
            });
        }

        ushort colonistKind = snap.InternDef("Colonist", lookup);
        ushort humanRace = snap.InternDef("Human", lookup);
        ushort rifleDef = snap.InternDef("Gun_AssaultRifle", lookup);
        for (int i = 0; i < 25; i++)
        {
            snap.Pawns.Add(new CompactPawnLook
            {
                ThingId = 100 + i,
                KindDefIdx = colonistKind,
                RaceDefIdx = humanRace,
                DisplayName = $"Colonist_{i:00}",
                Gender = (byte)((i % 2) + 1),
                FactionTag = 1,
                WeaponDefIdx = rifleDef
            });
            snap.PawnStates.Add(new CompactPawnDelta
            {
                ThingId = 100 + i,
                X = 110f + i,
                Z = 115f,
                HealthPercent = 100,
                Flags = 0x01
            });
        }

        ushort planDef = snap.InternDef("Plan", lookup);
        for (int i = 0; i < 150; i++)
        {
            snap.Designations.Add(new CompactDesignationRecord
            {
                DesignationDefIdx = planDef,
                CellX = (ushort)(160 + (i % 30)),
                CellZ = (ushort)(100 + (i / 30)),
                AuthorName = "ArchitectB"
            });
        }

        byte[] encoded = snap.Encode();
        var chunks = MapSnapshotData.SplitIntoChunks(snap.SettlementKey, "viewer_1", 1, encoded);
        int totalWireBytes = chunks.Sum(c => FrameCodec.Encode(c).WireBytes);

        // Entire 250x250 map + 2000 buildings/blueprints + 25 pawns + 150 plan cells compresses under 35 KB!
        Assert.True(totalWireBytes < 35 * 1024, $"Expected full 250x250 snapshot < 35 KB on wire, got {totalWireBytes:N0} B (raw {encoded.Length:N0} B)");

        MapSnapshotData decoded = MapSnapshotData.Decode(encoded);
        Assert.Equal(250, decoded.SizeX);
        Assert.Equal(250, decoded.SizeZ);
        Assert.Equal(cells, decoded.TerrainGrid.Length);
        Assert.Equal(2000, decoded.Things.Count);
        Assert.Equal(25, decoded.Pawns.Count);
        Assert.Equal(150, decoded.Designations.Count);
        Assert.Equal("ArchitectB", decoded.Things[0].AuthorName);
        Assert.Equal("RoofConstructed", decoded.ResolveDef(decoded.RoofGrid[100 * size + 100]));
    }

    [Fact]
    public async Task CoopWorkflow_ApprovalSnapshotRelayAntiSpoofRpcAndAutoStopOnZeroViewers()
    {
        var cfg = new ServerConfig
        {
            ServerName = "M1 Coop Test Server",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var host = new RimSphereClientTransport();
        using var guest = new RimSphereClientTransport();

        WelcomePacket? hostWelcome = null;
        WelcomePacket? guestWelcome = null;
        CoopJoinRequestPacket? hostGotJoinReq = null;
        CoopJoinDecisionPacket? guestGotDecision = null;
        var hostStreamStates = new List<ReplicaStreamStatePacket>();
        ReplicaSnapshotChunkPacket? guestGotChunk = null;
        var guestFrames = new List<ReplicaDeltaBatchPacket>();
        RemoteCommandPacket? hostGotBuildCmd = null;
        var hostMutations = new List<RemoteLogisticsMutatePacket>();
        var guestReplies = new List<RemoteReplyPacket>();

        void Drain()
        {
            host.DrainEvents(ev =>
            {
                if (ev.Kind != ClientTransportEventKind.Packet) return;
                switch (ev.PacketData)
                {
                    case WelcomePacket w: hostWelcome = w; break;
                    case CoopJoinRequestPacket r: hostGotJoinReq = r; break;
                    case ReplicaStreamStatePacket st: hostStreamStates.Add(st); break;
                    case RemoteCommandPacket rc: hostGotBuildCmd = rc; break;
                    case RemoteLogisticsMutatePacket edit: hostMutations.Add(edit); break;
                }
            });
            guest.DrainEvents(ev =>
            {
                if (ev.Kind != ClientTransportEventKind.Packet) return;
                switch (ev.PacketData)
                {
                    case WelcomePacket w: guestWelcome = w; break;
                    case CoopJoinDecisionPacket d: guestGotDecision = d; break;
                    case ReplicaSnapshotChunkPacket ch: guestGotChunk = ch; break;
                    case ReplicaDeltaBatchPacket frame: guestFrames.Add(frame); break;
                    case RemoteReplyPacket rr: guestReplies.Add(rr); break;
                }
            });
        }

        host.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "ColonyHost" });
        guest.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "CoopGuest", RequestedMode = PlayMode.PureCoop });

        await WaitUntilAsync(() => { Drain(); return hostWelcome != null && guestWelcome != null; }, 4000);
        Assert.NotNull(hostWelcome);
        Assert.NotNull(guestWelcome);

        host.Send(new SettlementRegisterPacket { SettlementKey = "stl_coop_home", SettlementName = "Home", TileId = 777, CoopOpen = true });
        await Task.Delay(120);

        // 1. Unauthorized command BEFORE approval must be rejected by server!
        guest.Send(new RemoteCommandPacket
        {
            RequestId = "unauth_1",
            SettlementKey = "stl_coop_home",
            Kind = RemoteCommandKind.DesignateBuild,
            DefName = "Wall"
        });
        await WaitUntilAsync(() => { Drain(); return guestReplies.Any(r => r.RequestId == "unauth_1"); }, 3000);
        Assert.False(guestReplies.First(r => r.RequestId == "unauth_1").Success);
        Assert.Null(hostGotBuildCmd);

        // 2. Guest sends Co-op Join Request -> Host approves -> Server tells Host to stream snapshot!
        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "stl_coop_home", Message = "Let's build together!" });
        await WaitUntilAsync(() => { Drain(); return hostGotJoinReq != null; }, 3000);
        Assert.Equal(guestWelcome!.AssignedPlayerId, hostGotJoinReq!.RequesterPlayerId);

        host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "stl_coop_home",
            RequesterPlayerId = hostGotJoinReq.RequesterPlayerId,
            Approved = true,
            GrantedPermissions = ColonyPermissionFlags.DefaultCoopMember
        });

        await WaitUntilAsync(() => { Drain(); return guestGotDecision != null && hostStreamStates.Any(s => s.ShouldStream && s.RequestSnapshot); }, 3000);
        Assert.True(guestGotDecision!.Approved);

        // 3. Host sends snapshot chunk -> Server routes it directly to Guest.
        var startState = hostStreamStates.First(s => s.ShouldStream);
        host.Send(new ReplicaSnapshotChunkPacket
        {
            SettlementKey = "stl_coop_home",
            TargetViewerId = startState.TargetViewerId,
            SnapshotId = 1,
            ChunkIndex = 0,
            TotalChunks = 1,
            ChunkBytes = new byte[] { 10, 20, 30, 40 }
        });
        await WaitUntilAsync(() => { Drain(); return guestGotChunk != null; }, 3000);
        Assert.Equal(4, guestGotChunk!.ChunkBytes.Length);

        // Pause / resume must reach a guest even if there was no movement at the pause.
        foreach (var (seq, speed, ticks, x) in new[] { (1, 1, 960000, 18.5f), (2, 0, 960000, 18.5f), (3, 2, 960018, 19.5f) })
        {
            var frame = new ReplicaDeltaBatchPacket
            {
                SettlementKey = startState.SettlementKey,
                Sequence = (uint)seq,
                HostTimeSpeed = (byte)speed,
                HostTicksGame = ticks,
                HasEnvSync = speed == 0
            };
            if (speed != 0)
                frame.PawnDeltas.Add(new CompactPawnDelta { ThingId = 42, X = x, Z = 10.5f });
            else
            {
                frame.ColonyStatus = new() { Plans = new(), WorkSchedule = new(), Research = new() };
                frame.ColonyStatus.Plans.Groups.Add(new("P2", "Blue", "冷库", false, [1, 2, 3]));
                frame.ColonyStatus.WorkSchedule.WorkDefs.Add("Mining");
                frame.ColonyStatus.Research.Projects.Add(new("Electricity", 50, 0, ReplicaResearchFlags.Current));
                frame.WorkProgress = [ReplicaWorkProgressDto.Create(15, 16, 0.7f, false)];
            }
            host.Send(frame);
        }
        await WaitUntilAsync(() => { Drain(); return guestFrames.Count == 3; }, 3000);
        Assert.Equal(new byte?[] { 1, 0, 2 }, guestFrames.Select(f => f.HostTimeSpeed));
        Assert.Equal(new[] { 960000, 960000, 960018 }, guestFrames.Select(f => f.HostTicksGame));
        Assert.Empty(guestFrames[1].PawnDeltas);
        Assert.Single(guestFrames[1].WorkProgress!);
        var paused = guestFrames[1].ColonyStatus!;
        Assert.Equal("冷库", Assert.Single(paused.Plans!.Groups).Label);
        Assert.Equal("Mining", Assert.Single(paused.WorkSchedule!.WorkDefs));
        Assert.Equal("Electricity", Assert.Single(paused.Research!.Projects).DefName);
        Assert.Equal(new[] { 18.5f, 19.5f }, guestFrames.SelectMany(f => f.PawnDeltas).Select(p => p.X));

        // 4. Approved Guest sends DesignateBuild with SPOOFED SenderPlayerId -> Server overwrites with authentic ID!
        guest.Send(new RemoteCommandPacket
        {
            RequestId = "build_1",
            SettlementKey = "stl_coop_home",
            SenderPlayerId = "spoofed_admin_id",
            Kind = RemoteCommandKind.DesignateBuild,
            DefName = "Wall",
            StuffDefName = "BlocksGranite",
            PackedCells = new List<int> { RemoteCommandPacket.PackCell(50, 60) }
        });
        await WaitUntilAsync(() => { Drain(); return hostGotBuildCmd != null; }, 3000);
        Assert.Equal(guestWelcome.AssignedPlayerId, hostGotBuildCmd!.SenderPlayerId);
        Assert.Equal("CoopGuest", hostGotBuildCmd.SenderName);

        // 5. Host returns projected Mod Gizmo reply -> Guest receives it cleanly.
        host.Send(new RemoteReplyPacket
        {
            RequestId = "gizmo_1",
            SettlementKey = "stl_coop_home",
            TargetPlayerId = hostGotBuildCmd.SenderPlayerId,
            Success = true,
            Gizmos = new List<RemoteGizmoDescriptor>
            {
                new() { GizmoKey = "ability:VPE_Fireball", Label = "Fireball", IconPath = "UI/Abilities/Fireball", TargetMode = GizmoTargetMode.TargetCell }
            }
        });
        await WaitUntilAsync(() => { Drain(); return guestReplies.Any(r => r.RequestId == "gizmo_1"); }, 3000);
        var gizmoReply = guestReplies.First(r => r.RequestId == "gizmo_1");
        Assert.Single(gizmoReply.Gizmos);
        Assert.Equal("ability:VPE_Fireball", gizmoReply.Gizmos[0].GizmoKey);

        foreach (var kind in new[] { RemoteCommandKind.RefreshColonyPanels, RemoteCommandKind.SetResearchProject })
        {
            guest.Send(new RemoteCommandPacket { SettlementKey = startState.SettlementKey, Kind = kind,
                RequestId = "edit_" + kind, DefName = "Electricity", BoolFlag = true });
            await WaitUntilAsync(() => { Drain(); return hostGotBuildCmd?.Kind == kind; }, 3000);
            Assert.Equal(guestWelcome.AssignedPlayerId, hostGotBuildCmd!.SenderPlayerId);
        }
        foreach (var action in new[] { ReplicaWorkSchedule.ChangeHours, ReplicaWorkSchedule.ChangePriority })
            guest.Send(new RemoteLogisticsMutatePacket { SettlementKey = startState.SettlementKey,
                Kind = LogisticsKind.WorkPriorities, Action = action, PawnId = 42, IntValue = 3 });
        await WaitUntilAsync(() => { Drain(); return hostMutations.Count == 2; }, 3000);
        Assert.All(hostMutations, mutation => Assert.Equal(guestWelcome.AssignedPlayerId, mutation.SenderPlayerId));

        // 6. Guest closes replica -> Server notifies Host to stop streaming (0 idle bandwidth!).
        guest.Send(new ReplicaUnsubscribePacket { TargetSettlementKey = "stl_coop_home" });
        await WaitUntilAsync(() => { Drain(); return hostStreamStates.Any(s => !s.ShouldStream && s.ViewerCount == 0); }, 3000);
        Assert.Contains(hostStreamStates, s => !s.ShouldStream && s.ViewerCount == 0);
        guest.Send(new RemoteCommandPacket { SettlementKey = startState.SettlementKey,
            Kind = RemoteCommandKind.SetResearchProject, RequestId = "stale_research" });
        await WaitUntilAsync(() => { Drain(); return guestReplies.Any(r => r.RequestId == "stale_research"); }, 3000);
        Assert.False(guestReplies.Single(r => r.RequestId == "stale_research").Success);
    }

    [Fact]
    public async Task ReplicaEnvSync_SnapshotDeltaAndFogFilter_RoundTripTimeLocationWeatherTemp()
    {
        var snap = new MapSnapshotData
        {
            SettlementKey = "stl_env",
            SettlementName = "EnvTest",
            SizeX = 2,
            SizeZ = 2,
            HostSimTime = 123.5f,
            DayPercent = 0.25f,
            SunGlow = 0.8f,
            HostTicksGame = 960000,
            HostTimeSpeed = 2,
            HostGameStartAbsTick = 300000,
            HostTileLong = 114.25f,
            HostTileLat = 32.75f,
            HostOutdoorTemp = 26.5f,
            HostWeatherDefName = "Rain",
            TerrainGrid = new ushort[4],
            RoofGrid = new ushort[4],
            FogGrid = new byte[4]
        };

        MapSnapshotData decodedSnap = MapSnapshotData.Decode(snap.Encode());
        Assert.Equal(960000, decodedSnap.HostTicksGame);
        Assert.Equal((byte)2, decodedSnap.HostTimeSpeed);
        Assert.Throws<InvalidDataException>(() => MapSnapshotData.Decode(snap.Encode().AsSpan()[..^1]));
        Assert.Equal(300000, decodedSnap.HostGameStartAbsTick);
        Assert.Equal(114.25f, decodedSnap.HostTileLong);
        Assert.Equal(32.75f, decodedSnap.HostTileLat);
        Assert.Equal(26.5f, decodedSnap.HostOutdoorTemp);
        Assert.Equal("Rain", decodedSnap.HostWeatherDefName);

        MapSnapshotData clippedSnap = FogOfWarFilter.ClipSnapshotForAttacker(
            snap, new HashSet<int>(), Array.Empty<FogOfWarFilter.ObserverPos>());
        Assert.Equal(960000, clippedSnap.HostTicksGame);
        Assert.Equal((byte)2, clippedSnap.HostTimeSpeed);
        Assert.Equal(300000, clippedSnap.HostGameStartAbsTick);
        Assert.Equal(114.25f, clippedSnap.HostTileLong);
        Assert.Equal(32.75f, clippedSnap.HostTileLat);
        Assert.Equal(26.5f, clippedSnap.HostOutdoorTemp);
        Assert.Equal("Rain", clippedSnap.HostWeatherDefName);

        var envDelta = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "stl_env",
            Sequence = 42,
            HostSimTime = 200f,
            HasEnvSync = true,
            HostTicksGame = 961200,
            HostTimeSpeed = 0,
            HostGameStartAbsTick = 300000,
            HostOutdoorTemp = 24.0f,
            HostWeatherDefName = "Fog"
        };

        EncodedFrame encodedDelta = FrameCodec.Encode(envDelta);
        using var msDelta = new MemoryStream(encodedDelta.Buffer);
        var decodedFrame = await FrameCodec.ReadPacketAsync(msDelta, CancellationToken.None);
        Assert.NotNull(decodedFrame);
        var decodedDelta = Assert.IsType<ReplicaDeltaBatchPacket>(decodedFrame.Value.Packet);
        Assert.True(decodedDelta.HasEnvSync);
        Assert.Equal(961200, decodedDelta.HostTicksGame);
        Assert.Equal((byte)0, decodedDelta.HostTimeSpeed);
        Assert.Equal(300000, decodedDelta.HostGameStartAbsTick);
        Assert.Equal(24.0f, decodedDelta.HostOutdoorTemp);
        Assert.Equal("Fog", decodedDelta.HostWeatherDefName);

        var clippedDelta = FogOfWarFilter.ClipDeltaBatch(
            envDelta, new HashSet<int>(), Array.Empty<FogOfWarFilter.ObserverPos>());
        Assert.True(clippedDelta.HasEnvSync);
        Assert.Equal(961200, clippedDelta.HostTicksGame);
        Assert.Equal((byte)0, clippedDelta.HostTimeSpeed);
        Assert.Equal(300000, clippedDelta.HostGameStartAbsTick);
        Assert.Equal(24.0f, clippedDelta.HostOutdoorTemp);
        Assert.Equal("Fog", clippedDelta.HostWeatherDefName);

        var noEnvDelta = new ReplicaDeltaBatchPacket { SettlementKey = "stl_env", Sequence = 43, HasEnvSync = false };
        EncodedFrame encodedNoEnv = FrameCodec.Encode(noEnvDelta);
        using var msNoEnv = new MemoryStream(encodedNoEnv.Buffer);
        var decodedNoEnvFrame = await FrameCodec.ReadPacketAsync(msNoEnv, CancellationToken.None);
        Assert.NotNull(decodedNoEnvFrame);
        var decodedNoEnv = Assert.IsType<ReplicaDeltaBatchPacket>(decodedNoEnvFrame.Value.Packet);
        Assert.False(decodedNoEnv.HasEnvSync);
        Assert.Null(decodedNoEnv.HostTimeSpeed);
        Assert.Equal(0, decodedNoEnv.HostTicksGame);
        Assert.Equal(string.Empty, decodedNoEnv.HostWeatherDefName);
    }

    [Fact]
    public async Task ReplicaAppearanceAndRightPanelSync_RoundTripAndFogStripping()
    {
        var snap = new MapSnapshotData
        {
            SettlementKey = "stl_rp",
            SettlementName = "AppearanceTest",
            SizeX = 4,
            SizeZ = 4,
            TerrainGrid = new ushort[16],
            RoofGrid = new ushort[16],
            FogGrid = new byte[16],
            ColonistScribeThingIds = new List<int> { 101, 102 },
            ColonistScribeBlob = new byte[] { 1, 2, 3, 4, 5 },
            HostAlerts = new List<RemoteAlertDto>
            {
                new() { Label = "崩溃风险 (低)", Priority = 1, Explanation = "心情较低" }
            },
            HostLetters = new List<RemoteLetterDto>
            {
                new() { Id = 77, Label = "侮辱纵乐：浪淘沙", DefName = "NegativeEvent", Text = "详情" }
            },
            Pawns = new List<CompactPawnLook>
            {
                new()
                {
                    ThingId = 101,
                    DisplayName = "白勺",
                    FactionTag = 1,
                    DisplayOrder = 3,
                    HairDefIdx = 12,
                    HeadTypeDefIdx = 5,
                    BodyTypeDefIdx = 2,
                    HairColorRgba = 0x336699FFu,
                    SkinColorRgba = 0xF0D0B0FFu,
                    XenotypeDefIdx = 7,
                    MoodPercent = 64
                }
            },
            PawnStates = new List<CompactPawnDelta>
            {
                new() { ThingId = 101, X = 2f, Z = 2f, HealthPercent = 95, MoodPercent = 64 }
            }
        };

        MapSnapshotData decodedSnap = MapSnapshotData.Decode(snap.Encode());
        Assert.Equal(new[] { 101, 102 }, decodedSnap.ColonistScribeThingIds);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, decodedSnap.ColonistScribeBlob);
        Assert.Single(decodedSnap.HostAlerts);
        Assert.Equal(1, decodedSnap.HostAlerts[0].Priority);
        Assert.Single(decodedSnap.HostLetters);
        Assert.Equal(77, decodedSnap.HostLetters[0].Id);
        Assert.Equal(3, decodedSnap.Pawns[0].DisplayOrder);
        Assert.Equal((ushort)12, decodedSnap.Pawns[0].HairDefIdx);
        Assert.Equal(0x336699FFu, decodedSnap.Pawns[0].HairColorRgba);
        Assert.Equal((ushort)7, decodedSnap.Pawns[0].XenotypeDefIdx);
        Assert.Equal((byte)64, decodedSnap.Pawns[0].MoodPercent);
        Assert.Equal((byte)64, decodedSnap.PawnStates[0].MoodPercent);

        // Fog-of-war clipping MUST physically strip defender alerts, letters & colonist Scribe blob!
        MapSnapshotData clippedSnap = FogOfWarFilter.ClipSnapshotForAttacker(
            snap, new HashSet<int>(), Array.Empty<FogOfWarFilter.ObserverPos>());
        Assert.Empty(clippedSnap.ColonistScribeThingIds);
        Assert.Empty(clippedSnap.ColonistScribeBlob);
        Assert.Empty(clippedSnap.HostAlerts);
        Assert.Empty(clippedSnap.HostLetters);

        var delta = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "stl_rp",
            Sequence = 10,
            HasRightPanelSync = true,
            HostAlerts = new List<RemoteAlertDto> { new() { Label = "工作台无清单", Priority = 0, Explanation = "无" } },
            HostLetters = new List<RemoteLetterDto> { new() { Id = 88, Label = "袭击", DefName = "ThreatBig", Text = "敌袭" } },
            PawnDeltas = new List<CompactPawnDelta> { new() { ThingId = 101, X = 2f, Z = 3f, HealthPercent = 90, MoodPercent = 42 } }
        };

        EncodedFrame encoded = FrameCodec.Encode(delta);
        using var ms = new MemoryStream(encoded.Buffer);
        var frame = await FrameCodec.ReadPacketAsync(ms, CancellationToken.None);
        Assert.NotNull(frame);
        var decodedDelta = Assert.IsType<ReplicaDeltaBatchPacket>(frame.Value.Packet);
        Assert.True(decodedDelta.HasRightPanelSync);
        Assert.Single(decodedDelta.HostAlerts);
        Assert.Single(decodedDelta.HostLetters);
        Assert.Equal((byte)42, decodedDelta.PawnDeltas[0].MoodPercent);

        var clippedDelta = FogOfWarFilter.ClipDeltaBatch(
            delta, new HashSet<int>(), Array.Empty<FogOfWarFilter.ObserverPos>());
        Assert.False(clippedDelta.HasRightPanelSync);
        Assert.Empty(clippedDelta.HostAlerts);
        Assert.Empty(clippedDelta.HostLetters);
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
