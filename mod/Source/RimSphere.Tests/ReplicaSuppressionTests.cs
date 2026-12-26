using RimSphere.Protocol;
using Xunit;
using State = RimSphere.Protocol.ReplicaSuppression.State;

namespace RimSphere.Tests;

public sealed class ReplicaSuppressionTests
{
    [Fact]
    public void Snapshot_RecordsRaiderWithoutLeakingItsGearOrHealth()
    {
        var people = new ReplicaPawns
        {
            Rows = { new() { PawnId = 19 } },
            Suppression = new()
            {
                Revision = 21, Rows =
                {
                    new(19, 432, 218, State.Suppressed | State.Crouching),
                    new(72, 0, 793, State.Suppressed | State.Hunkering),
                    new(103, 10500, 250, State.Suppressed | State.SeekingCover),
                    new(317, 81, 509, State.Building)
                }
            }
        };
        var snap = new MapSnapshotData { ColonyStatus = new() { Pawns = people } };
        var restored = MapSnapshotData.Decode(snap.Encode()).ColonyStatus!.Pawns!;
        Assert.Equal(19, Assert.Single(restored.Rows).PawnId);
        Assert.Equal(people.Suppression.Rows, restored.Suppression!.Rows);
        Assert.Equal(21, restored.Suppression.Revision);
    }

    [Fact]
    public void FastUpdates_ExplicitEmptyClearsOldState_NullPreservesIt()
    {
        static ReplicaDeltaBatchPacket Frame(ReplicaSuppression? state)
        {
            using var writer = new BinaryPackWriter();
            new ReplicaDeltaBatchPacket { Suppression = state }.Write(writer);
            var reader = new BinaryPackReader(writer.WrittenSpan);
            var frame = ReplicaDeltaBatchPacket.Read(ref reader);
            Assert.Equal(0, reader.Remaining);
            return frame;
        }
        var active = Frame(new() { Revision = 41, Rows = { new(2, 512, 108, State.Suppressed) } });
        var same = Frame(null);
        var cleared = Frame(new() { Revision = 42 });
        Assert.Null(same.Suppression);
        Assert.Single(ReplicaCatchUp.Merge([active, same]).Suppression!.Rows);
        var final = ReplicaCatchUp.Merge([active, cleared, same]);
        Assert.Equal(42, final.Suppression!.Revision);
        Assert.Empty(final.Suppression.Rows);
    }

    [Fact]
    public void FullRefreshWinsAgainstOldFastUpdateDuringJoin()
    {
        var fast = new ReplicaDeltaBatchPacket
        {
            Suppression = new() { Revision = 12, Rows = { new(82, 402, 100, State.Suppressed) } }
        };
        var refresh = new ReplicaDeltaBatchPacket
        {
            ColonyStatus = new() { Pawns = new() { Suppression = new() { Revision = 13 } } }
        };
        var merged = ReplicaCatchUp.Merge([fast, refresh]);
        Assert.Null(merged.Suppression);
        Assert.Equal(13, merged.ColonyStatus!.Pawns!.Suppression!.Revision);
        refresh.ColonyStatus.Pawns.Suppression = null;
        Assert.Equal(12, ReplicaCatchUp.Merge([fast, refresh]).Suppression!.Revision);
    }

    [Theory]
    [InlineData(0, 8, 1)]
    [InlineData(5, 0, 0)]
    [InlineData(5, 55, 2)]
    [InlineData(5, 55, 16)]
    [InlineData(5, 10501, 1)]
    public void RejectsInvalidRows(int id, ushort pressure, byte flags)
    {
        Assert.Throws<InvalidDataException>(() => Read(new()
        {
            Revision = 3, Rows = { new(id, pressure, 500, (State)flags) }
        }));
    }

    [Fact]
    public void RejectsDuplicateOrOversizedUpdates()
    {
        var data = new ReplicaSuppression { Revision = 4, Rows = { new(5, 8, 6, State.Suppressed) } };
        data.Rows.Add(data.Rows[0]);
        Assert.Throws<InvalidDataException>(() => Read(data));
        using var w = new BinaryPackWriter();
        w.WriteVarUInt32(ReplicaSuppression.MaxRows + 2);
        Assert.Throws<InvalidDataException>(() =>
        {
            var r = new BinaryPackReader(w.WrittenSpan);
            ReplicaSuppression.Read(ref r);
        });
    }

    private static void Read(ReplicaSuppression state)
    {
        using var writer = new BinaryPackWriter();
        ReplicaSuppression.Write(writer, state);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        ReplicaSuppression.Read(ref reader);
    }
}
