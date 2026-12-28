using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round48CoopModAlignTests
{
    private static async Task<T> WaitFor<T>(RimSphereClientTransport link, Func<T, bool>? pred = null, int timeoutMs = 5000)
        where T : class, IPacket
    {
        long end = Environment.TickCount64 + timeoutMs;
        T? found = null;
        do
        {
            link.DrainEvents(ev =>
            {
                if (found == null && ev.PacketData is T p && (pred == null || pred(p)))
                    found = p;
            });
            if (found != null) return found;
            await Task.Delay(10);
        } while (Environment.TickCount64 < end);
        throw new TimeoutException($"No {typeof(T).Name} received");
    }

    [Fact]
    public void CoopJoinRequest_FlagsRoundTrip_AndLegacyByte1Compatible()
    {
        var req = new CoopJoinRequestPacket
        {
            TargetSettlementKey = "stl_1",
            RequesterPlayerId = "p_guest",
            RequesterName = "Guest",
            Message = "hi",
            SupportsCompactRoutes = true,
            SupportsModAlignList = true
        };
        var round = Assert.IsType<CoopJoinRequestPacket>(
            PacketRegistry.DeserializePayload(req.Type, PacketRegistry.SerializePayload(req)));
        Assert.True(round.SupportsCompactRoutes);
        Assert.True(round.SupportsModAlignList);

        var alignOnly = new CoopJoinRequestPacket
        {
            TargetSettlementKey = "stl_1",
            SupportsModAlignList = true
        };
        var alignRound = Assert.IsType<CoopJoinRequestPacket>(
            PacketRegistry.DeserializePayload(alignOnly.Type, PacketRegistry.SerializePayload(alignOnly)));
        Assert.False(alignRound.SupportsCompactRoutes);
        Assert.True(alignRound.SupportsModAlignList);

        // Legacy client sending only compact route bit (0x01)
        var legacy = new CoopJoinRequestPacket
        {
            TargetSettlementKey = "stl_1",
            SupportsCompactRoutes = true
        };
        var legacyBytes = PacketRegistry.SerializePayload(legacy);
        Assert.Equal(1, legacyBytes[^1]);
        var legacyRound = Assert.IsType<CoopJoinRequestPacket>(
            PacketRegistry.DeserializePayload(legacy.Type, legacyBytes));
        Assert.True(legacyRound.SupportsCompactRoutes);
        Assert.False(legacyRound.SupportsModAlignList);
    }

    [Fact]
    public void CoopJoinDecision_RejectedWithMods_RoundTrips_AndLegacyPreserved()
    {
        var rejectedWithMods = new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "stl_host",
            RequesterPlayerId = "p_guest",
            Approved = false,
            Reason = "加载顺序不同",
            HostRequiredMods =
            [
                new ModDescriptor { PackageId = "ludeon.rimworld", Name = "Core", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
                new ModDescriptor { PackageId = "author.modalpha", Name = "Alpha", ContentId = "HASH_A", Category = ModCategory.CoreContent, LoadOrderIndex = 1 }
            ],
            BlockedModIds = ["author.banned"]
        };
        var round = Assert.IsType<CoopJoinDecisionPacket>(
            PacketRegistry.DeserializePayload(rejectedWithMods.Type, PacketRegistry.SerializePayload(rejectedWithMods)));
        Assert.False(round.Approved);
        Assert.Equal("加载顺序不同", round.Reason);
        Assert.Equal(2, round.HostRequiredMods.Count);
        Assert.Equal("author.modalpha", round.HostRequiredMods[1].PackageId);
        Assert.Equal("HASH_A", round.HostRequiredMods[1].ContentId);
        Assert.Equal(["author.banned"], round.BlockedModIds);

        // Legacy rejected without mod list writes no trailing bytes
        var plainReject = new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "stl_host",
            RequesterPlayerId = "p_guest",
            Approved = false,
            Reason = "Denied"
        };
        var plainRound = Assert.IsType<CoopJoinDecisionPacket>(
            PacketRegistry.DeserializePayload(plainReject.Type, PacketRegistry.SerializePayload(plainReject)));
        Assert.False(plainRound.Approved);
        Assert.Empty(plainRound.HostRequiredMods);
        Assert.Empty(plainRound.BlockedModIds);

        // Approved decision with HostWorld + granular flags remains 100% intact
        var approved = new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "stl_host",
            RequesterPlayerId = "p_guest",
            Approved = true,
            GrantedPermissions = ColonyPermissionFlags.DefaultCoopMember,
            HostWorld = new WorldParamsDto { SeedString = "world-seed", PlanetCoverage = 0.5f }
        };
        var appRound = Assert.IsType<CoopJoinDecisionPacket>(
            PacketRegistry.DeserializePayload(approved.Type, PacketRegistry.SerializePayload(approved)));
        Assert.True(appRound.Approved);
        Assert.Equal(ColonyPermissionFlags.DefaultCoopMember, appRound.GrantedPermissions);
        Assert.Equal("world-seed", appRound.HostWorld?.SeedString);
    }

    [Fact]
    public void Evaluator_ReportsExactOrderDiffsAndDuplicates_AndAlignFixesThem()
    {
        var policy = new ModPolicyConfig { RequireCoreLoadOrderMatch = true, AutoAllowClientOptionalMods = true };
        var hostMods = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Name = "Core", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "author.moda", Name = "Mod A", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
            new() { PackageId = "author.modb", Name = "Mod B", Category = ModCategory.CoreContent, LoadOrderIndex = 2 }
        };
        var guestSwapped = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Name = "Core", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "author.modb", Name = "Mod B", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
            new() { PackageId = "author.moda", Name = "Mod A", Category = ModCategory.CoreContent, LoadOrderIndex = 2 },
            new() { PackageId = "author.ui.zh", Name = "中文包", Category = ModCategory.ClientOptional, LoadOrderIndex = 3 }
        };

        var diff = ModPolicyEvaluator.Evaluate(hostMods, guestSwapped, policy);
        Assert.False(diff.IsCompatible);
        Assert.True(diff.CoreOrderMismatch);
        Assert.Empty(diff.DuplicateModIds);
        Assert.Equal(2, diff.OrderDiffs.Count);
        Assert.Equal(("author.moda", 2, 3), (diff.OrderDiffs[0].Mod.NormalizedId, diff.OrderDiffs[0].ExpectedPosition, diff.OrderDiffs[0].LocalPosition));
        Assert.Equal(("author.modb", 3, 2), (diff.OrderDiffs[1].Mod.NormalizedId, diff.OrderDiffs[1].ExpectedPosition, diff.OrderDiffs[1].LocalPosition));

        // Duplicate core mod is explicitly surfaced
        var guestDup = guestSwapped.Append(new ModDescriptor
        {
            PackageId = "author.moda", Name = "Mod A", Category = ModCategory.CoreContent, LoadOrderIndex = 4
        }).ToList();
        var dupReport = ModPolicyEvaluator.Evaluate(hostMods, guestDup, policy);
        Assert.True(dupReport.CoreOrderMismatch);
        Assert.Contains("author.moda", dupReport.DuplicateModIds);

        // BuildAlignedModList restores compatibility while keeping client-optional mod and rimsphere.multiplayer
        var alignedIds = ModPolicyEvaluator.BuildAlignedModList(hostMods, guestDup, policy);
        Assert.Equal(["ludeon.rimworld", "author.moda", "author.modb", "author.ui.zh", "rimsphere.multiplayer"], alignedIds);

        var alignedMods = alignedIds.Select((id, idx) => new ModDescriptor
        {
            PackageId = id,
            Category = id == "ludeon.rimworld" ? ModCategory.OfficialDlc :
                       id is "author.ui.zh" or "rimsphere.multiplayer" ? ModCategory.ClientOptional : ModCategory.CoreContent,
            LoadOrderIndex = idx
        }).ToList();
        Assert.True(ModPolicyEvaluator.Evaluate(hostMods, alignedMods, policy).IsCompatible);
    }

    [Fact]
    public async Task Server_CoopJoinMismatch_SendsHostCoreModListOnlyToOptedInClients()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnableLanDiscovery = false,
            EnableMotionPreview = false,
            EnforceModPolicy = true
        }, _ => { }, sessionOnlySettlements: true);
        server.Start();

        var hostMods = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Name = "Core", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "author.alpha", Name = "Alpha", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
            new() { PackageId = "author.beta", Name = "Beta", Category = ModCategory.CoreContent, LoadOrderIndex = 2 },
            new() { PackageId = "author.ui.zh", Name = "UI ZH", Category = ModCategory.ClientOptional, LoadOrderIndex = 3 }
        };
        var guestMods = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Name = "Core", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "author.beta", Name = "Beta", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
            new() { PackageId = "author.alpha", Name = "Alpha", Category = ModCategory.CoreContent, LoadOrderIndex = 2 }
        };

        using var host = new RimSphereClientTransport();
        host.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            PlayerId = "p_host",
            DisplayName = "Host",
            RequestedMode = PlayMode.Independent,
            ActiveMods = hostMods
        });
        await WaitFor<WelcomePacket>(host);
        host.Send(new SettlementRegisterPacket
        {
            SettlementKey = "stl_host_align",
            SettlementName = "Home",
            TileId = 100,
            CoopOpen = true
        });
        await WaitFor<SettlementListPacket>(host, p => p.Settlements.Any(s => s.SettlementKey == "stl_host_align"));

        using var guest = new RimSphereClientTransport();
        guest.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            PlayerId = "p_guest",
            DisplayName = "Guest",
            RequestedMode = PlayMode.PureCoop,
            ActiveMods = guestMods
        });
        await WaitFor<WelcomePacket>(guest);

        // Opt-in client receives exact host core mod list (excluding ClientOptional) and specific out-of-order reason
        guest.Send(new CoopJoinRequestPacket
        {
            TargetSettlementKey = "stl_host_align",
            SupportsCompactRoutes = true,
            SupportsModAlignList = true
        });
        var dec = await WaitFor<CoopJoinDecisionPacket>(guest);
        Assert.False(dec.Approved);
        Assert.Contains("author.alpha", dec.Reason);
        Assert.Equal(["ludeon.rimworld", "author.alpha", "author.beta"], dec.HostRequiredMods.Select(m => m.NormalizedId).ToArray());

        // Legacy client without SupportsModAlignList receives plain rejection (empty HostRequiredMods)
        guest.Send(new CoopJoinRequestPacket
        {
            TargetSettlementKey = "stl_host_align",
            SupportsCompactRoutes = true,
            SupportsModAlignList = false
        });
        var legacyDec = await WaitFor<CoopJoinDecisionPacket>(guest);
        Assert.False(legacyDec.Approved);
        Assert.Empty(legacyDec.HostRequiredMods);
    }
}
