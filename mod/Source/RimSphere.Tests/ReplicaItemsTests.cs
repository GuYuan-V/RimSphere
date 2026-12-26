using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaItemsTests
{
    private static ReplicaItems.Row Ground(int id) =>
        new(id, "Weapon_Melee", "Steel", 1, 1, 2, 1, 87, ReplicaItems.WithQuality(0x09, 5));

    private static ReplicaDeltaBatchPacket Batch(ReplicaItems page) =>
        new() { ColonyStatus = new() { Items = page }, HostTimeSpeed = 0 };

    private static ReplicaItems RoundTrip(ReplicaItems page)
    {
        var batch = Batch(page);
        var wire = PacketRegistry.SerializePayload(batch);
        Assert.InRange(wire.Length, 1, ReplicaItems.MaxPageBytes + 512);
        var result = Assert.IsType<ReplicaDeltaBatchPacket>(PacketRegistry.DeserializePayload(batch.Type, wire));
        return result.ColonyStatus!.Items!;
    }

    [Fact]
    public void SnapshotAndPausedItemCorrections_KeepSeparateStacksAtOneShelf()
    {
        var a = Ground(2714);
        var b = Ground(2730) with { Def = "Silver", Stuff = "", Count = 452, Flags = 0, HitPoints = -1 };
        var page = ReplicaItems.Pack(1, 1, [a, b]);
        var snapshot = new MapSnapshotData
        {
            SizeX = 2, SizeZ = 2, TerrainGrid = new ushort[4], RoofGrid = new ushort[4], FogGrid = new byte[4],
            ColonyStatus = new() { Items = page }
        };
        var items = MapSnapshotData.Decode(snapshot.Encode()).ColonyStatus!.Items!;
        Assert.Equal(new[] { a, b }, items.Unpack());
        var moved = a with { X = 0, Z = 0, Rotation = 3, HitPoints = 52, Flags = ReplicaItems.WithQuality(8, 6) };
        var merged = b with { Count = 700 };
        var latest = RoundTrip(ReplicaItems.Pack(2, 1, [moved, merged]));
        Assert.True(latest.TryTake(items.Revision, 2, 2, out var rows));
        Assert.Equal(new[] { moved, merged }, rows);
        Assert.False(latest.TryTake(2, 2, 2, out _));
        Assert.False(items.TryTake(2, 2, 2, out _));
        Assert.False(items.TryTake(0, 1, 1, out _));
        Assert.True(RoundTrip(ReplicaItems.Pack(3, 1, [])).TryTake(2, 2, 2, out var empty));
        Assert.Empty(empty);
    }

    [Fact]
    public void LargeGroundIndex_UsesIndependentPagesAndNeverDeletesAnotherPage()
    {
        var all = Enumerable.Range(1, 5000).Select(n => Ground(n * 3)).ToArray();
        var first = RoundTrip(ReplicaItems.Pack(1, 1, all));
        Assert.Equal(ReplicaItems.MaxRows, first.Count);
        Assert.True(first.Covers(1));
        Assert.True(first.Covers(all[first.Count].Id - 1));
        Assert.False(first.Covers(all[first.Count].Id));
        var second = RoundTrip(ReplicaItems.Pack(2, first.NextId, all.Skip(first.Count)));
        var third = RoundTrip(ReplicaItems.Pack(3, second.NextId, all.Skip(first.Count + second.Count)));
        Assert.Equal(1, third.NextId);
        Assert.Equal(all, first.Unpack().Concat(second.Unpack()).Concat(third.Unpack()));
        var retained = ReplicaCatchUp.Merge([Batch(first), Batch(second), Batch(third)]).ColonyStatus!.Items!;
        Assert.False(retained.Covers(all[0].Id));
        Assert.True(retained.Covers(int.MaxValue));
        var correction = RoundTrip(ReplicaItems.Pack(4, retained.NextId, all.Skip(1)));
        Assert.True(correction.Covers(all[0].Id));
        Assert.DoesNotContain(correction.Unpack(), x => x.Id == all[0].Id);
    }

    [Fact]
    public void LongModNames_PageStopsBeforeByteCapAndNextPageCanResumeWithoutSharedState()
    {
        var all = Enumerable.Range(1, 120).Select(i => Ground(i) with { Def = new string('定', 180) + i }).ToArray();
        var page = RoundTrip(ReplicaItems.Pack(1, 1, all));
        Assert.InRange(page.Count, 1, all.Length - 1);
        var frame = FrameCodec.Encode(Batch(page));
        Assert.True(frame.RawPayloadBytes < ProtocolConstants.MaxBulkPayloadBytes);
        var next = RoundTrip(ReplicaItems.Pack(2, page.NextId, all.Skip(page.Count)));
        Assert.Equal(all[page.Count], next.Unpack()[0]);
    }

    [Fact]
    public void SpawnFlags_KeepQualityDistinctFromNoneAndPreserveFactionAndForbidden()
    {
        for (int level = -1; level <= 6; level++)
        {
            byte flags = ReplicaItems.WithQuality(0x09, level);
            Assert.Equal(0x09, flags & 0x0F);
            var blob = MapDeltaEvent.EncodeList([new MapDeltaEvent { Kind = MapDeltaEventKind.ThingSpawned, Flags = flags }]);
            Assert.Equal(level, ReplicaItems.Quality(Assert.Single(MapDeltaEvent.DecodeList(blob)).Flags));
        }
    }

    [Fact]
    public void HostileViewsNeverReceiveFriendlyItemPages()
    {
        var page = ReplicaItems.Pack(1, 1, [Ground(1)]);
        var snapshot = new MapSnapshotData
        {
            SizeX = 1, SizeZ = 1, TerrainGrid = [0], RoofGrid = [0], FogGrid = [0], ColonyStatus = new() { Items = page }
        };
        var observers = new[] { new FogOfWarFilter.ObserverPos(0.5f, 0.5f) };
        Assert.Null(FogOfWarFilter.ClipSnapshotForAttacker(snapshot, new HashSet<int>(), observers).ColonyStatus);
        Assert.Null(FogOfWarFilter.ClipDeltaBatch(Batch(page), new HashSet<int>(), observers).ColonyStatus);
    }

    [Fact]
    public void InvalidRowsAndTruncationCannotTriggerRemoval()
    {
        Assert.Throws<InvalidDataException>(() => ReplicaItems.Pack(1, 1, [Ground(1), Ground(1)]));
        Assert.Throws<InvalidDataException>(() => ReplicaItems.Pack(1, 1, [Ground(1) with { Count = 0 }]));
        Assert.Throws<InvalidDataException>(() => ReplicaItems.Pack(1, 1, [Ground(1) with { Rotation = 4 }]));
        using var w = new BinaryPackWriter();
        ReplicaItems.Write(w, ReplicaItems.Pack(1, 1, [Ground(1)]));
        Assert.Throws<InvalidDataException>(() => Decode(w.ToArray()[..^1]));
        var malformed = w.ToArray();
        malformed[^1] = 0xff;
        Assert.Throws<InvalidDataException>(() => Decode(malformed));

        static void Decode(byte[] data)
        {
            var r = new BinaryPackReader(data);
            ReplicaItems.Read(ref r)!.TryTake(0, 2, 2, out _);
        }
    }
}
