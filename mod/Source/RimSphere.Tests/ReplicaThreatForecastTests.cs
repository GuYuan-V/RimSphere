using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaThreatForecastTests
{
    private static readonly ReplicaThreatForecast First = new("预计 5.3天 内将有袭击到达", "第一次袭击", 2);
    private static readonly ReplicaThreatForecast Clear = new("", "", 0);

    private static ReplicaDeltaBatchPacket Decode(byte[] bytes)
    {
        var reader = new BinaryPackReader(bytes);
        var batch = ReplicaDeltaBatchPacket.Read(ref reader);
        Assert.Equal(0, reader.Remaining);
        return batch;
    }

    [Fact]
    public void AbsentForecastKeepsLegacyWireFormat()
    {
        using var writer = new BinaryPackWriter();
        ReplicaColonyStatus.Write(writer, new());
        // v6 status present, zero resources and colonists, 12 absent sections.
        byte[] legacy = new byte[15];
        legacy[0] = 1;
        Assert.Equal(legacy, writer.ToArray());
        var reader = new BinaryPackReader(legacy);
        Assert.Null(ReplicaColonyStatus.Read(ref reader)!.Forecast);
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void SnapshotAndWalkingFrameKeepCargoAppearanceAndForecastTogether()
    {
        var item = new ReplicaCargo.Row(1, ReplicaCargo.Kind.Packed, 1, 1, "crate", "steel", "钢", "",
            true, 1, 20, 20, DrawColorRgba: 0x89234567);
        var status = new ReplicaColonyStatus { Cargo = ReplicaCargo.Page(1, 1, [item]), Forecast = First };
        var snap = new MapSnapshotData { ColonyStatus = status };
        var loaded = MapSnapshotData.Decode(snap.Encode()).ColonyStatus!;
        Assert.Equal(First, loaded.Forecast);
        Assert.Equal(item, Assert.Single(loaded.Cargo!.Rows));

        var batch = new ReplicaDeltaBatchPacket
        {
            HostTimeSpeed = 1, ColonyStatus = status,
            PawnDeltas = [new() { ThingId = 13, Flags = 8, WalkRoute = 0x6666661a }]
        };
        foreach (var expected in new ReplicaThreatForecast?[] { First, Clear, null })
        {
            status.Forecast = expected;
            var copy = Decode(PacketRegistry.SerializePayload(batch));
            Assert.Equal(expected, copy.ColonyStatus!.Forecast);
            Assert.Equal(item, Assert.Single(copy.ColonyStatus.Cargo!.Rows));
            Assert.Equal(0x6666661au, Assert.Single(copy.PawnDeltas).WalkRoute);
        }
    }

    [Fact]
    public void FilterRepairsEveryFivePulsesAndImmediatelyForwardsChangesAndClear()
    {
        var filter = new ReplicaReadoutFilter();
        ReplicaThreatForecast? Send(ReplicaThreatForecast value, bool requested = false)
        {
            var status = new ReplicaColonyStatus { Forecast = value };
            filter.Trim(status, requested);
            return status.Forecast;
        }
        Assert.Equal(First, Send(First));
        for (int i = 0; i < 4; i++) Assert.Null(Send(First with { }));
        Assert.Equal(First, Send(First));
        Assert.Equal(First, Send(First, requested: true));
        Assert.NotNull(Send(First with { Label = "预计 5.2天" }));
        Assert.NotNull(Send(First with { Label = "预计 5.2天", Safety = 1 }));
        Assert.Equal(Clear, Send(Clear));
        Assert.Equal(Clear, Send(Clear));
        Assert.Null(Send(Clear));
    }

    [Fact]
    public void CatchUpCarriesOmittedReadoutsButNeverResurrectsClearedForecast()
    {
        static ReplicaDeltaBatchPacket Frame(ReplicaThreatForecast? value) =>
            new() { ColonyStatus = new() { Forecast = value } };
        var omitted = Frame(null);
        Assert.Equal(First, ReplicaCatchUp.Merge([Frame(First), omitted]).ColonyStatus!.Forecast);
        Assert.Equal(Clear, ReplicaCatchUp.Merge([Frame(First), Frame(Clear), omitted]).ColonyStatus!.Forecast);
        Assert.Null(omitted.ColonyStatus!.Forecast);
    }

    [Fact]
    public void CrowdedFrameOmitsOnlyForecast()
    {
        var batch = new ReplicaDeltaBatchPacket
        {
            ColonyStatus = new() { Resources = { ["wood"] = 4 }, Forecast = First with { Tooltip = new string('木', 4096) } },
            CustomDeltaBlob = new byte[ProtocolConstants.MaxBulkPayloadBytes - 260]
        };
        var copy = Decode(PacketRegistry.SerializePayload(batch));
        Assert.Equal(4, copy.ColonyStatus!.Resources["wood"]);
        Assert.Null(copy.ColonyStatus.Forecast);
        Assert.NotNull(batch.ColonyStatus.Forecast);
    }

    [Fact]
    public void InvalidLengthsSafetyAndTruncationAreRejected()
    {
        var batch = new ReplicaDeltaBatchPacket { ColonyStatus = new() };
        var legacy = PacketRegistry.SerializePayload(batch);
        foreach (var bad in new[] { First with { Label = new string('日', 513) },
                     First with { Tooltip = new string('时', 4097) }, First with { Safety = 3 } })
        {
            batch.ColonyStatus.Forecast = bad;
            Assert.Throws<InvalidDataException>(() => PacketRegistry.SerializePayload(batch));
            using var w = new BinaryPackWriter();
            w.WriteByte(0x76);
            w.WriteByte(bad.Safety);
            w.WriteString(bad.Label);
            w.WriteString(bad.Tooltip);
            Assert.Throws<InvalidDataException>(() => Decode([..legacy, ..w.ToArray()]));
        }
        batch.ColonyStatus.Forecast = new(new string('日', 512), new string('时', 4096), 1);
        var valid = PacketRegistry.SerializePayload(batch);
        Assert.Equal(batch.ColonyStatus.Forecast, Decode(valid).ColonyStatus!.Forecast);
        Assert.Throws<InvalidDataException>(() => Decode(valid[..^1]));
    }
}
