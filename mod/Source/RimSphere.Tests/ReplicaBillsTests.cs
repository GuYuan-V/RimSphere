using RimSphere.Protocol;
using Xunit;
using static RimSphere.Protocol.ReplicaBills;

namespace RimSphere.Tests;

public sealed class ReplicaBillsTests
{
    private static Row Sample(int id = 1) => new(id, "MakeShirt", Options.Suspended | Options.PauseWhenSatisfied,
        Repeat.Target, 4, 12, 7, 45.5f, 5029, 4, 16, Store.Specific, -7, 405, new(.4f, .95f), new(2, 5),
        "夏装", new(["Cloth", "Devilstrand"], ["AllowRotten"], new(.15f, .78f), new(0, 6)));

    [Fact]
    public void WorktableStateRoundTrips_PreservingOrderingAndFilters()
    {
        Row[] rows = [Sample(104), Sample(98) with { Worker = -2, Mode = Repeat.Forever }, Sample(55)];
        var data = Encode(rows);
        var snapshot = new MapSnapshotData
        {
            SizeX = 1, SizeZ = 1, FogGrid = [0], TerrainGrid = [0], RoofGrid = [0],
            ColonyStatus = new() { Bills = new() { Tables = { new(37, 4, "req", data) } } }
        };
        var table = Assert.Single(MapSnapshotData.Decode(snapshot.Encode()).ColonyStatus!.Bills!.Tables);
        Assert.Equal("req", table.AcceptedRequest);
        var decoded = Decode(table.Data);
        Assert.Equal(new[] {104, 98, 55}, decoded.Select(x => x.Id));
        Assert.True(decoded[0].Has(Options.Suspended));
        Assert.Equal(5029, decoded[0].Worker);
        Assert.Equal(new[] { "Cloth", "Devilstrand" }, decoded[1].Filter.Allowed);
        Assert.Equal(-7, decoded[2].OutputId);
        Assert.Equal(rows[2].Filter.HitPoints, decoded[2].Filter.HitPoints);
        Assert.Equal(data, Encode(decoded));
        Assert.Null(FogOfWarFilter.ClipSnapshotForAttacker(snapshot, new HashSet<int>(), []).ColonyStatus);
    }

    [Fact]
    public void RemoteEdit_DistinguishesReorderDeleteAndAddWithTemporaryId()
    {
        var packet = new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditBill, RequestId = "add", SettlementKey = "base",
            BillEdit = new() { ThingId = 7, BaseRevision = 11, Data = Encode([Sample(3), Sample(-1), Sample(2)]) }
        };
        var read = Assert.IsType<RemoteCommandPacket>(PacketRegistry.DeserializePayload(packet.Type,
            PacketRegistry.SerializePayload(packet))).BillEdit!;
        Assert.Equal(7, read.ThingId);
        Assert.Equal(new[] { 3, -1, 2 }, Decode(read.Data, true).Select(r => r.Id));
        Assert.Throws<InvalidDataException>(() => Decode(read.Data));
        Assert.Empty(Decode(Encode([])));
    }

    [Fact]
    public void DuplicateOrConcurrentCommandsCannotReplaceANewerTable()
    {
        var old = new Table(5, 12, "", Encode([Sample()]));
        var edit = new ReplicaBillEdit { ThingId = 5, BaseRevision = 12, Data = Encode([]) };
        Assert.Equal(ReplicaBillEdit.Result.Apply, edit.Check(old, "delete"));
        var changed = new Table(5, 13, "delete", edit.Data);
        Assert.Equal(ReplicaBillEdit.Result.Duplicate, edit.Check(changed, "delete"));
        Assert.Equal(ReplicaBillEdit.Result.Outdated, edit.Check(changed, "other-player"));
        Assert.Equal(ReplicaBillEdit.Result.Outdated, edit.Check(old with { ThingId = 6 }, "delete"));
    }

    [Fact]
    public void InvalidRequestsAreRejectedBeforeMutation()
    {
        Assert.Throws<InvalidDataException>(() => Encode([Sample(), Sample()]));
        Assert.Throws<InvalidDataException>(() => Encode([Sample() with { Radius = float.NaN }]));
        Assert.Throws<InvalidDataException>(() => Encode([Sample() with { MaxSkill = 21 }]));
        Assert.Throws<InvalidDataException>(() => Encode([Sample() with { Quality = new(4, 3) }]));
        Assert.Throws<InvalidDataException>(() => Encode([Sample() with { OutputId = 0 }]));
        Assert.Throws<InvalidDataException>(() => Decode(Encode([Sample()])[..^1]));
        Assert.Throws<InvalidDataException>(() => Decode([0, 1]));
        Assert.Throws<InvalidDataException>(() => Decode([MaxBills + 1]));
    }

    [Fact]
    public void ModRecipeAndIngredientNamesRoundTripWithoutMatchingVanillaNames()
    {
        Row custom = Sample() with
        {
            Recipe = "FFF_TestRecipe", Filter = Sample().Filter with
            {
                Allowed = ["ABC_Stone", "MyMod_Category_Metal"],
                BlockedSpecial = ["CustomFilter_Example"]
            }
        };
        var received = Assert.Single(Decode(Encode([custom])));
        Assert.True(custom.SameSettings(received));
        Assert.False(custom.SameSettings(received with { Recipe = "MakeShirt" }));
        Assert.False(custom.SameSettings(received with { Filter = received.Filter with { BlockedSpecial = [] } }));
        Assert.False(custom.SameSettings(received with { Filter = received.Filter with { Quality = new(1, 4) } }));
    }

    [Fact]
    public void ModOnlySettingsSurviveEditsToOtherRowsAndCannotBeReplaced()
    {
        Row locked = Sample(10) with { Flags = Options.HostOnly, Recipe = "Custom_Bill" };
        Row other = Sample(20);
        Row[] baseline = Decode(Encode([locked, other]));
        Assert.True(PreservesHostRows(baseline, [locked, other with { Target = 20 }, Sample(-1)]));
        Assert.True(PreservesHostRows(baseline, [locked]));
        Assert.False(PreservesHostRows(baseline, [other]));
        Assert.False(PreservesHostRows(baseline, [other, locked]));
        Assert.False(PreservesHostRows(baseline, [locked with { Flags = 0 }, other]));
        Assert.False(PreservesHostRows(baseline, [locked with { Times = 999 }, other]));
        Assert.False(PreservesHostRows(baseline, [locked with { Filter = locked.Filter with { Allowed = [] } }]));
        Assert.False(PreservesHostRows([other], [locked]));
        Assert.Throws<InvalidDataException>(() => Encode([locked with { Id = -1 }]));
        Assert.Throws<InvalidDataException>(() => Encode([other with { Flags = (Options)128 }]));
    }

    [Fact]
    public void QueueRespectsEncodingAndPageLimits()
    {
        var names = Enumerable.Range(0, 1500).Select(i => $"Example_Mod_Ingredient_{i:0000}").ToArray();
        var row = Sample() with { Filter = Sample().Filter with { Allowed = names } };
        byte[] full = Encode(Enumerable.Range(1, MaxBills).Select(id => row with { Id = id }).ToArray());
        Assert.InRange(full.Length, 1, MaxTableBytes);
        Assert.Equal(names, Decode(full)[^1].Filter.Allowed);
        using var w = new BinaryPackWriter();
        Assert.Throws<InvalidDataException>(() => Write(w,
            new() { Tables = { new(1, 1, "", new byte[MaxTableBytes]), new(2, 1, "", new byte[MaxTableBytes]) } }));
    }

    private static string[] CatalogNames(int count) => Enumerable.Range(0,count)
        .Select(i => $"Item_{i:00000}_ModdedIngredient_{i * 33461L:X}").ToArray();

    [Fact]
    public void IngredientCatalogDoesNotChangeExistingTables()
    {
        var names = CatalogNames(1200);
        Row[] rows = [Sample(), Sample(2) with { Filter = Sample().Filter with { Allowed = names } }];
        // The old form works even when the supplied catalog is unrelated to these names.
        var old = Encode(rows);
        Assert.Equal(old, Encode(rows, new IngredientCatalog(["Wood"])));
        Assert.Equal(old, Encode(Decode(old, new IngredientCatalog(names))));
    }

    [Fact]
    public void LargeIngredientSetsSurviveFullQueueAndGuestEditWithoutRaisingLimits()
    {
        var names = CatalogNames(21003);
        var owner = new IngredientCatalog(names);
        var guest = new IngredientCatalog(names.Reverse());
        Row[] queue = Enumerable.Range(1, MaxBills).Select(i => Sample(i) with
        {
            Filter = Sample().Filter with { Allowed = names[i..(i + 6079)] }
        }).ToArray();
        Assert.Throws<InvalidDataException>(() => Encode([queue[0]]));
        byte[] data = Encode(queue, owner);
        Assert.InRange(data.Length, 1, 48 * 1024);
        var delta = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "home", Sequence = 1, HostTimeSpeed = 1, HostTicksGame = 5, HostFrameMs = 1,
            ColonyStatus = new() { Bills = new() { Tables = { new(51, 11, "", data) } } }
        };
        var status = Assert.IsType<ReplicaDeltaBatchPacket>(PacketRegistry.DeserializePayload(
            delta.Type, PacketRegistry.SerializePayload(delta))).ColonyStatus!;
        var table = Assert.Single(status.Bills!.Tables);
        var visible = Decode(table.Data, guest);
        Assert.True(visible.Zip(queue, (a,b) => a.SameSettings(b)).All(b => b));
        Assert.Equal(data, Encode(visible, guest));
        visible[0] = visible[0] with { Times = 23, Filter = visible[0].Filter with { Allowed = names[2..6080] } };
        visible[^1] = visible[^1] with { Id = -1 };
        var command = new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditBill, SettlementKey = "home", RequestId = "edit",
            BillEdit = new() { ThingId = 51, BaseRevision = 11, Data = Encode(visible, guest) }
        };
        var edit = Assert.IsType<RemoteCommandPacket>(PacketRegistry.DeserializePayload(
            command.Type, PacketRegistry.SerializePayload(command))).BillEdit!;
        Assert.Equal(ReplicaBillEdit.Result.Apply, edit.Check(table, "edit"));
        Assert.Throws<InvalidDataException>(() => Decode(edit.Data, owner));
        var result = Decode(edit.Data, owner, editing: true);
        Assert.True(visible.Zip(result, (a,b) => a.SameSettings(b)).All(b => b));
        Assert.Equal(ReplicaBillEdit.Result.Outdated, edit.Check(table with { Revision = 12 }, "edit"));
    }

    [Fact]
    public void CatalogSelectionRejectsDifferentNamesAndMalformedBits()
    {
        var names = CatalogNames(17431);
        var catalog = new IngredientCatalog(names);
        var row = Sample() with { Filter = Sample().Filter with { Allowed = names, BlockedSpecial = [] } };
        var data = Encode([row], catalog);
        Assert.True(row.SameSettings(Assert.Single(Decode(data, catalog))));
        Assert.Throws<InvalidDataException>(() => Decode(data));
        Assert.Throws<InvalidDataException>(() => Decode(data, new IngredientCatalog(names.Skip(1).Append("Extra"))));
        Assert.Throws<InvalidDataException>(() => Encode([row], new IngredientCatalog(names.Skip(1))));
        Assert.Throws<InvalidDataException>(() => Decode(data[..^1], catalog));
        Assert.Throws<InvalidDataException>(() => Decode([..data,0], catalog));
        byte[] padded = data.ToArray();
        padded[^2] |= 0x80; // unused bit immediately before the zero blocked-name count
        Assert.Throws<InvalidDataException>(() => Decode(padded, catalog));
        foreach (string[] invalid in new[] { names.Reverse().ToArray(), names.Append(names[^1]).ToArray() })
            Assert.Throws<InvalidDataException>(() => Encode([row with { Filter = row.Filter with { Allowed = invalid } }], catalog));
    }

    [Fact]
    public void CombinedOverflowKeepsRepeatedRangesAndHostOnlyProtection()
    {
        var names = CatalogNames(2200);
        var catalog = new IngredientCatalog(names);
        var a = Sample(31) with { Flags = Options.HostOnly, Filter = Sample().Filter with { Allowed = names[..1200] } };
        var b = Sample(32) with { Filter = Sample().Filter with { Allowed = names[1000..] } };
        var c = b with { Id = 33, Filter = b.Filter with { Quality = new(2,3) } };
        Assert.NotEmpty(Encode([a]));
        Assert.NotEmpty(Encode([b]));
        Assert.Throws<InvalidDataException>(() => Encode([a,b,c]));
        var decoded = Decode(Encode([a,b,c], catalog), catalog);
        Assert.True(PreservesHostRows([a,b,c], decoded));
        Assert.True(decoded[1].SameSettings(b));
        Assert.True(decoded[2].SameSettings(c));
        Assert.False(PreservesHostRows(decoded, [a with { Filter = b.Filter },b,c]));
    }
}
