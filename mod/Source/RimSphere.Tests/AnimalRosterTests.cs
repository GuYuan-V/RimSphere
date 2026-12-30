using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public class AnimalRosterTests
{
    private static ReplicaAnimalEntry Pet(int id) => new(id, "Crow", (byte)(id % 3),
        21, 32, id % 2 == 0, "乌鸦" + id, 1234567890L, id % 3 == 0);

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(512)]
    [InlineData(2048)]
    public void CompleteRosterSurvivesV7Envelope(int count)
    {
        var pets = Enumerable.Range(1, count).Select(Pet).ToArray();
        var events = new List<MapDeltaEvent>();
        ReplicaAnimalEntry.Append(events, pets);
        Assert.NotEmpty(events);
        if (count >= 512) Assert.True(events.Count > 1);
        var blob = MapDeltaEvent.EncodeList(events);
        Assert.Equal(pets, ReplicaAnimalEntry.Decode(MapDeltaEvent.DecodeList(blob)));
    }

    [Fact]
    public void TruncationAndDuplicationCannotBeInterpretedAsARelease()
    {
        var events = new List<MapDeltaEvent>();
        ReplicaAnimalEntry.Append(events, Enumerable.Range(1, 600).Select(Pet).ToArray());
        Assert.Throws<InvalidDataException>(() => ReplicaAnimalEntry.Decode(events.Skip(1).ToList()));
        events.Reverse();
        Assert.Throws<InvalidDataException>(() => ReplicaAnimalEntry.Decode(events));
        events.Clear();
        ReplicaAnimalEntry.Append(events, [Pet(4), Pet(4)]);
        Assert.Throws<InvalidDataException>(() => ReplicaAnimalEntry.Decode(events));
    }

    [Fact]
    public void DepartureDuringCatchUpInvalidatesOldMembershipUntilNextRoster()
    {
        var entries = new List<MapDeltaEvent>();
        ReplicaAnimalEntry.Append(entries, [Pet(1), Pet(2)]);
        var early = new ReplicaDeltaBatchPacket { Sequence = 10, CustomDeltaBlob = MapDeltaEvent.EncodeList(entries) };
        var later = new ReplicaDeltaBatchPacket { Sequence = 11, CustomDeltaBlob = MapDeltaEvent.EncodeList([
            new MapDeltaEvent { Kind = MapDeltaEventKind.PawnDespawned, ThingId = 1 }]) };
        var merged = ReplicaCatchUp.Merge([early, later]);
        Assert.Equal(MapDeltaEventKind.PawnDespawned, Assert.Single(MapDeltaEvent.DecodeList(merged.CustomDeltaBlob)).Kind);
        entries.Clear();
        ReplicaAnimalEntry.Append(entries, [Pet(2)]);
        var final = new ReplicaDeltaBatchPacket { Sequence = 12, CustomDeltaBlob = MapDeltaEvent.EncodeList(entries) };
        var after = MapDeltaEvent.DecodeList(ReplicaCatchUp.Merge([early, later, final]).CustomDeltaBlob);
        Assert.Equal(Pet(2), Assert.Single(ReplicaAnimalEntry.Decode(after.Skip(1).ToArray())));
    }

    [Fact]
    public void AttackerCannotReadPetsEvenWithSightOfOrigin()
    {
        var events = new List<MapDeltaEvent>();
        ReplicaAnimalEntry.Append(events, [Pet(1), Pet(2)]);
        var packet = new ReplicaDeltaBatchPacket { CustomDeltaBlob = MapDeltaEvent.EncodeList(events) };
        var clipped = FogOfWarFilter.ClipDeltaBatch(packet, new HashSet<int>(),
            [new FogOfWarFilter.ObserverPos(1f, 1f)], 150f, (_, _) => false);
        Assert.Empty(MapDeltaEvent.DecodeList(clipped.CustomDeltaBlob));
    }
}
