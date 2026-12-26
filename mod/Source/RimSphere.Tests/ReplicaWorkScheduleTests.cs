using RimSphere.Protocol;
using Xunit;
using static RimSphere.Protocol.ReplicaWorkSchedule;

namespace RimSphere.Tests;

public sealed class ReplicaWorkScheduleTests
{
    private static ReplicaWorkSchedule Sample(bool manual = false)
    {
        var schedule = new ReplicaWorkSchedule
        {
            ManualPriorities = manual,
            WorkDefs = { "Mining", "Construction", "CustomWork" },
            TimeDefs = { "Anything", "Sleep", "CustomAssignment" }
        };
        var hours = new byte[HoursPerDay];
        hours[0] = 1;
        hours[23] = 2;
        schedule.Rows.Add(new(3019, true, [1, 4, Unavailable], hours));
        schedule.Rows.Add(new(754, false, [0, 2, 3], Enumerable.Repeat(Unavailable, HoursPerDay).ToArray()));
        return schedule;
    }

    [Fact]
    public void JoinAndPausedUpdates_KeepUnderlyingPriorityWhenManualDisplayIsOff()
    {
        var snapshot = new MapSnapshotData
        {
            SizeX = 1, SizeZ = 1, TerrainGrid = [0], RoofGrid = [0], FogGrid = [0],
            ColonyStatus = new ReplicaColonyStatus { WorkSchedule = Sample() }
        };
        var initial = MapSnapshotData.Decode(snapshot.Encode()).ColonyStatus!.WorkSchedule!;
        Assert.False(initial.ManualPriorities);
        Assert.Equal(3019, initial.Rows[0].PawnId);
        Assert.True(initial.Rows[0].Locked);
        Assert.Equal(new byte[] { 1, 4, Unavailable }, initial.Rows[0].Priorities);
        Assert.Equal("CustomWork", initial.WorkDefs[2]);
        Assert.Equal("Sleep", initial.TimeDefs[initial.Rows[0].Hours[0]]);
        Assert.Equal("CustomAssignment", initial.TimeDefs[initial.Rows[0].Hours[23]]);
        Assert.All(initial.Rows[1].Hours, h => Assert.Equal(Unavailable, h));

        var update = new ReplicaDeltaBatchPacket
        {
            HostTimeSpeed = 0, ColonyStatus = new ReplicaColonyStatus { WorkSchedule = Sample(true) }
        };
        update.ColonyStatus.WorkSchedule.Rows[1].Priorities[0] = 3;
        var received = Assert.IsType<ReplicaDeltaBatchPacket>(
            PacketRegistry.DeserializePayload(update.Type, PacketRegistry.SerializePayload(update)));
        var synced = received.ColonyStatus!.WorkSchedule!;
        Assert.True(synced.ManualPriorities);
        Assert.Equal(3, synced.Rows[1].Priorities[0]);
        Assert.Equal(initial.Rows[0].Priorities, synced.Rows[0].Priorities);
        var attacker = new[] { new FogOfWarFilter.ObserverPos(0.5f, 0.5f) };
        Assert.Null(FogOfWarFilter.ClipSnapshotForAttacker(snapshot, new HashSet<int>(), attacker).ColonyStatus);
        Assert.Null(FogOfWarFilter.ClipDeltaBatch(update, new HashSet<int>(), attacker).ColonyStatus);
    }

    [Theory]
    [InlineData(ChangeHours, "Sleep", (1 << 23) | 1, false)]
    [InlineData(ChangePriority, "Mining", 2, false)]
    [InlineData(ChangeMode, "", 0, true)]
    public void NativeEdits_UseExistingLogisticsChannel(string action, string def, int value, bool flag)
    {
        var mut = new RemoteLogisticsMutatePacket
        {
            Action = action, Kind = LogisticsKind.WorkPriorities, PawnId = 3019,
            SettlementKey = "test", DefName = def, IntValue = value, BoolFlag = flag
        };
        var received = Assert.IsType<RemoteLogisticsMutatePacket>(
            PacketRegistry.DeserializePayload(mut.Type, PacketRegistry.SerializePayload(mut)));
        Assert.Equal(action, received.Action);
        Assert.Equal(3019, received.PawnId);
        Assert.Equal(def, received.DefName);
        Assert.Equal(value, received.IntValue);
        Assert.Equal(flag, received.BoolFlag);
        Assert.Equal(LogisticsKind.WorkPriorities, received.Kind);
    }

    [Fact]
    public void InvalidSchedules_AreRejectedBeforeApplying()
    {
        var state = Sample();
        using var writer = new BinaryPackWriter();
        Write(writer, state);
        var bytes = writer.ToArray();
        Assert.Throws<InvalidDataException>(() => Decode(bytes[..^1]));
        bytes[^1] = (byte)state.TimeDefs.Count;
        Assert.Throws<InvalidDataException>(() => Decode(bytes));
        state.Rows[0] = state.Rows[0] with { Hours = new byte[23] };
        Assert.Throws<InvalidDataException>(() => Write(writer, state));
        using var oversized = new BinaryPackWriter();
        oversized.WriteBool(true);
        oversized.WriteBool(false);
        oversized.WriteVarUInt32(MaxWorkTypes + 1);
        Assert.Throws<InvalidDataException>(() => Decode(oversized.ToArray()));

        static void Decode(byte[] data)
        {
            var reader = new BinaryPackReader(data);
            Read(ref reader);
        }
    }
}
