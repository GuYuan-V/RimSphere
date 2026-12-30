using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;
using Xunit.Abstractions;

namespace RimSphere.Tests;

public sealed class LargeModHandshakeTests(ITestOutputHelper output)
{
    // Optional local JSON array of ModDescriptor, in load order. CI uses one
    // distinct digest per entry so compression cannot hide a small frame cap.
    internal static List<ModDescriptor> Mods(bool wireOnly = false)
    {
        var fixture = Environment.GetEnvironmentVariable("RIMSPHERE_TEST_MOD_DESCRIPTORS");
        var workshop = !string.IsNullOrEmpty(fixture)
            ? JsonSerializer.Deserialize<List<ModDescriptor>>(File.ReadAllText(fixture))!
            : Enumerable.Range(0, 1183).Select(i => new ModDescriptor
            {
                WorkshopId = (ulong)(3000000000L + i),
                PackageId = $"workshop.experiment.module{i}",
                Name = $"测试模组 {i} / RimWorld 1.7",
                Version = "1.7.1",
                ContentId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"descriptor-{i}")))
            }).ToList();
        Assert.True(workshop.Count >= 1025);
        string[] official = ["", ".royalty", ".ideology", ".biotech", ".anomaly", ".odyssey"];
        var entries = official
            .Select(suffix => new ModDescriptor { PackageId = "ludeon.rimworld" + suffix, Category = ModCategory.OfficialDlc })
            .ToList();
        // Two workshop items can provide the same package. Keep both for the wire
        // check. A playable list must pick just one before checking strict policy.
        entries.AddRange(wireOnly ? workshop : workshop.DistinctBy(m => m.NormalizedId));
        entries.Add(new ModDescriptor { PackageId = "rimsphere.multiplayer", Name = "星环共境" });
        entries.Add(new ModDescriptor { PackageId = "rimsphere.localprobe", Name = "双端测试" });
        for (int i = 0; i < entries.Count; i++) entries[i].LoadOrderIndex = i;
        return entries;
    }

    [Fact]
    public async Task LargeModHandshakePreservesListsFlagsAndLayoutInBothDirections()
    {
        var mods = Mods(wireOnly: true);
        var ids = mods.Select(m => m.PackageId).ToList();
        var world = new WorldParamsDto
        {
            NpcFactions = Enumerable.Range(0, 128).Select(i => new NpcFactionDto
                { DefName = $"TestFaction_{i}", Name = $"势力 {i}" }).ToList(),
            NpcSettlements = Enumerable.Range(0, 1024).Select(i => new NpcSettlementDto
                { TileId = i + 1, FactionIndex = i % 128, FactionDefName = $"TestFaction_{i % 128}", Name = $"定居点 {i}" }).ToList()
        };
        IPacket[] cases =
        [
            new HelloPacket { ActiveMods = mods, SupportsMotionPreview = true, SupportsWalkRoutes = true,
                SupportsRoomInfo = true, SupportsManagedSaves = true, SupportsWorldSetup = true, GameVersion = "1.7.5041" },
            new WelcomePacket { ServerRequiredMods = mods, WorldParams = world, SupportsTravel = true },
            new RejectPacket { Reason = RejectReason.ModMismatch, Detail = "模组不一致", ServerRequiredMods = mods, BlockedModIds = ids },
            new CoopJoinDecisionPacket { Approved = false, HostRequiredMods = mods, BlockedModIds = ids, Reason = "模组不一致" }
        ];
        foreach (var packet in cases)
        {
            var encoded = FrameCodec.Encode(packet);
            output.WriteLine($"{packet.Type} entries={mods.Count} raw={encoded.RawPayloadBytes}/{ProtocolConstants.MaxControlPayloadBytes} wire={encoded.WireBytes}");
            Assert.InRange(encoded.RawPayloadBytes, 1, ProtocolConstants.MaxControlPayloadBytes);
            using var stream = new MemoryStream(encoded.Buffer);
            var decoded = await FrameCodec.ReadPacketAsync(stream, CancellationToken.None);
            Assert.Equal(packet.Type, decoded!.Value.Packet.Type);
            Assert.Equal(PacketRegistry.SerializePayload(packet), PacketRegistry.SerializePayload(decoded.Value.Packet));
            Assert.Equal(stream.Length, stream.Position);
        }
        foreach (var mod in mods) mod.Name = new string('中', 120);
        Assert.Throws<InvalidDataException>(() => FrameCodec.Encode(new HelloPacket { ActiveMods = mods }));
    }
}

public sealed partial class CoopPresenceTests
{
    [Fact]
    public async Task LargeModHandshakeServerRejectsChangedContentAfterEntry1024()
    {
        var active = LargeModHandshakeTests.Mods();
        var policy = new ModPolicyConfig();
        var core = active.Where(m => !ModPolicyEvaluator.IsClientOptional(m, policy)).ToList();
        var tail = core.Last(m => m.ContentId.Length > 0);
        Assert.True(tail.LoadOrderIndex >= 1024);
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:",
            EnableLanDiscovery = false, EnableMotionPreview = false,
            RequiredMods = core, EnforceModPolicy = true, ModPolicy = policy
        }, _ => { });
        server.Start();
        using var owner = new Peer(server.BoundPort, "Owner", [.. active]);
        var accepted = await owner.Wait<WelcomePacket>();
        Assert.Equal(core.Select(m => m.NormalizedId), accepted.ServerRequiredMods.Select(m => m.NormalizedId));
        Assert.Equal(active.Count - core.Count, accepted.AllowedClientOptionalModCount);

        var changed = LargeModHandshakeTests.Mods();
        changed[tail.LoadOrderIndex].ContentId = "different-build";
        using var other = new Peer(server.BoundPort, "Other", [.. changed]);
        var denial = await other.Wait<RejectPacket>();
        Assert.Equal(RejectReason.ModMismatch, denial.Reason);
        Assert.Equal(core.Count, denial.ServerRequiredMods.Count);
        Assert.Contains(denial.ServerRequiredMods, m => m.NormalizedId == tail.NormalizedId && m.ContentId == tail.ContentId);
        Assert.Empty(other.Inbox.OfType<WelcomePacket>());
    }

    [Fact]
    public async Task LargeModHandshakeCoopChecksTailAndReturnsCompleteCoreList()
    {
        await using var server = InteractionServer();
        var mods = LargeModHandshakeTests.Mods();
        var core = mods.Where(m => !ModPolicyEvaluator.IsClientOptional(m, server.Config.ModPolicy)).ToArray();
        var tail = core.Last(m => m.ContentId.Length > 0);
        Assert.True(tail.LoadOrderIndex >= 1024);
        using var host = new Peer(server.BoundPort, "Host", [.. mods]);
        await InteractionHome(host);
        using var matching = new Peer(server.BoundPort, "Matching", [.. mods]);
        await matching.Wait<WelcomePacket>();
        await Join(host, matching, ColonyPermissionFlags.DefaultCoopMember);

        using var missing = new Peer(server.BoundPort, "Missing", [.. mods.Where(m => m != tail)]);
        await missing.Wait<WelcomePacket>();
        missing.Send(new CoopJoinRequestPacket { TargetSettlementKey = Home, SupportsModAlignList = true });
        var denied = await missing.Wait<CoopJoinDecisionPacket>();
        Assert.False(denied.Approved);
        Assert.Contains("缺少", denied.Reason);
        Assert.Equal(core.Select(m => m.NormalizedId), denied.HostRequiredMods.Select(m => m.NormalizedId));
        Assert.Equal(core.Select(m => m.ContentId), denied.HostRequiredMods.Select(m => m.ContentId));
        Assert.DoesNotContain(host.Inbox.OfType<CoopJoinRequestPacket>(), r => r.RequesterPlayerId == missing.Id);
    }

    [Fact]
    public async Task LargeModHandshakeCopyOnlineListPreservesGameplayContentIdentifiers()
    {
        await using var server = InteractionServer();
        var mods = LargeModHandshakeTests.Mods();
        using var host = new Peer(server.BoundPort, "Host", [.. mods]);
        await InteractionHome(host);
        var direct = server.GetPlayerCoreMods(host.Id);
        var copied = server.GetPlayerCoreMods();
        Assert.Equal(direct.Select(m => m.NormalizedId), copied.Select(m => m.NormalizedId));
        Assert.Equal(direct.Select(m => m.ContentId), copied.Select(m => m.ContentId));
    }
}
