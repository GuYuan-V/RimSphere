using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaHostilityTests
{
    [Theory]
    [InlineData(3, true)]  // raider
    [InlineData(3, false)] // captured raider
    [InlineData(2, false)] // visitor
    [InlineData(1, false)] // colonist
    [InlineData(0, true)]  // manhunter
    public void SpawnAndSnapshot_PreserveHostilitySeparatelyFromFaction(byte factionTag, bool hostile)
    {
        byte packed = ReplicaHostilityFlags.PackSpawn(factionTag, hostile);
        var arrival = new MapDeltaEvent { Kind = MapDeltaEventKind.PawnSpawned, ThingId = 42, Flags = packed };
        var spawn = Assert.Single(MapDeltaEvent.DecodeList(MapDeltaEvent.EncodeList(new[] { arrival })));
        Assert.Equal(factionTag, ReplicaHostilityFlags.FactionTag(spawn.Flags));
        Assert.Equal(hostile, ReplicaHostilityFlags.IsHostile(spawn.Flags));

        var snapshot = new MapSnapshotData
        {
            Pawns = { new CompactPawnLook { ThingId = 42, FactionTag = factionTag } },
            PawnStates = { new CompactPawnDelta { ThingId = 42, Flags = (byte)(packed & ReplicaHostilityFlags.Hostile) } }
        };
        var decoded = MapSnapshotData.Decode(snapshot.Encode());
        Assert.Equal(factionTag, Assert.Single(decoded.Pawns).FactionTag);
        Assert.Equal(hostile, ReplicaHostilityFlags.IsHostile(Assert.Single(decoded.PawnStates).Flags));
    }

    [Fact]
    public void Capture_ClearsHostileFlagWithoutMovingOrReplacingThePawn()
    {
        foreach (bool hostile in new[] { true, false })
        {
            var delta = new ReplicaDeltaBatchPacket
            {
                PawnDeltas =
                {
                    new CompactPawnDelta
                    {
                        ThingId = 42, X = 18, Z = 52,
                        Flags = (byte)(0x02 | (hostile ? ReplicaHostilityFlags.Hostile : 0))
                    }
                }
            };
            using var writer = new BinaryPackWriter();
            delta.Write(writer);
            var reader = new BinaryPackReader(writer.ToArray());
            var state = Assert.Single(ReplicaDeltaBatchPacket.Read(ref reader).PawnDeltas);
            Assert.Equal(42, state.ThingId);
            Assert.Equal(hostile, ReplicaHostilityFlags.IsHostile(state.Flags));
            Assert.Equal(0x02, state.Flags & 0x02);
        }
    }
}
