using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaItemVisualsTests
{
    [Fact]
    public void ItemVisualsRoundTripWithStringInterning()
    {
        var visuals = new ReplicaItemVisuals();
        for (int i = 1; i <= 150; i++)
            visuals.Rows.Add(new ReplicaItemVisualRow(
                ThingId: 1000 + i,
                TexPath: i % 2 == 0 ? "Things/Item/Book/ResearchPaper_Industrial" : "Things/Item/Book/ResearchPaper_Medieval",
                GraphicKind: ReplicaItemVisuals.GraphicSingle,
                DrawSizeX: 0.9f,
                DrawSizeY: 0.9f,
                ColorRgba: i % 3 == 0 ? 0xFFD700FFu : 0u,
                StyleDef: i == 5 ? "Morbid_Book" : "",
                GraphicIndex: i == 5 ? 2 : -1,
                CustomTitle: $"Research Paper {i}"));

        using var w = new BinaryPackWriter();
        ReplicaItemVisuals.Write(w, visuals);
        Assert.True(w.Length < 6000, $"Expected compact interned payload, got {w.Length} bytes");

        var r = new BinaryPackReader(w.WrittenSpan);
        var decoded = ReplicaItemVisuals.Read(ref r);
        Assert.Equal(0, r.Remaining);
        Assert.Equal(visuals.Rows.Count, decoded.Rows.Count);
        Assert.Equal(visuals.Rows[0], decoded.Rows[0]);
        Assert.Equal(visuals.Rows[4], decoded.Rows[4]);
        Assert.Equal(visuals.Rows[149], decoded.Rows[149]);
    }

    [Fact]
    public void SnapshotTailSupportsItemVisualsWithAndWithoutPawnProfiles()
    {
        var visuals = new ReplicaItemVisuals();
        visuals.Rows.Add(new ReplicaItemVisualRow(42, "Things/Item/Book/Tech", ReplicaItemVisuals.GraphicSingle, 1f, 1f, CustomTitle: "Microelectronics"));

        var snapWithoutProfiles = new MapSnapshotData
        {
            SizeX = 2, SizeZ = 2, FogGrid = new byte[4], TerrainGrid = new ushort[4], RoofGrid = new ushort[4],
            ItemVisuals = visuals
        };
        var dec1 = MapSnapshotData.Decode(snapWithoutProfiles.Encode());
        Assert.NotNull(dec1.ItemVisuals);
        Assert.Equal(visuals.Rows, dec1.ItemVisuals!.Rows);

        var snapWithProfiles = new MapSnapshotData
        {
            SizeX = 2, SizeZ = 2, FogGrid = new byte[4], TerrainGrid = new ushort[4], RoofGrid = new ushort[4],
            ColonyStatus = new ReplicaColonyStatus
            {
                Pawns = new ReplicaPawns { Rows = { new ReplicaPawnDetails { PawnId = 7, Profile = [1, 2, 3, 4] } } }
            },
            ItemVisuals = visuals
        };
        var dec2 = MapSnapshotData.Decode(snapWithProfiles.Encode());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, dec2.ColonyStatus!.Pawns!.Rows.Single().Profile);
        Assert.Equal(visuals.Rows, dec2.ItemVisuals!.Rows);

        var clipped = FogOfWarFilter.ClipSnapshotForAttacker(snapWithProfiles, new HashSet<int>(), [new FogOfWarFilter.ObserverPos(1f, 1f)]);
        Assert.Null(clipped.ItemVisuals);
    }

    [Fact]
    public void ColonyExtrasMergesAndRoundTripsItemVisuals()
    {
        var v1 = new ReplicaItemVisuals();
        v1.Rows.Add(new ReplicaItemVisualRow(10, "Tex/A", ReplicaItemVisuals.GraphicSingle, CustomTitle: "A"));
        var v2 = new ReplicaItemVisuals();
        v2.Rows.Add(new ReplicaItemVisualRow(10, "Tex/B", ReplicaItemVisuals.GraphicSingle, CustomTitle: "B"));
        v2.Rows.Add(new ReplicaItemVisualRow(20, "Tex/C", ReplicaItemVisuals.GraphicMulti));

        var merged = ReplicaColonyExtras.Merge(new ReplicaColonyExtras { ItemVisuals = v1 }, new ReplicaColonyExtras { ItemVisuals = v2 });
        Assert.Equal(2, merged!.ItemVisuals!.Rows.Count);
        Assert.Equal("Tex/B", merged.ItemVisuals.Rows.Single(x => x.ThingId == 10).TexPath);

        var status = new ReplicaColonyStatus
        {
            Extras = new ReplicaColonyExtras
            {
                GlobalModStates = [new ReplicaGlobalModEntry("m.a", "{}"), new ReplicaGlobalModEntry("m.b", "{\"k\":1}")],
                ItemVisuals = merged.ItemVisuals
            }
        };
        using var w = new BinaryPackWriter();
        ReplicaColonyStatus.Write(w, status);
        var r = new BinaryPackReader(w.WrittenSpan);
        var decoded = ReplicaColonyStatus.Read(ref r);
        Assert.Equal(0, r.Remaining);
        Assert.Equal(2, decoded!.Extras!.GlobalModStates!.Count);
        Assert.Equal(2, decoded.Extras.ItemVisuals!.Rows.Count);
        Assert.Equal(["m.a", "m.b"], status.Extras.WrittenGlobalSchemas);
    }

    [Fact]
    public void InventoryStockEditAndGlobalModPermissionRoundTrip()
    {
        var edit = new ReplicaPawnEdit
        {
            Action = ReplicaPawnAction.InventoryStock,
            Value = 2,
            DefName = "PA_AmmoStock\nAmmo_556x45mmNATO_FMJ"
        };
        using var w = new BinaryPackWriter();
        ReplicaPawnEdit.Write(w, edit);
        var r = new BinaryPackReader(w.WrittenSpan);
        var decoded = ReplicaPawnEdit.Read(ref r)!;
        Assert.Equal(ReplicaPawnAction.InventoryStock, decoded.Action);
        Assert.Equal(2, decoded.Value);
        Assert.Equal(edit.DefName, decoded.DefName);

        Assert.True(ModSync.Allowed(ColonyPermissionFlags.DefaultCoopMember, ModTarget.Global));
        var cmd = ModSync.Command("stl_test", ModTarget.Global, 0, "Global", 0, "rimsphere.builtin.todolist:tasks", "{\"tasks\":[]}");
        Assert.True(ModSync.Valid(cmd));
    }
}
