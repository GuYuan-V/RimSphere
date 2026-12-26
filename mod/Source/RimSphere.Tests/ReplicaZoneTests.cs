using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaZoneTests
{
    private static ReplicaZones.Layer Sample() => new(250, 250, Enumerable.Range(0, 62500).ToArray(),
        [2, 3, 4, 250, 251, 62499], [0, 1, 625],
        [
            new(11, "水稻田", unchecked((int)0xAA45BC22), false, true, "Plant_Rice", true, false, 0, [2, 3, 252]),
            new(15, "储存区 1", 0x01020304, true, false, "", false, false, 5, [10, 11, 260, 261])
        ]);

    [Fact]
    public void ColonyStatus_PreservesAreasAndNativeZones_AndCompressesLargeRuns()
    {
        var expected = Sample();
        var packet = ReplicaZones.Pack(expected);
        using var w = new BinaryPackWriter();
        ReplicaColonyStatus.Write(w, new ReplicaColonyStatus { Zones = packet });
        Assert.True(w.Length < 160, $"Encoded {w.Length} bytes for a full-map home area.");

        var r = new BinaryPackReader(w.WrittenSpan);
        var read = ReplicaColonyStatus.Read(ref r)!.Zones!;
        Assert.True(packet.SameAs(read));
        Assert.True(read.Fits(250, 250));
        Assert.False(read.Fits(249, 250));
        Assert.Equal(0, r.Remaining);
        var actual = read.Unpack();
        Assert.Equal(expected.Home, actual.Home);
        Assert.Equal(expected.BuildRoof, actual.BuildRoof);
        Assert.Equal(expected.NoRoof, actual.NoRoof);
        Assert.Equal(2, actual.Zones.Length);
        for (int i = 0; i < 2; i++)
        {
            var row = actual.Zones[i];
            Assert.Equal(expected.Zones[i].Cells, row.Cells);
            Assert.Equal(expected.Zones[i] with { Cells = row.Cells }, row);
        }
    }

    [Fact]
    public void IdenticalReplayIsRecognized_ButMovesAndPlantChangesAreNot()
    {
        var sample = Sample();
        var packet = ReplicaZones.Pack(sample);
        Assert.True(packet.SameAs(ReplicaZones.Pack(Sample())));
        Assert.False(packet.SameAs(ReplicaZones.Pack(sample with { NoRoof = [0, 1, 626] })));
        var first = sample.Zones[0];
        sample.Zones[0] = first with { Plant = "Plant_Potato" };
        Assert.False(packet.SameAs(ReplicaZones.Pack(sample)));
        sample.Zones[0] = first with { Cells = [3, 4, 253] };
        Assert.False(packet.SameAs(ReplicaZones.Pack(sample)));
    }

    [Fact]
    public void EmptyMapClearsZones_AbsentUpdateDoesNot()
    {
        using var w = new BinaryPackWriter();
        ReplicaZones.Write(w, null);
        ReplicaZones.Write(w, ReplicaZones.Pack(new(250, 250, [], [], [], [])));
        var r = new BinaryPackReader(w.WrittenSpan);
        Assert.Null(ReplicaZones.Read(ref r));
        var clear = ReplicaZones.Read(ref r)!.Unpack();
        Assert.Empty(clear.Zones);
        Assert.Empty(clear.Home);
        Assert.Equal(0, r.Remaining);
    }

    [Fact]
    public void InvalidCellOrderBoundsOverlapAndIdReuseAreRejected()
    {
        var sample = Sample();
        Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(sample with { Home = [2, 1] }));
        Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(sample with { Home = [62499, 62500] }));
        var stock = sample.Zones[1];
        sample.Zones[1] = stock with { Cells = [2, 3, 4] };
        Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(sample));
        sample.Zones[1] = stock with { Id = 11 };
        Assert.Throws<InvalidDataException>(() => ReplicaZones.Pack(sample));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 2)]
    [InlineData(0, 3)]
    [InlineData(4, 1)]
    public void InvalidRunIsRejectedBeforeApplyingAnyCells(int gap, int length)
    {
        using var w = new BinaryPackWriter();
        // A 2x2 grid with a home area claiming two cells.
        w.WriteBytes([2, 0, 2, 0, 2, (byte)gap, (byte)length, 0, 0, 0]);
        var r = new BinaryPackReader(w.WrittenSpan);
        var zones = ReplicaZones.Read(ref r)!;
        Assert.Throws<InvalidDataException>(() => zones.Unpack());
    }
}
