using RimSphere.Protocol;
using Xunit;
using Row = RimSphere.Protocol.ReplicaTurrets.Row;

namespace RimSphere.Tests;

public sealed class ComponentSyncTests
{
    private static ReplicaFields RoundTrip(ReplicaFields fields)
    {
        using var writer = new BinaryPackWriter();
        ReplicaFields.Write(writer, fields);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var copy = ReplicaFields.Read(ref reader);
        Assert.Equal(0, reader.Remaining);
        return copy!;
    }

    [Fact]
    public void ScalarBitsAndOwnerSurviveTransfer()
    {
        var rows = new ReplicaFields();
        rows.Components.Add(new(42, 0, 2, long.MinValue, [BitConverter.SingleToInt32Bits(4.5f), -1, 0]));
        rows.Components.Add(new(44, 90, 1, long.MaxValue, [5, 1]));
        Assert.Equivalent(rows, RoundTrip(rows), strict: true);
    }

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(10, -1, 1)]
    [InlineData(10, 10, 1)]
    [InlineData(10, 0, 0)]
    [InlineData(10, 0, 13)]
    public void RejectUnsupportedRows(int id, int owner, int count)
    {
        var layer = new ReplicaFields();
        layer.Components.Add(new(id, owner, 1, 42, new int[count]));
        Assert.Throws<InvalidDataException>(() => RoundTrip(layer));
    }

    [Fact]
    public void LoadingKeepsChangesToDifferentTurretsAndRespectsClears()
    {
        static Row Turret(int id, ushort angle) => new(id, "Turret", angle, 0, 10, 11, default, default, ReplicaTurrets.Status.Active);
        var a = new ReplicaDeltaBatchPacket { Turrets = new() { Full = true, Rows = { Turret(1, 123) } },
            Suppression = new() { Revision = 1, Rows = { new(4, 200, 10, ReplicaSuppression.State.Suppressed) } } };
        var b = new ReplicaDeltaBatchPacket { Turrets = new() { Rows = { Turret(2, 46) } } };
        var c = new ReplicaDeltaBatchPacket { Turrets = new() { Rows = { Turret(1, 200) } }, Suppression = new() { Revision = 2 } };
        var merged = ReplicaCatchUp.Merge([a, b, c]);
        Assert.True(merged.Turrets!.Full);
        Assert.Equal(2, merged.Turrets.Rows.Count);
        Assert.Contains(Turret(1, 200), merged.Turrets.Rows);
        Assert.Contains(Turret(2, 46), merged.Turrets.Rows);
        Assert.Empty(merged.Suppression!.Rows);
        Assert.Empty(ReplicaCatchUp.Merge([a,b,c,new() { Turrets = new() { Full = true } }]).Turrets!.Rows);
        Assert.Null(ReplicaCatchUp.Merge([a,b,new() { SettlementKey = "new" }]).Turrets);
    }
}
