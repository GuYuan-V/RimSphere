using RimSphere.Protocol;
using Xunit;
using static RimSphere.Protocol.ReplicaCargo;

namespace RimSphere.Tests;

public sealed class ReplicaCargoTests
{
    private static Row Item(int id, Kind type) =>
        new(id, type, 1, 1, "SomeDef", "IconDef", "标签", "钢铁 ×40", true, 1, 52, 83);

    private static CorpseLook Look(int id) => new(id, true, "Colonist", "白芍", 2, 10, "Female",
        "Female_Average_Normal", "Bob", 0xFADCEFFF, 0xCABBAAFF, 2, 3, true, 2, 282.5f);

    [Fact]
    public void InspectedCargoPreservesHostReadoutsAndMovement()
    {
        var body = new ReplicaPawnDetails { PawnId = 42 };
        body.Held.Add(new(1, ReplicaHeldSlot.Apparel, "Apparel_Shirt", "Cloth", 1, 70, 2, false));
        body.Conditions.Add(new(11, "MissingBodyPart", 12, 1, 17, -1, 0, false, true, ""));
        var rows = new[]
        {
            Item(4, Kind.Corpse) with { Corpse = Look(42), Detail = "死亡\n腐烂", Forbidden = false,
                Native = new(DeathTick: 785, RotProgress: 614234.5f, AgeTicks: 7000150040, Body: body) },
            Item(8, Kind.Packed) with { IconDef = "AmmoCrate", Native = new("Steel", 4) }
        };
        var batch = new ReplicaDeltaBatchPacket
        {
            HostTimeSpeed = 1, ColonyStatus = new() { Cargo = Page(1, 1, rows), Forecast = new("袭击", "详细信息", 1) },
            PawnDeltas = [new() { ThingId = 28, Flags = 8, WalkRoute = 0x6666661a }]
        };
        var reader = new BinaryPackReader(PacketRegistry.SerializePayload(batch));
        var result = ReplicaDeltaBatchPacket.Read(ref reader);
        Assert.Equal(0, reader.Remaining);
        Assert.Equal(rows, result.ColonyStatus!.Cargo!.Rows);
        Assert.Equal(batch.ColonyStatus.Forecast, result.ColonyStatus.Forecast);
        Assert.Equal(0x6666661au, result.PawnDeltas.Single().WalkRoute);
        var filter = new ReplicaReadoutFilter();
        filter.Trim(batch.ColonyStatus, false);
        filter.Trim(result.ColonyStatus, false);
        Assert.Null(result.ColonyStatus.Cargo);
    }

    [Fact]
    public void InspectedCargoRejectsInvalidBodiesAndPagesPastHugeModdedOnes()
    {
        var body = new ReplicaPawnDetails { PawnId = 42 };
        var item = Item(4, Kind.Corpse) with { Corpse = Look(42), Native = new(Body: body) };
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [item with { Corpse = Look(43) }]));
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [item with { Native = new(RotProgress: float.NaN) }]));
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [Item(1, Kind.Packed) with { Native = item.Native }]));
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [Item(2, Kind.Container) with { Native = new("Steel") }]));
        for (int i = 1; i <= 128; i++)
            body.Held.Add(new(i, ReplicaHeldSlot.Inventory, new string('木', 128), "", 1, 70, 2, false));
        var page = Page(1, 1, [item, Item(8, Kind.Packed)]);
        Assert.Equal(2, page.Rows.Count);
        Assert.Null(page.Rows[0].Native!.Body);
        Assert.Equal(item.Corpse, page.Rows[0].Corpse);
        body.Held.Add(body.Held[0]);
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [item]));
    }

    [Fact]
    public void SpecialItems_AreDisplayOnlyAndNeverExposedToAttacker()
    {
        var rows = Enum.GetValues<Kind>().Select((type, i) => Item(101 + i, type) with
        {
            Corpse = type == Kind.Corpse ? Look(42) : null,
            DrawColorRgba = type == Kind.Packed ? 0xDD1234FFu : 0
        }).ToArray();
        var page = Page(3, 1, rows);
        var snapshot = new MapSnapshotData
        {
            SizeX = 2, SizeZ = 2, FogGrid = new byte[4], TerrainGrid = new ushort[4], RoofGrid = new ushort[4],
            ColonyStatus = new() { Cargo = page }
        };
        var loaded = MapSnapshotData.Decode(snapshot.Encode());
        Assert.Empty(loaded.Things);
        Assert.Equal(rows, loaded.ColonyStatus!.Cargo!.Rows);
        var batch = new ReplicaDeltaBatchPacket { HostTimeSpeed = 0, ColonyStatus = snapshot.ColonyStatus };
        var update = Assert.IsType<ReplicaDeltaBatchPacket>(
            PacketRegistry.DeserializePayload(batch.Type, PacketRegistry.SerializePayload(batch)));
        Assert.Equal(rows, update.ColonyStatus!.Cargo!.Rows);
        var visible = new[] { new FogOfWarFilter.ObserverPos(1.5f, 1.5f) };
        Assert.Null(FogOfWarFilter.ClipSnapshotForAttacker(snapshot, new HashSet<int>(), visible).ColonyStatus);
        Assert.Null(FogOfWarFilter.ClipDeltaBatch(batch, new HashSet<int>(), visible).ColonyStatus);
    }

    [Fact]
    public void AppearanceTailPreservesLegacyCargoRowsAndWalkRoutes()
    {
        var old = Item(25, Kind.Corpse);
        var visual = old with { Corpse = Look(21) };
        var batch = new ReplicaDeltaBatchPacket
        {
            HostTimeSpeed = 1, ColonyStatus = new() { Cargo = Page(3, 1, [old]) },
            PawnDeltas = [new() { ThingId = 28, Flags = 8, WalkRoute = 0x6666661a }]
        };
        static byte[] Bytes(ReplicaDeltaBatchPacket batch) => PacketRegistry.SerializePayload(batch);
        static ReplicaDeltaBatchPacket Decode(byte[] bytes)
        {
            var r = new BinaryPackReader(bytes);
            var result = ReplicaDeltaBatchPacket.Read(ref r);
            Assert.Equal(0, r.Remaining);
            return result;
        }
        var legacy = Bytes(batch);
        Assert.Null(Decode(legacy).ColonyStatus!.Cargo!.Rows.Single().Corpse);
        Assert.Equal(0x6666661au, Decode(legacy).PawnDeltas.Single().WalkRoute);
        batch.ColonyStatus.Cargo = Page(3, 1, [visual]);
        byte[] extended = Bytes(batch);
        int baseLength = legacy.Length - 6; // One route marker, index and 4-byte route.
        Assert.Equal(legacy[..baseLength], extended[..baseLength]);
        Assert.Equal(0x71, legacy[baseLength]);
        Assert.Equal(0x74, extended[baseLength]);
        Assert.Equal(legacy[baseLength..], extended[^6..]);
        Assert.Equal(visual, Decode(extended).ColonyStatus!.Cargo!.Rows.Single());
        Assert.Equal(0x6666661au, Decode(extended).PawnDeltas.Single().WalkRoute);
        Assert.Throws<InvalidDataException>(() => Decode(extended[..^7]));
        extended[baseLength + 2]++; // Appearance with an id not present on this page.
        Assert.Throws<InvalidDataException>(() => Decode(extended));
    }

    [Fact]
    public void AppearanceDataCountsTowardsPageLimitAndRejectsUnsafeValues()
    {
        var rows = Enumerable.Range(1, MaxRows).Select(i => Item(i, Kind.Corpse) with
            { Corpse = Look(i + 1000) with { Name = new string('木', 179) } }).ToArray();
        var page = Page(1, 1, rows);
        Assert.InRange(page.Rows.Count, 1, MaxRows - 1);
        Assert.Equal(page.Rows.Count + 1, page.Next);
        using var w = new BinaryPackWriter();
        ReplicaColonyStatus.Write(w, new() { Cargo = page });
        Assert.InRange(w.Length, 1, MaxBytes + 64);
        var r = new BinaryPackReader(w.WrittenSpan);
        Assert.Equal(page.Rows, ReplicaColonyStatus.Read(ref r)!.Cargo!.Rows);
        Assert.Equal(0, r.Remaining);
        var corpse = rows[0];
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [corpse with { Type = Kind.Container }]));
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [corpse with { Corpse = Look(1) with { Angle = float.NaN } }]));
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [corpse with { Corpse = Look(1) with { RotStage = 3 } }]));
    }

    [Fact]
    public void CrowdedFrameDefersWholePageInsteadOfRemovingColonistAppearance()
    {
        var corpse = Item(17, Kind.Corpse) with { Corpse = Look(12) with { Name = new string('木', 179) } };
        var batch = new ReplicaDeltaBatchPacket
        {
            ColonyStatus = new() { Cargo = Page(92, 1, [corpse]) },
            CustomDeltaBlob = new byte[ProtocolConstants.MaxBulkPayloadBytes - 260]
        };
        var payload = PacketRegistry.SerializePayload(batch);
        Assert.True(payload.Length <= ProtocolConstants.MaxBulkPayloadBytes);
        var decoded = Assert.IsType<ReplicaDeltaBatchPacket>(PacketRegistry.DeserializePayload(batch.Type, payload));
        Assert.Null(decoded.ColonyStatus!.Cargo);
        Assert.Equal(corpse, Assert.Single(batch.ColonyStatus.Cargo!.Rows));
    }

    [Fact]
    public void LargeContainers_PagesResumeOnExactNextItem()
    {
        var items = Enumerable.Range(1, 150).Select(i =>
            Item(100 * i, Kind.Container) with { Detail = new string('木', 1900) }).ToArray();
        int cursor = 1, consumed = 0;
        do
        {
            var page = Page(1 + consumed, cursor, items.Skip(consumed));
            using var w = new BinaryPackWriter();
            Write(w, page);
            Assert.InRange(w.Length, 1, MaxBytes + 32);
            var r = new BinaryPackReader(w.WrittenSpan);
            var decoded = Read(ref r)!;
            Assert.Equal(cursor, decoded.First);
            Assert.NotEmpty(decoded.Rows);
            Assert.Equal(items.Skip(consumed).Take(decoded.Rows.Count), decoded.Rows);
            consumed += decoded.Rows.Count;
            cursor = decoded.Next;
        } while (cursor != 1);
        Assert.Equal(items.Length, consumed);
    }

    [Fact]
    public void OmittedCargoIsNotAFullClear()
    {
        using var w = new BinaryPackWriter();
        Write(w, null);
        Write(w, Page(9, 1, []));
        var reader = new BinaryPackReader(w.WrittenSpan);
        Assert.Null(Read(ref reader));
        var clear = Read(ref reader)!;
        Assert.Empty(clear.Rows);
        Assert.Equal(int.MaxValue, clear.Last);
    }

    [Fact]
    public void RejectsBadCountKindOrIdentityAndTruncatedRows()
    {
        var row = Item(3, Kind.Packed);
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [row, row]));
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [row with { Type = (Kind)255 }]));
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [row with { Count = -1 }]));
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [row with { Detail = new string('A', 2049) }]));
        using var w = new BinaryPackWriter();
        Write(w, Page(1, 1, [row]));
        Assert.Throws<InvalidDataException>(() => Decode(w.ToArray()[..^1]));
        static void Decode(byte[] data)
        {
            var r = new BinaryPackReader(data);
            Read(ref r);
        }
    }

    [Fact]
    public void NegativeDeathTickAndCorpseStoryRoundTrip()
    {
        var row = Item(7, Kind.Corpse) with
        {
            Corpse = Look(99),
            Native = new(DeathTick: -7680000, RotProgress: 1200f, AgeTicks: 150000000),
            Story = new("ChildhoodTest", "AdulthoodTest", "程序员", ["HaulUrgentlyDesignation", "Strip"])
        };
        var batch = new ReplicaDeltaBatchPacket
        {
            HostTimeSpeed = 1,
            ColonyStatus = new() { Cargo = Page(5, 1, [row]) },
            PawnDeltas = [new() { ThingId = 28, Flags = 8, WalkRoute = 0x6666661a }]
        };
        var reader = new BinaryPackReader(PacketRegistry.SerializePayload(batch));
        var decoded = ReplicaDeltaBatchPacket.Read(ref reader);
        Assert.Equal(0, reader.Remaining);
        var got = Assert.Single(decoded.ColonyStatus!.Cargo!.Rows);
        Assert.Equal(-7680000, got.Native!.DeathTick);
        Assert.Equal(row.Story, got.Story);
        Assert.Equal(0x6666661au, decoded.PawnDeltas.Single().WalkRoute);
        Assert.Throws<InvalidDataException>(() => Page(1, 1, [Item(1, Kind.Packed) with { Story = new("Child") }]));
    }
}
