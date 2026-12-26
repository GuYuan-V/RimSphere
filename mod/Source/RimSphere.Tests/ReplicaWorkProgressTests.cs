using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaWorkProgressTests
{
    private static ReplicaDeltaBatchPacket RoundTrip(ReplicaDeltaBatchPacket packet) =>
        Assert.IsType<ReplicaDeltaBatchPacket>(PacketRegistry.DeserializePayload(
            packet.Type, PacketRegistry.SerializePayload(packet)));

    [Fact]
    public void JoiningWhileWorking_SeesInitialProgress_AndLaterClearEvenWhenPaused()
    {
        var mining = ReplicaWorkProgressDto.Create(1.5f, 1.25f, 0.34f, false);
        var snapshot = new MapSnapshotData
        {
            SizeX = 2, SizeZ = 2, TerrainGrid = new ushort[4], RoofGrid = new ushort[4],
            FogGrid = new byte[4], WorkProgress = [mining], HostTimeSpeed = 0
        };
        var initial = MapSnapshotData.Decode(snapshot.Encode());
        var visible = Assert.Single(initial.WorkProgress!);
        Assert.Equal(1.5f, visible.X);
        Assert.Equal(1.25f, visible.Z);
        Assert.InRange(visible.Progress, 0.338f, 0.342f);
        Assert.False(visible.AlwaysShow);

        var delta = new ReplicaDeltaBatchPacket { HostTimeSpeed = 0, HostTicksGame = 999 };
        Assert.Null(RoundTrip(delta).WorkProgress);
        delta.WorkProgress = [ReplicaWorkProgressDto.Create(1.5f, 1.25f, 0.5f, true)];
        var update = RoundTrip(delta);
        Assert.Equal(999, update.HostTicksGame);
        Assert.True(Assert.Single(update.WorkProgress!).AlwaysShow);
        delta.WorkProgress = [];
        Assert.Empty(RoundTrip(delta).WorkProgress!);
    }

    [Fact]
    public void WorkBars_DoNotExposeJobsToHostileViewers()
    {
        var work = ReplicaWorkProgressDto.Create(0.5f, 0.5f, 0.25f, false);
        var snapshot = new MapSnapshotData
        {
            SizeX = 1, SizeZ = 1, TerrainGrid = [0], RoofGrid = [0], FogGrid = [0], WorkProgress = [work]
        };
        var attacker = new[] { new FogOfWarFilter.ObserverPos(0.5f, 0.5f) };
        Assert.Null(FogOfWarFilter.ClipSnapshotForAttacker(snapshot, new HashSet<int>(), attacker).WorkProgress);
        var delta = new ReplicaDeltaBatchPacket { WorkProgress = [work] };
        Assert.Null(FogOfWarFilter.ClipDeltaBatch(delta, new HashSet<int>(), attacker).WorkProgress);
    }

    [Fact]
    public void QuantizedWorkProgress_BoundsAndRejectsBadPackets()
    {
        Assert.Equal(0f, ReplicaWorkProgressDto.Create(0, 0, -1f, false).Progress);
        Assert.Equal(1f, ReplicaWorkProgressDto.Create(0, 0, 1.2f, true).Progress);
        using var writer = new BinaryPackWriter();
        ReplicaWorkProgressDto.WriteList(writer, [ReplicaWorkProgressDto.Create(2f, 4f, 0.5f, true)]);
        Assert.Equal(7, writer.Length);
        byte[] truncated = writer.ToArray()[..^1];
        Assert.Throws<InvalidDataException>(() => Read(truncated));
        using var oversize = new BinaryPackWriter();
        oversize.WriteVarUInt32(ReplicaWorkProgressDto.MaxBars + 2);
        Assert.Throws<InvalidDataException>(() => Read(oversize.ToArray()));
        Assert.Throws<InvalidDataException>(() => ReplicaWorkProgressDto.WriteList(
            writer, new ReplicaWorkProgressDto[ReplicaWorkProgressDto.MaxBars + 1]));
    }

    private static void Read(byte[] bytes)
    {
        var reader = new BinaryPackReader(bytes);
        ReplicaWorkProgressDto.ReadList(ref reader);
    }
}
