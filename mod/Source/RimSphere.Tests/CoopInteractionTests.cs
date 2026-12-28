using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    private static RimSphereServerHost InteractionServer(bool enforce = true)
    {
        var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", DatabasePath = ":memory:", Port = 0,
            EnableLanDiscovery = false, EnableMotionPreview = false, EnforceModPolicy = enforce
        }, _ => { });
        server.Start();
        return server;
    }

    private static async Task InteractionHome(Peer owner)
    {
        await owner.Wait<WelcomePacket>();
        owner.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "Alpha", TileId = 7, CoopOpen = true });
        await owner.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Home));
    }

    [Fact]
    public async Task EmptyRequiredListStillComparesLiveGameplayAtCoopJoin()
    {
        await using var server = InteractionServer();
        var core = new ModDescriptor { PackageId = "ludeon.rimworld", Category = ModCategory.OfficialDlc };
        var ammo = new ModDescriptor { PackageId = "Ferny.ProgressionAmmunition", Category = ModCategory.ClientOptional };
        using var host = new Peer(server.BoundPort, "Host", core);
        await InteractionHome(host);
        using var guest = new Peer(server.BoundPort, "Guest", core, ammo);
        await guest.Wait<WelcomePacket>();
        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = Home });
        var denied = await guest.Wait<CoopJoinDecisionPacket>();
        Assert.False(denied.Approved);
        Assert.Contains("多出 ferny.progressionammunition", denied.Reason);
        using var ui = new Peer(server.BoundPort, "Viewer", core,
            new ModDescriptor { PackageId = "example.translation", Category = ModCategory.ClientOptional });
        await ui.Wait<WelcomePacket>();
        await Join(host, ui, Rights.View);
        Assert.DoesNotContain(host.Inbox.OfType<CoopJoinRequestPacket>(), p => p.RequesterPlayerId == guest.Id);
    }

    [Fact]
    public async Task ChangingPolicyChecksMembersAndPendingApprovals()
    {
        await using var server = InteractionServer(false);
        var mod = new ModDescriptor { PackageId = "example.weapons", ContentId = "a" };
        using var host = new Peer(server.BoundPort, "Host", mod);
        await InteractionHome(host);
        using var guest = new Peer(server.BoundPort, "Member");
        using var other = new Peer(server.BoundPort, "Another", new ModDescriptor { PackageId = "example.weapons", ContentId = "b" });
        await guest.Wait<WelcomePacket>();
        await other.Wait<WelcomePacket>();
        await Join(host, guest, Rights.DefaultCoopMember);
        other.Send(new CoopJoinRequestPacket { TargetSettlementKey = Home });
        await host.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == other.Id);
        var dto = server.Config.ToLiveDto();
        dto.EnforceModPolicy = true;
        Assert.True(server.ApplyLiveConfigUpdate(dto, "test").Ok);
        Assert.Contains("缺少 example.weapons", (await guest.Wait<ServerNoticePacket>(p => p.Code == "COOP_KICKED")).Message);
        host.Send(new CoopJoinDecisionPacket { Approved = true, RequesterPlayerId = other.Id, TargetSettlementKey = Home });
        var denied = await other.Wait<CoopJoinDecisionPacket>();
        Assert.False(denied.Approved);
        Assert.Contains("版本或内容不同 example.weapons", denied.Reason);
    }

    private static TradePanel Basket() => new()
    {
        Id = Guid.NewGuid().ToString("N"), Revision = 1, Settlement = "家", Trader = "商人",
        Rows = [new("Silver", "白银", 60, 50, -60, 50, 0, 0, true, false, true),
                new("MedicineIndustrial", "药品", 2, 7, -2, 7, 29, 9.03f, true, true, false)],
        Counts = [-29, 1]
    };

    private static RemoteCommandPacket TradeRequest(TradePanel p, string action) => new()
    {
        SettlementKey = Home, RequestId = Guid.NewGuid().ToString("N"),
        Kind = RemoteCommandKind.RefreshColonyPanels, DefName = TradePanel.Name,
        Label = action, IntValue = p.Revision, StuffDefName = p.Id, MayControlHostPawns = true
    };

    [Fact]
    public void TradeCatalogAndChangesRequireConsistentSessionAndFreshRevision()
    {
        var p = Basket();
        byte[] full = p.Encode(true);
        var copy = TradePanel.Decode(full, null);
        Assert.Equal(p.Rows, copy.Rows);
        Assert.Equal(p.Counts, copy.Counts);
        var accept = TradeRequest(p, "accept");
        Assert.True(p.Matches(accept));
        Assert.False(Basket().Matches(accept));
        p.Revision++;
        p.Counts = [18, -2];
        Assert.False(p.Matches(accept));
        byte[] delta = p.Encode(false);
        Assert.True(delta.Length < full.Length);
        var updated = TradePanel.Decode(delta, copy);
        Assert.Same(copy.Rows, updated.Rows);
        Assert.Equal(p.Counts, updated.Counts);
        Assert.Throws<InvalidDataException>(() => TradePanel.Decode(delta, Basket()));
        Assert.Throws<InvalidDataException>(() => TradePanel.Decode(delta, updated));
        Assert.Throws<InvalidDataException>(() => TradePanel.Decode([.. full, 0], null));
        Assert.Throws<InvalidDataException>(() => TradePanel.Decode(new byte[TradePanel.MaxBytes+1], null));
        p.Counts = [];
        Assert.Throws<InvalidDataException>(() => p.Encode(true));
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, -2, true)]
    [InlineData(1, 7, true)]
    [InlineData(1, 8, false)]
    [InlineData(1, -3, false)]
    [InlineData(-1, 0, false)]
    [InlineData(2, 0, false)]
    public void TradeLimitsAreSignedAndCurrencyIsNotEditable(int index, int value, bool expected)
    {
        var p = Basket();
        var request = TradeRequest(p, "count");
        request.PackedCells = [index, value];
        Assert.Equal(expected, p.Matches(request));
    }

    [Fact]
    public async Task ViewerCanSeeTradeButCannotCommitChangeDoorOrMarkWildlife()
    {
        await using var server = InteractionServer();
        using var host = new Peer(server.BoundPort, "Host");
        using var guest = new Peer(server.BoundPort, "Viewer");
        await InteractionHome(host);
        await guest.Wait<WelcomePacket>();
        await Join(host, guest, Rights.View);
        var p = Basket();
        guest.Send(TradeRequest(p, "view"));
        var query = await host.Wait<RemoteCommandPacket>(x => x.Label == "view");
        Assert.False(query.MayControlHostPawns);
        var contents = Convert.ToBase64String(new byte[TradePanel.ChunkSize]);
        host.Send(new RemoteReplyPacket { TargetPlayerId = guest.Id, SettlementKey = Home, Success = true,
            RequestId = "0/2", FloatMenuTitle = TradePanel.Name, ComponentText = contents });
        var reply = await guest.Wait<RemoteReplyPacket>(x => x.FloatMenuTitle == TradePanel.Name);
        Assert.Equal(contents, reply.ComponentText);
        var door = new RemoteCommandPacket { SettlementKey = Home, Kind = RemoteCommandKind.EditComponent,
            DefName = "Door", Label = "Door.HoldOpen", ClickedThingIds = [7], RequestId = "door", BoolFlag = true };
        var hunt = new RemoteCommandPacket { SettlementKey = Home, Kind = RemoteCommandKind.DesignateOrder,
            DefName = "Hunt", Label = "Wildlife", ClickedThingIds = [8], RequestId = "hunt", BoolFlag = true };
        foreach (var cmd in new[] { TradeRequest(p,"count"), TradeRequest(p,"accept"), TradeRequest(p,"reset"), door, hunt })
        {
            guest.Send(cmd);
            Assert.False((await guest.Wait<RemoteReplyPacket>(r => r.RequestId == cmd.RequestId)).Success);
        }
        await Flush(guest, host);
        Assert.Single(host.Inbox.OfType<RemoteCommandPacket>());
    }

    [Fact]
    public void TradeCatalogPreservesMetadataAndGiftModeCommand()
    {
        var panel = new TradePanel
        {
            Id = Guid.NewGuid().ToString("N"),
            Revision = 3,
            Settlement = "琉璃王朝",
            Trader = "萌螈商队",
            Kind = "锻坊工会",
            TraderKindDef = "Caravan_Outlander_BulkGoods",
            TraderFactionDef = "OutlanderCivil",
            TraderFactionName = "萌螈王朝",
            TraderFactionRelation = 2,
            CanGift = true,
            IsFavorCurrency = false,
            NegotiatorThingId = 42,
            Gifts = false,
            Goodwill = 12,
            Rows =
            [
                new("Silver", "白银", 299, 2743, -299, 2743, 0, 0, true, false, true, "", byte.MaxValue, -1, 1f, 3, 3, 10, "", 0, false),
                new("Apparel_Parka", "风雪大衣", 1, 2, -1, 2, 120.5f, 45.2f, true, true, false, "Cloth", 3, 95, 110f, 4, 2, 99, "", 0, false),
                new("Animal_Sheep", "母叶羊", 0, 1, 0, 1, 444f, 0f, true, true, false, "", byte.MaxValue, -1, 300f, 3, 3, 205, "Sheep", 2, false)
            ],
            Counts = [323, -1, 1]
        };
        byte[] full = panel.Encode(true);
        var decoded = TradePanel.Decode(full, null);
        Assert.Equal(panel.TraderKindDef, decoded.TraderKindDef);
        Assert.Equal(panel.TraderFactionDef, decoded.TraderFactionDef);
        Assert.Equal(panel.TraderFactionName, decoded.TraderFactionName);
        Assert.Equal(panel.TraderFactionRelation, decoded.TraderFactionRelation);
        Assert.Equal(panel.CanGift, decoded.CanGift);
        Assert.Equal(panel.IsFavorCurrency, decoded.IsFavorCurrency);
        Assert.Equal(panel.NegotiatorThingId, decoded.NegotiatorThingId);
        Assert.Equal(panel.Rows, decoded.Rows);
        Assert.Equal(panel.Counts, decoded.Counts);

        var giftCmd = TradeRequest(panel, "gift");
        Assert.True(panel.Matches(giftCmd));
        giftCmd.PackedCells = [1];
        Assert.False(panel.Matches(giftCmd));

        panel.Revision++;
        panel.Counts = [0, 0, 0];
        var delta = TradePanel.Decode(panel.Encode(false), decoded);
        Assert.Equal(decoded.TraderKindDef, delta.TraderKindDef);
        Assert.Equal(decoded.TraderFactionName, delta.TraderFactionName);
        Assert.Equal(decoded.CanGift, delta.CanGift);
        Assert.Same(decoded.Rows, delta.Rows);
        Assert.Equal(panel.Counts, delta.Counts);
    }

    [Fact]
    public async Task RenameEditRoundTripsAndRequiresPawnControlPermission()
    {
        var edit = new ReplicaPawnEdit
        {
            Action = ReplicaPawnAction.Rename,
            Value = 2,
            DefName = "2\n橘白\n西湖曲\n橘白\n驯兽师"
        };
        using var w = new BinaryPackWriter();
        ReplicaPawnEdit.Write(w, edit);
        var r = new BinaryPackReader(w.ToArray());
        var roundTrip = ReplicaPawnEdit.Read(ref r);
        Assert.NotNull(roundTrip);
        Assert.Equal(ReplicaPawnAction.Rename, roundTrip!.Action);
        Assert.Equal(2, roundTrip.Value);
        Assert.Equal(edit.DefName, roundTrip.DefName);

        await using var server = InteractionServer();
        using var host = new Peer(server.BoundPort, "Host");
        using var viewer = new Peer(server.BoundPort, "Viewer");
        using var helper = new Peer(server.BoundPort, "Helper");
        await InteractionHome(host);
        await viewer.Wait<WelcomePacket>();
        await helper.Wait<WelcomePacket>();
        await Join(host, viewer, Rights.View);
        await Join(host, helper, Rights.View | Rights.ControlHostPawns);

        var cmd = new RemoteCommandPacket
        {
            SettlementKey = Home,
            RequestId = "rename-deny",
            Kind = RemoteCommandKind.EditPawn,
            PawnIds = [101],
            PawnEdit = edit
        };
        viewer.Send(cmd);
        Assert.False((await viewer.Wait<RemoteReplyPacket>(x => x.RequestId == "rename-deny")).Success);

        cmd.RequestId = "rename-allow";
        helper.Send(cmd);
        var forwarded = await host.Wait<RemoteCommandPacket>(x => x.RequestId == "rename-allow");
        Assert.Equal(ReplicaPawnAction.Rename, forwarded.PawnEdit?.Action);
        Assert.Equal(edit.DefName, forwarded.PawnEdit?.DefName);
    }

    [Fact]
    public void FogOfWarFilterStripsPawnHydrateAndFactionNameEvents()
    {
        var events = new List<MapDeltaEvent>
        {
            new() { Kind = MapDeltaEventKind.ColonyFactionName, Label = "琉璃王朝" },
            new() { Kind = MapDeltaEventKind.PawnScribeHydrate, ThingId = 77, IntValue = 1, Label = "AQID" },
            new() { Kind = MapDeltaEventKind.ThingSpawned, ThingId = 88, DefName = "Sandbags", CellX = 5, CellZ = 5 }
        };
        byte[] encoded = MapDeltaEvent.EncodeList(events);
        var roundTrip = MapDeltaEvent.DecodeList(encoded);
        Assert.Equal(3, roundTrip.Count);
        Assert.Equal(MapDeltaEventKind.ColonyFactionName, roundTrip[0].Kind);
        Assert.Equal("琉璃王朝", roundTrip[0].Label);
        Assert.Equal(MapDeltaEventKind.PawnScribeHydrate, roundTrip[1].Kind);
        Assert.Equal(77, roundTrip[1].ThingId);

        var source = new ReplicaDeltaBatchPacket { CustomDeltaBlob = encoded };
        var clipped = FogOfWarFilter.ClipDeltaBatch(
            source, new HashSet<int>(), [new FogOfWarFilter.ObserverPos(5f, 5f)], 15f, (_, _) => false);
        var remaining = MapDeltaEvent.DecodeList(clipped.CustomDeltaBlob);
        var only = Assert.Single(remaining);
        Assert.Equal(MapDeltaEventKind.ThingSpawned, only.Kind);
        Assert.Equal(88, only.ThingId);
    }
}
