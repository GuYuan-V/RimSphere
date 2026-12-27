using System.Net.Sockets;
using System.Text.Json;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round32CombatShuttleModBanTests
{
    [Fact]
    public void OffMapBoardedGroupRoundTripsWithPositiveIdAndEmptyShuttleDef()
    {
        var packet = new TravelStatePacket
        {
            SettlementKey = "stl_home",
            DefTable = ["", "Colonist", "Human"],
            Groups =
            [
                new TravelGroupDto
                {
                    Kind = TravelKind.Boarded,
                    Id = 1_000_000_007,
                    Version = 12345,
                    Label = "逆重飞船着陆点",
                    Inspect = "位于另一张地图「逆重飞船着陆点」",
                    TileId = 124135,
                    LayerId = 0,
                    ShuttleDef = "",
                    Locked = true,
                    Pawns =
                    [
                        new CompactPawnLook
                        {
                            ThingId = 501,
                            DisplayName = "安菲萨",
                            FactionTag = 1,
                            KindDefIdx = 1,
                            RaceDefIdx = 2
                        }
                    ]
                }
            ]
        };

        var decoded = Assert.IsType<TravelStatePacket>(
            PacketRegistry.DeserializePayload(packet.Type, PacketRegistry.SerializePayload(packet)));
        var g = Assert.Single(decoded.Groups);
        Assert.Equal(TravelKind.Boarded, g.Kind);
        Assert.Equal(1_000_000_007, g.Id);
        Assert.Equal("", g.ShuttleDef);
        Assert.True(g.Locked);
        Assert.Equal("安菲萨", Assert.Single(g.Pawns).DisplayName);
    }

    [Theory]
    [InlineData("LaunchFromMap", "Boarded", "", true)]
    [InlineData("LaunchFromMap", "Boarded", "AttackEdge", true)]
    [InlineData("LaunchFromMap", "Boarded", "AttackCenter", true)]
    [InlineData("LaunchFromMap", "Boarded", "VisitSettlement", true)]
    [InlineData("LaunchFromMap", "Boarded", "TradeSettlement", true)]
    [InlineData("LaunchFromMap", "Boarded", "SiteEdge", true)]
    [InlineData("LaunchFromMap", "Boarded", "SiteCenter", true)]
    [InlineData("LaunchFromMap", "Boarded", "VisitSpace", true)]
    [InlineData("LaunchFromCaravan", "Caravan", "AttackCenter", true)]
    [InlineData("LaunchFromCaravan", "Caravan", "InvalidMode", false)]
    [InlineData("Move", "Caravan", "AttackEdge", false)]
    public void TravelValidOrderAcceptsOnlyApprovedArrivalModes(string label, string kind, string mode, bool expected)
    {
        var cmd = new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditTravel,
            RequestId = "req_1",
            SettlementKey = "stl_1",
            DefName = kind,
            StuffDefName = mode,
            Label = label,
            ClickedThingIds = [42],
            IntValue = 500,
            PackedCells = [0, 10, -1, 100, 0]
        };
        var decoded = Assert.IsType<RemoteCommandPacket>(
            PacketRegistry.DeserializePayload(cmd.Type, PacketRegistry.SerializePayload(cmd)));
        Assert.Equal(expected, TravelStatePacket.ValidOrder(decoded));
    }

    [Fact]
    public void CueBudgetIsolatesSoundFromCombatEffectsAndAcceptsAimCues()
    {
        var gate = new ReplicaCueBudget();
        for (int i = 0; i < ReplicaCueBudget.PerWindow; i++)
        {
            Assert.True(gate.Accept(new MapDeltaEvent
            {
                Kind = MapDeltaEventKind.SoundCue,
                DefName = "Shot_Rifle",
                CellX = (ushort)i,
                CellZ = 1,
                IntValue = 100
            }, 1000, 100));
        }

        // Sound window is full, yet combat aim/fire effects must still pass through.
        Assert.False(gate.Accept(new MapDeltaEvent
        {
            Kind = MapDeltaEventKind.SoundCue,
            DefName = "Shot_Rifle",
            CellX = 99,
            CellZ = 1,
            IntValue = 100
        }, 1000, 100));

        var aim = new MapDeltaEvent
        {
            Kind = MapDeltaEventKind.PawnEffect,
            Flags = (byte)ReplicaCue.Aim,
            ThingId = 55,
            CellX = 20,
            CellZ = 30,
            Rotation = 64,
            Label = "45",
            IntValue = 100
        };
        Assert.True(gate.Accept(aim, 1000, 220));
        Assert.False(gate.Accept(aim, 1010, 220)); // deduplicated inside 45ms

        var stopAim = new MapDeltaEvent
        {
            Kind = MapDeltaEventKind.PawnEffect,
            Flags = (byte)ReplicaCue.StopAim,
            ThingId = 55,
            CellX = 10,
            CellZ = 10,
            IntValue = 100
        };
        Assert.True(gate.Accept(stopAim, 1000, 220));
    }

    [Fact]
    public void ModPolicyBlocksBannedModsEvenWithoutRequiredModsAndRespectsAdminExemption()
    {
        var policy = new ModPolicyConfig { ExemptAdminsFromBlockedMods = true };
        policy.BlockedModIds.Add("palpha.godhands");

        var clientMods = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Name = "Core", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "Palpha.godhands", Name = "神之手", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
            new() { PackageId = "rimsphere.multiplayer", Name = "RimSphere", Category = ModCategory.ClientOptional, LoadOrderIndex = 2 }
        };

        var playerReport = ModPolicyEvaluator.Evaluate([], clientMods, policy, isAdmin: false);
        Assert.False(playerReport.IsCompatible);
        Assert.Single(playerReport.BlockedMods);
        Assert.Contains("godhands", playerReport.Summary, StringComparison.OrdinalIgnoreCase);

        var adminReport = ModPolicyEvaluator.Evaluate([], clientMods, policy, isAdmin: true);
        Assert.True(adminReport.IsCompatible);
        Assert.Empty(adminReport.BlockedMods);

        policy.ExemptAdminsFromBlockedMods = false;
        var strictAdminReport = ModPolicyEvaluator.Evaluate([], clientMods, policy, isAdmin: true);
        Assert.False(strictAdminReport.IsCompatible);

        var aligned = ModPolicyEvaluator.BuildAlignedModList([], clientMods, policy);
        Assert.DoesNotContain("palpha.godhands", aligned);
        Assert.Contains("rimsphere.multiplayer", aligned);
    }

    [Fact]
    public void RejectPacketRoundTripsOptionalBlockedModIds()
    {
        var pkt = new RejectPacket
        {
            Reason = RejectReason.ModMismatch,
            Detail = "banned mod",
            BlockedModIds = ["palpha.godhands", "void.charactereditor"]
        };
        var decoded = Assert.IsType<RejectPacket>(
            PacketRegistry.DeserializePayload(pkt.Type, PacketRegistry.SerializePayload(pkt)));
        Assert.Equal(2, decoded.BlockedModIds.Count);
        Assert.Contains("palpha.godhands", decoded.BlockedModIds);
    }

    [Fact]
    public async Task LiveServerConfigCommandsUpdateFileBroadcastDevModeAndKickBannedModUsers()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rimsphere_r32_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "server.json");
        try
        {
            var cfg = ServerConfig.LoadOrCreate(cfgPath);
            cfg.BindAddress = "127.0.0.1";
            cfg.Port = 0;
            cfg.DatabasePath = ":memory:";
            cfg.EnableLanDiscovery = false;
            cfg.EnableMotionPreview = false;
            cfg.BlockDevMode = false;
            cfg.AdminPlayerIds.Add("steam_76561198000000001");
            cfg.Save(cfgPath);

            await using var server = new RimSphereServerHost(cfg, _ => { });
            server.Start();

            using var adminTcp = new TcpClient("127.0.0.1", server.BoundPort);
            await using var adminConn = new RimSphereConnection(adminTcp);
            adminConn.TryEnqueue(new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = "steam_76561198000000001",
                DisplayName = "AdminHost",
                ActiveMods = [new ModDescriptor { PackageId = "palpha.godhands", Name = "神之手", Category = ModCategory.CoreContent }]
            });
            var adminWelcome = await WaitFor<WelcomePacket>(adminConn);
            Assert.Equal(PlayerRole.SuperAdmin, adminWelcome.Role);

            using var userTcp = new TcpClient("127.0.0.1", server.BoundPort);
            await using var userConn = new RimSphereConnection(userTcp);
            userConn.TryEnqueue(new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = "steam_76561198000000002",
                DisplayName = "NormalUser",
                ActiveMods = [new ModDescriptor { PackageId = "palpha.godhands", Name = "神之手", Category = ModCategory.CoreContent }]
            });
            await WaitFor<WelcomePacket>(userConn);

            // Normal user denied /config get.
            userConn.TryEnqueue(new AdminCommandPacket { RequestId = "u1", CommandLine = "/config get" });
            var denied = await WaitFor<AdminResponsePacket>(userConn, r => r.RequestId == "u1");
            Assert.False(denied.Ok);

            // Admin loads config via /config get.
            adminConn.TryEnqueue(new AdminCommandPacket { RequestId = "a1", CommandLine = "/config get" });
            var getResp = await WaitFor<AdminResponsePacket>(adminConn, r => r.RequestId == "a1");
            Assert.True(getResp.Ok);
            var dto = JsonSerializer.Deserialize<ServerLiveConfigDto>(getResp.Output, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            dto.BlockDevMode = true;
            dto.BlockedModIds.Add("palpha.godhands");
            dto.ExemptAdminsFromBlockedMods = true;

            // Admin applies live update. DEVMODE_POLICY is broadcast before AdminResponsePacket returns.
            adminConn.TryEnqueue(new AdminCommandPacket
            {
                RequestId = "a2",
                CommandLine = "/config set " + JsonSerializer.Serialize(dto)
            });
            var devNotice = await WaitFor<ServerNoticePacket>(adminConn, n => n.Code == "DEVMODE_POLICY");
            Assert.Equal("1", devNotice.Message);
            var setResp = await WaitFor<AdminResponsePacket>(adminConn, r => r.RequestId == "a2");
            Assert.True(setResp.Ok);
            Assert.Contains("已断开 1 名", setResp.Output);

            var kickNotice = await WaitFor<ServerNoticePacket>(userConn, n => n.Code == "MOD_BLOCKED");
            Assert.True(kickNotice.IsWarning);

            // Verify server.json persisted.
            var reloaded = ServerConfig.LoadOrCreate(cfgPath);
            Assert.True(reloaded.BlockDevMode);
            Assert.Contains("palpha.godhands", reloaded.ModPolicy.BlockedModIds);

            // New connection with banned mod is rejected immediately.
            using var blockedTcp = new TcpClient("127.0.0.1", server.BoundPort);
            await using var blockedConn = new RimSphereConnection(blockedTcp);
            blockedConn.TryEnqueue(new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = "steam_76561198000000003",
                DisplayName = "BlockedPlayer",
                ActiveMods = [new ModDescriptor { PackageId = "palpha.godhands", Name = "神之手", Category = ModCategory.CoreContent }]
            });
            var reject = await WaitFor<RejectPacket>(blockedConn);
            Assert.Equal(RejectReason.ModMismatch, reject.Reason);
            Assert.Contains("palpha.godhands", reject.BlockedModIds);

            // Admin CLI /modban remove & /devmode off work cleanly.
            adminConn.TryEnqueue(new AdminCommandPacket { RequestId = "a3", CommandLine = "/modban remove palpha.godhands" });
            Assert.True((await WaitFor<AdminResponsePacket>(adminConn, r => r.RequestId == "a3")).Ok);
            adminConn.TryEnqueue(new AdminCommandPacket { RequestId = "a4", CommandLine = "/devmode off" });
            Assert.True((await WaitFor<AdminResponsePacket>(adminConn, r => r.RequestId == "a4")).Ok);
            Assert.True(cfg.BlockDevMode); // "off" means turn OFF player devmode (block=true)
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task<T> WaitFor<T>(RimSphereConnection conn, Func<T, bool>? pred = null) where T : class, IPacket
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var pkt = await conn.ReadNextPacketAsync(cts.Token);
            if (pkt is T match && (pred == null || pred(match))) return match;
        }
        throw new TimeoutException($"Timed out waiting for {typeof(T).Name}");
    }
}
