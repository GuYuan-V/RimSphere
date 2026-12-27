using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public sealed class Round43GranularPermissionsAndModScopeTests
{
    private const string Home = "stl_round43";

    private sealed class Peer : IDisposable
    {
        public readonly RimSphereClientTransport Client = new();
        public readonly List<IPacket> Inbox = new();
        public string Id = "";

        public Peer(int port, string name, string? playerId = null, IEnumerable<ModDescriptor>? mods = null, bool isIndependent = false)
        {
            var hello = new HelloPacket
            {
                GameVersion = "1.7.5041",
                DisplayName = name,
                PlayerId = playerId ?? "",
                SupportsRoomInfo = true,
                RequestedMode = isIndependent ? PlayMode.Independent : PlayMode.PureCoop
            };
            if (mods != null) hello.ActiveMods.AddRange(mods);
            Client.Connect("127.0.0.1", port, hello);
        }

        public void Drain() => Client.DrainEvents(e => { if (e.PacketData != null) Inbox.Add(e.PacketData); });

        public async Task<T> Wait<T>(Func<T, bool>? pred = null, int timeoutMs = 4000) where T : class, IPacket
        {
            long until = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < until)
            {
                Drain();
                var hit = Inbox.OfType<T>().FirstOrDefault(p => pred == null || pred(p));
                if (hit != null)
                {
                    if (hit is WelcomePacket w) Id = w.AssignedPlayerId;
                    return hit;
                }
                await Task.Delay(10);
            }
            throw new TimeoutException($"Timed out waiting for {typeof(T).Name}");
        }

        public void Send(IPacket p) => Client.Send(p);
        public void Dispose() => Client.Dispose();
    }

    private static async Task JoinAsync(Peer host, Peer guest, Rights perms)
    {
        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = Home, RequesterPlayerId = guest.Id, RequesterName = "G" });
        await host.Wait<CoopJoinRequestPacket>(r => r.RequesterPlayerId == guest.Id);
        host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = Home,
            RequesterPlayerId = guest.Id,
            Approved = true,
            GrantedPermissions = perms
        });
        await guest.Wait<CoopJoinDecisionPacket>(d => d.Approved && d.TargetSettlementKey == Home);
        await host.Wait<PermissionUpdatePacket>(u => u.TargetPlayerId == guest.Id);
    }

    private static async Task GrantAsync(Peer host, Peer guest, Rights perms)
    {
        host.Send(new PermissionUpdatePacket
        {
            SettlementKey = Home,
            TargetPlayerId = guest.Id,
            Permissions = perms
        });
        await guest.Wait<PermissionUpdatePacket>(u => u.TargetPlayerId == guest.Id && u.Permissions == ((perms & Rights.AllGrantableWithoutDev) | Rights.View));
    }

    private static async Task<bool> CheckCmdAsync(Peer host, Peer guest, RemoteCommandPacket cmd)
    {
        cmd.RequestId = "r43_" + Guid.NewGuid().ToString("N")[..10];
        cmd.SettlementKey = Home;
        guest.Send(cmd);
        long until = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < until)
        {
            host.Drain();
            guest.Drain();
            if (host.Inbox.OfType<RemoteCommandPacket>().Any(c => c.RequestId == cmd.RequestId))
                return true;
            var reply = guest.Inbox.OfType<RemoteReplyPacket>().FirstOrDefault(r => r.RequestId == cmd.RequestId);
            if (reply != null)
                return reply.Success;
            await Task.Delay(10);
        }
        throw new TimeoutException($"Timed out checking command {cmd.Kind}/{cmd.Label}");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CoopJoinDecision_RoundTrips_GranularFlags_WithAndWithoutHostWorld(bool withWorld, bool withGranular)
    {
        var perms = withGranular
            ? Rights.View | Rights.AcceptQuests | Rights.UseShuttle | Rights.ManageResearch | Rights.Granular
            : Rights.View | Rights.ControlHostPawns;
        var pkt = new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "home",
            RequesterPlayerId = "p1",
            Approved = true,
            GrantedPermissions = perms,
            Reason = "ok",
            HostWorld = withWorld ? new WorldParamsDto
            {
                WorldName = "TestWorld",
                SeedString = "seed-43",
                PlanetCoverage = 0.3f,
                FactionDefs = ["Outlander"],
                ActiveDlcIds = ["ludeon.rimworld"]
            } : null
        };
        var bytes = PacketRegistry.SerializePayload(pkt);
        var read = Assert.IsType<CoopJoinDecisionPacket>(PacketRegistry.DeserializePayload(pkt.Type, bytes));
        Assert.Equal(perms, read.GrantedPermissions);
        if (withWorld) Assert.Equal("seed-43", read.HostWorld?.SeedString);
        else Assert.Null(read.HostWorld);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PermissionUpdate_RoundTrips_GranularFlags_AndRevoke(bool revoke, bool withGranular)
    {
        var perms = withGranular
            ? Rights.View | Rights.CancelQuests | Rights.ShuttleHostileAttack | Rights.ManageBillsAndForbid | Rights.Granular
            : Rights.View | Rights.BuildAndPlan;
        var pkt = new PermissionUpdatePacket
        {
            SettlementKey = "home",
            TargetPlayerId = "p1",
            Permissions = perms,
            LockedHostPawnIds = [101, 202],
            RevokeMembership = revoke
        };
        var bytes = PacketRegistry.SerializePayload(pkt);
        var read = Assert.IsType<PermissionUpdatePacket>(PacketRegistry.DeserializePayload(pkt.Type, bytes));
        Assert.Equal(perms, read.Permissions);
        Assert.Equal(revoke, read.RevokeMembership);
        Assert.Equal([101, 202], read.LockedHostPawnIds);
    }

    [Fact]
    public async Task Server_Enforces_GranularPermissions_Independently()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false,
            EnableLanDiscovery = false
        }, _ => { });
        server.Start();

        using var host = new Peer(server.BoundPort, "Host", isIndependent: true);
        using var guest = new Peer(server.BoundPort, "Guest");
        await host.Wait<WelcomePacket>();
        await guest.Wait<WelcomePacket>();
        host.Send(new TravelStatePacket { Subscribe = true });
        guest.Send(new TravelStatePacket { Subscribe = true });
        host.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "Base", TileId = 10, CoopOpen = true });
        await host.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Home));

        // 1. AcceptQuests ONLY -> accept allowed, dismiss/undismiss/delete denied
        await JoinAsync(host, guest, Rights.View | Rights.AcceptQuests | Rights.Granular);
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditQuest, Label = "accept", ClickedThingIds = [10], IntValue = 0 }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditQuest, Label = "dismiss", ClickedThingIds = [10], IntValue = -1 }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditQuest, Label = "undismiss", ClickedThingIds = [10], IntValue = -1 }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditQuest, Label = "delete", ClickedThingIds = [10], IntValue = -1 }));

        // 2. CancelQuests ONLY -> dismiss/delete allowed, accept denied
        await GrantAsync(host, guest, Rights.View | Rights.CancelQuests | Rights.Granular);
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditQuest, Label = "accept", ClickedThingIds = [10], IntValue = 0 }));
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditQuest, Label = "dismiss", ClickedThingIds = [10], IntValue = -1 }));
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditQuest, Label = "delete", ClickedThingIds = [10], IntValue = -1 }));

        // 3. Gravship ONLY -> GravshipLaunchRequest allowed, Shuttle Board/Launch denied
        await GrantAsync(host, guest, Rights.View | Rights.RequestGravshipLaunch | Rights.Granular);
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.FloatMenuInvoke,
            DefName = "GravshipLaunchRequest",
            Label = "PilotGravship",
            PawnIds = [11],
            ClickedThingIds = [99]
        }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditTravel,
            DefName = "Boarded",
            Label = "Board",
            ClickedThingIds = [55],
            IntValue = 11,
            PackedCells = [0, 1, -1, 10, 0]
        }));

        // 4. UseShuttle ONLY -> peaceful shuttle allowed, attack shuttle denied
        await GrantAsync(host, guest, Rights.View | Rights.UseShuttle | Rights.Granular);
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditTravel,
            DefName = "Boarded",
            Label = "Board",
            ClickedThingIds = [55],
            IntValue = 11,
            PackedCells = [0, 1, -1, 10, 0]
        }));
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditTravel,
            DefName = "Boarded",
            Label = "LaunchFromMap",
            StuffDefName = "",
            ClickedThingIds = [55],
            IntValue = 22,
            PackedCells = [0, 1, -1, 10, 0]
        }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditTravel,
            DefName = "Boarded",
            Label = "LaunchFromMap",
            StuffDefName = "AttackEdge",
            ClickedThingIds = [55],
            IntValue = 22,
            PackedCells = [0, 1, -1, 10, 0]
        }));

        // 5. UseShuttle + ShuttleHostileAttack -> attack shuttle allowed
        await GrantAsync(host, guest, Rights.View | Rights.UseShuttle | Rights.ShuttleHostileAttack | Rights.Granular);
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditTravel,
            DefName = "Boarded",
            Label = "LaunchFromMap",
            StuffDefName = "AttackEdge",
            ClickedThingIds = [55],
            IntValue = 22,
            PackedCells = [0, 1, -1, 10, 0]
        }));

        // 6. BuildAndPlan ONLY -> DesignateBuild allowed, Research/Turret/Quest/Bill/Work denied
        await GrantAsync(host, guest, Rights.View | Rights.BuildAndPlan | Rights.Granular);
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.DesignateBuild, DefName = "Wall" }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.SetResearchProject, DefName = "Electricity" }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditTurret, ClickedThingIds = [12], Label = "hold" }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditQuest, Label = "accept", ClickedThingIds = [10], IntValue = 0 }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditBill, BillEdit = new() { ThingId = 1, BaseRevision = 1, Data = [0] } }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.SetWorkPriority, PawnIds = [1], DefName = "Mining" }));

        // 7. ManageResearch ONLY -> Research allowed, DesignateBuild denied
        await GrantAsync(host, guest, Rights.View | Rights.ManageResearch | Rights.Granular);
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.SetResearchProject, DefName = "Electricity" }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.DesignateBuild, DefName = "Wall" }));

        // 8. ManageBillsAndForbid ONLY -> EditBill & ToggleForbid allowed, SetWorkPriority & EditZone denied
        await GrantAsync(host, guest, Rights.View | Rights.ManageBillsAndForbid | Rights.Granular);
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditBill, BillEdit = new() { ThingId = 1, BaseRevision = 1, Data = [0] } }));
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.ToggleForbid, ClickedThingIds = [5] }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.SetWorkPriority, PawnIds = [1], DefName = "Mining" }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditZone, ZoneEdit = new() { Action = ZoneAction.CreateGrowing, Cells = [1] } }));

        // 9. ManageZonesAndStorage ONLY -> EditZone & EditBed & EditGrower allowed, EditBill denied
        await GrantAsync(host, guest, Rights.View | Rights.ManageZonesAndStorage | Rights.Granular);
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditZone, ZoneEdit = new() { Action = ZoneAction.CreateGrowing, Cells = [1] } }));
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditBed, ClickedThingIds = [33], Label = "Medical" }));
        Assert.True(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditGrower, ClickedThingIds = [34], Label = "Crop" }));
        Assert.False(await CheckCmdAsync(host, guest, new RemoteCommandPacket { Kind = RemoteCommandKind.EditBill, BillEdit = new() { ThingId = 1, BaseRevision = 1, Data = [0] } }));
    }

    [Fact]
    public void PermissionPresets_CrudAndSanitization()
    {
        Assert.True(PermissionPresetCodec.BuiltInPresets.Count >= 5);
        var store = new List<string>();
        Assert.True(PermissionPresetCodec.Upsert(store, "  我的\t前线方案  ", Rights.ControlHostPawns | Rights.UseShuttle | Rights.DeveloperTools, out string name));
        Assert.Equal("我的 前线方案", name);
        var loaded = PermissionPresetCodec.LoadCustom(store);
        Assert.Single(loaded);
        Assert.True(loaded[0].Flags.HasFlag(Rights.ControlHostPawns));
        Assert.True(loaded[0].Flags.HasFlag(Rights.UseShuttle));
        Assert.False(loaded[0].Flags.HasFlag(Rights.DeveloperTools));

        // Overwrite existing case-insensitively
        Assert.True(PermissionPresetCodec.Upsert(store, "我的 前线方案", Rights.ManageResearch | Rights.AcceptQuests, out _));
        loaded = PermissionPresetCodec.LoadCustom(store);
        Assert.Single(loaded);
        Assert.True(loaded[0].Flags.HasFlag(Rights.ManageResearch));
        Assert.False(loaded[0].Flags.HasFlag(Rights.UseShuttle));

        // Rename & Remove
        Assert.True(PermissionPresetCodec.Rename(store, "我的 前线方案", "科研专员", out string renamed));
        Assert.Equal("科研专员", renamed);
        Assert.Equal("科研专员", PermissionPresetCodec.LoadCustom(store)[0].Name);
        Assert.True(PermissionPresetCodec.Remove(store, "科研专员"));
        Assert.Empty(PermissionPresetCodec.LoadCustom(store));
    }

    [Fact]
    public async Task ScopedBlockedMods_BlocksOnlyTargetedPlayers_OnLoginAndLiveUpdate()
    {
        var bannedMod = new ModDescriptor { PackageId = "example.restricted", Name = "RestrictedMod", Version = "1.0" };
        var cfg = new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false,
            EnableLanDiscovery = false,
            AdminPlayerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "admin_owner" },
            ModPolicy = new ModPolicyConfig
            {
                ExemptAdminsFromBlockedMods = true,
                ScopedBlockedMods = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["example.restricted"] = new(StringComparer.OrdinalIgnoreCase) { "steam:76561198000000001", "p_two" }
                }
            }
        };
        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        // Player 1 (bare Steam64 matching steam:76561198000000001) -> REJECTED
        using (var p1 = new Peer(server.BoundPort, "P1", "76561198000000001", [bannedMod]))
        {
            var rej = await p1.Wait<RejectPacket>();
            Assert.Equal(RejectReason.ModMismatch, rej.Reason);
            Assert.Contains("example.restricted", rej.BlockedModIds);
        }

        // Player 2 (explicit ID match) -> REJECTED
        using (var p2 = new Peer(server.BoundPort, "P2", "p_two", [bannedMod]))
        {
            var rej = await p2.Wait<RejectPacket>();
            Assert.Equal(RejectReason.ModMismatch, rej.Reason);
            Assert.Contains("example.restricted", rej.BlockedModIds);
        }

        // Player 3 & Player 4 (not targeted) -> ALLOWED with the same mod!
        using var p3 = new Peer(server.BoundPort, "P3", "p_three", [bannedMod]);
        using var p4 = new Peer(server.BoundPort, "P4", "p_four", [bannedMod]);
        await p3.Wait<WelcomePacket>();
        await p4.Wait<WelcomePacket>();

        // Live update: now also ban example.restricted for p_three ONLY -> p_three disconnected, p_four stays connected!
        var dto = server.Config.ToLiveDto(server.GetKnownPlayersSnapshot());
        dto.ScopedBlockedMods["example.restricted"] = ["steam:76561198000000001", "p_two", "p_three"];
        var (ok, _) = server.ApplyLiveConfigUpdate(dto, "TEST_ADMIN");
        Assert.True(ok);

        var notice = await p3.Wait<ServerNoticePacket>(n => n.Code == "MOD_BLOCKED");
        Assert.Contains("example.restricted", notice.Message);
        await Task.Delay(80);
        p4.Drain();
        Assert.DoesNotContain(p4.Inbox.OfType<ServerNoticePacket>(), n => n.Code == "MOD_BLOCKED");

        // Portable config export round-trip preserves ScopedBlockedMods
        var portable = new ServerConfigExport.PortableServerConfig { ModPolicy = server.Config.ModPolicy };
        string json = ServerConfigExport.Serialize(portable, includePassword: false);
        Assert.True(ServerConfigExport.TryDeserialize(json, out var imported, out string err), err);
        Assert.NotNull(imported);
        Assert.True(imported!.ModPolicy.ScopedBlockedMods.TryGetValue("example.restricted", out var targets));
        Assert.Contains("p_three", targets!);
        Assert.False(imported.ModPolicy.IsBlockedForPlayer("example.restricted", "p_four"));
        Assert.True(imported.ModPolicy.IsBlockedForPlayer("example.restricted", "p_three"));
    }
}
