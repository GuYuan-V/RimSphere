using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaSleepTests
{
    [Fact]
    public void Snapshot_AssignmentIsIndependentOfOccupancy()
    {
        var sleep = new ReplicaSleep
        {
            Beds =
            {
                new(10, 0, false, [new(1, "甲"), new(2, "乙")]),
                new(11, 1, true, []),
                new(12, 2, false, [new(3, "丙")])
            },
            Sleepers =
            {
                new(2, 10, 1, 5, 1, true, false),
                new(1, 11, 0, 7, 2, false, true),
                new(4, 0, -1, 1, 3, true, false)
            }
        };
        var packet = new MapSnapshotData { ColonyStatus = new ReplicaColonyStatus { Sleep = sleep } };
        var result = MapSnapshotData.Decode(packet.Encode()).ColonyStatus!.Sleep!;
        Assert.Equal(sleep.Sleepers, result.Sleepers);
        Assert.Equal(sleep.Beds[0].Owners, result.Beds[0].Owners);
        Assert.True(result.Beds[1].Medical);
        Assert.Empty(result.Beds[1].Owners);
        Assert.Equal(2, result.Beds[2].OwnerType);
        Assert.Equal("丙", Assert.Single(result.Beds[2].Owners).Label);
        Assert.DoesNotContain(result.Sleepers, x => x.BedId == 12);
    }

    [Fact]
    public void Delta_EmptySleepersEndsRestWithoutRemovingAssignment()
    {
        var sleep = new ReplicaSleep { Beds = { new(10, 0, false, [new(1, "甲")]) } };
        var delta = new ReplicaDeltaBatchPacket { ColonyStatus = new ReplicaColonyStatus { Sleep = sleep } };
        using var writer = new BinaryPackWriter();
        delta.Write(writer);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var state = ReplicaDeltaBatchPacket.Read(ref reader).ColonyStatus!.Sleep!;
        Assert.Empty(state.Sleepers);
        Assert.Equal(1, Assert.Single(Assert.Single(state.Beds).Owners).PawnId);
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void MissingUpdate_DiffersFromClearingAllBeds()
    {
        using var writer = new BinaryPackWriter();
        ReplicaSleep.Write(writer, null);
        ReplicaSleep.Write(writer, new ReplicaSleep());
        var reader = new BinaryPackReader(writer.WrittenSpan);
        Assert.Null(ReplicaSleep.Read(ref reader));
        Assert.Empty(ReplicaSleep.Read(ref reader)!.Beds);
        Assert.Equal(0, reader.Remaining);
    }

    [Theory]
    [InlineData(-2, 5, 1)]
    [InlineData(0, 2, 1)]
    [InlineData(0, 5, 4)]
    public void InvalidSlotPostureOrRotation_IsRejected(int slot, byte posture, byte facing)
    {
        using var writer = new BinaryPackWriter();
        ReplicaSleep.Write(writer, new ReplicaSleep { Sleepers = { new(1, 2, slot, posture, facing, true, false) } });
        Assert.Throws<InvalidDataException>(() =>
        {
            var reader = new BinaryPackReader(writer.WrittenSpan);
            ReplicaSleep.Read(ref reader);
        });
    }
}
