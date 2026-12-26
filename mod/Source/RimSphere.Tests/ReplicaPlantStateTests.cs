using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaPlantStateTests
{
    [Theory]
    [InlineData(0f, true)]
    [InlineData(0.0001f, false)]
    [InlineData(0.478123f, true)]
    [InlineData(0.79001f, false)]
    [InlineData(0.99905f, false)]
    [InlineData(1f, false)]
    [InlineData(1f, true)]
    public void SnapshotAndSpawnKeepExactGrowthAndCultivation(float growth, bool sown)
    {
        int marker = ReplicaPlantState.Pack(growth, sown);
        Assert.True(marker < 0);
        var map = new MapSnapshotData
        {
            SizeX = 1, SizeZ = 1, TerrainGrid = [0], RoofGrid = [0], FogGrid = [0],
            Things = [new() { ThingId = 22, StackCount = marker }, new() { ThingId = 24, StackCount = 75 }]
        };
        var things = MapSnapshotData.Decode(map.Encode()).Things;
        Assert.Equal(75, things[1].StackCount);
        var wire = MapDeltaEvent.EncodeList([new() { Kind = MapDeltaEventKind.ThingSpawned, IntValue = marker }]);
        var spawned = Assert.Single(MapDeltaEvent.DecodeList(wire));
        foreach (int value in new[] { things[0].StackCount, spawned.IntValue })
        {
            Assert.True(ReplicaPlantState.TryUnpack(value, out var decoded, out var cultivated));
            Assert.Equal(growth, decoded);
            Assert.Equal(sown, cultivated);
        }
    }

    [Fact]
    public void MatureGroundCoverUsesOneByteAndLegacyCountsAreIgnored()
    {
        using var writer = new BinaryPackWriter();
        writer.WriteVarInt32(ReplicaPlantState.Pack(1, false));
        Assert.Equal(1, writer.Length);
        foreach (int value in new[] { 0, 1, 75, int.MinValue, ReplicaPlantState.Pack(float.NaN, false) })
            Assert.False(ReplicaPlantState.TryUnpack(value, out _, out _));
    }

    [Fact]
    public void SmallGrowthChangesAreLocalUnlessAppearanceChanges()
    {
        static int Stage(float g, bool harvest = false) => ReplicaPlantState.VisualStage(g, harvest);
        Assert.Equal(Stage(0.751f), Stage(0.757f));
        Assert.NotEqual(Stage(0.751f), Stage(0.757f, true));
        Assert.NotEqual(Stage(0f), Stage(0.0001f));
        Assert.NotEqual(Stage(0.999f), Stage(0.99901f));
        Assert.NotEqual(Stage(0.751f), Stage(0.781f));
    }
}
