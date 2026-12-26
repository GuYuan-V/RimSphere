using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public class ReplicaFieldsTests
{
    private static ReplicaFields Example()
    {
        var fields = new ReplicaFields();
        fields.Crops.Add(new(1, 0.458f, 14800, 10, true));
        fields.Crops.Add(new(2, 1f, 32104, 4, true));
        fields.Buildings.Add(new(3, 430, 0, 0f, ""));
        fields.Buildings.Add(new(4, 213, 1 | 2 | 16, -16.7f, ""));
        fields.Buildings.Add(new(5, 196, 32, 0f, "Plant_Rice"));
        fields.Rooms.Add(new(31519, 23.8f));
        fields.Filth.Add(new(7, 3));
        fields.People.Add(new(24, [new("参加婚礼", 9, "庆祝")], [new(27, 98, ["Spouse"])]));
        return fields;
    }

    [Fact]
    public void CropsRoomsAndRelationsUseTheSameSnapshotAndLiveFormat()
    {
        var fields = Example();
        var status = new ReplicaColonyStatus { Fields = fields };
        var snap = new MapSnapshotData { SizeX = 1, SizeZ = 1, TerrainGrid = [0], RoofGrid = [0],
            FogGrid = [0], ColonyStatus = status };
        var initial = MapSnapshotData.Decode(snap.Encode()).ColonyStatus!.Fields!;
        var packet = new ReplicaDeltaBatchPacket { ColonyStatus = status, HostTimeSpeed = 0 };
        var live = Assert.IsType<ReplicaDeltaBatchPacket>(PacketRegistry.DeserializePayload(packet.Type,
            PacketRegistry.SerializePayload(packet))).ColonyStatus!.Fields!;
        foreach (var received in new[] { initial, live })
        {
            Assert.Equal(fields.Crops, received.Crops);
            Assert.Equal(fields.Buildings, received.Buildings);
            Assert.Equal(fields.Filth, received.Filth);
            Assert.Equal(fields.Rooms, received.Rooms);
            var person = Assert.Single(received.People);
            Assert.Equal(9f, Assert.Single(person.Thoughts).Offset);
            Assert.Equal("Spouse", Assert.Single(Assert.Single(person.Links).Relations));
        }
        Assert.Null(FogOfWarFilter.ClipSnapshotForAttacker(snap, new HashSet<int>(), []).ColonyStatus);
        Assert.Null(FogOfWarFilter.ClipDeltaBatch(packet, new HashSet<int>(), []).ColonyStatus);
    }

    [Fact]
    public void LargeFarmFrameKeepsCropsAndTrimmingDoesNotMutateOriginal()
    {
        var state = new ReplicaFields();
        for (int i = 1; i <= 8192; i++) state.Crops.Add(new(i, 0.875f, i, 75, true));
        var packet = new ReplicaDeltaBatchPacket { ColonyStatus = new() { Fields = state } };
        var full = PacketRegistry.SerializePayload(packet);
        Assert.True(full.Length < 120 * 1024);
        packet.CustomDeltaBlob = new byte[ProtocolConstants.MaxBulkPayloadBytes - 2000];
        var limited = Assert.IsType<ReplicaDeltaBatchPacket>(PacketRegistry.DeserializePayload(packet.Type,
            PacketRegistry.SerializePayload(packet)));
        Assert.Null(limited.ColonyStatus!.Fields);
        Assert.Equal(packet.CustomDeltaBlob.Length, limited.CustomDeltaBlob.Length);
        packet.CustomDeltaBlob = [];
        Assert.Equal(full, PacketRegistry.SerializePayload(packet));
    }

    [Theory]
    [InlineData(-0.1f)]
    [InlineData(1.1f)]
    [InlineData(float.NaN)]
    public void RejectsImpossibleCropGrowth(float value)
    {
        var fields = Example();
        fields.Crops[0] = fields.Crops[0] with { Growth = value };
        using var w = new BinaryPackWriter();
        ReplicaFields.Write(w, fields);
        Assert.Throws<InvalidDataException>(() =>
        {
            var r = new BinaryPackReader(w.WrittenSpan);
            ReplicaFields.Read(ref r);
        });
    }
}
