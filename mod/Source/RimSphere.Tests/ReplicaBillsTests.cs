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
}
