using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaCueTests
{
    private static MapDeltaEvent Sound(int x) => new()
    {
        Kind = MapDeltaEventKind.SoundCue, DefName = "Shot_AssaultRifle",
        CellX = (ushort)x, CellZ = 5, IntValue = 100
    };

    [Fact]
    public void CueRateAndPelletDuplicatesAreBoundedAcrossWindowEdges()
    {
        var gate = new ReplicaCueBudget();
        for (int i = 0; i < ReplicaCueBudget.PerWindow; i++)
        {
            Assert.True(gate.Accept(Sound(i), 1000, 100));
            Assert.False(gate.Accept(Sound(i), 1001, 100));
        }
        Assert.False(gate.Accept(Sound(99), 1002, 100));
        Assert.True(gate.Accept(Sound(99), 1150, 101));
        Assert.True(gate.Accept(Sound(5), 1299, 101));
        Assert.False(gate.Accept(Sound(5), 1300, 101));
        Assert.True(gate.Accept(Sound(5), 1349, 101));
    }

    [Fact]
    public void IgnoreStaleUnknownAndMisclassifiedCues()
    {
        var gate = new ReplicaCueBudget();
        var cue = Sound(1);
        Assert.False(gate.Accept(cue, 1500, 99));
        Assert.False(gate.Accept(cue, 1500, 161));
        cue.Flags = (byte)ReplicaCue.Hit;
        Assert.False(gate.Accept(cue, 1500, 100));
        cue.Kind = MapDeltaEventKind.PawnEffect;
        cue.DefName = "";
        Assert.False(gate.Accept(cue, 1500, 100));
        cue.ThingId = 70;
        Assert.True(gate.Accept(cue, 1500, 100));
        cue.Flags = 255;
        Assert.False(gate.Accept(cue, 1500, 100));
    }

    [Fact]
    public void CuesSurviveNormalTransportButNeverReplayAfterLoadingOrLeakToAttackers()
    {
        var cue = new MapDeltaEvent
        {
            Kind = MapDeltaEventKind.PawnEffect, Flags = (byte)ReplicaCue.Swing,
            CellX = 1, CellZ = 5, ThingId = 33, Rotation = 64, IntValue = 100
        };
        var batch = new ReplicaDeltaBatchPacket
        {
            HostTicksGame = 100, HostFrameMs = 500,
            CustomDeltaBlob = MapDeltaEvent.EncodeList([Sound(1), cue, new() { Kind = MapDeltaEventKind.ThingDespawned }])
        };
        var wire = Assert.IsType<ReplicaDeltaBatchPacket>(
            PacketRegistry.DeserializePayload(batch.Type, PacketRegistry.SerializePayload(batch)));
        var events = MapDeltaEvent.DecodeList(wire.CustomDeltaBlob);
        Assert.Equal(3, events.Count);
        Assert.Equal("Shot_AssaultRifle", events[0].DefName);
        Assert.Equal((byte)ReplicaCue.Swing, events[1].Flags);
        Assert.Equal(64, events[1].Rotation);
        var hidden = FogOfWarFilter.ClipDeltaBatch(wire, new HashSet<int> { 0, 33 }, []);
        var catchUp = ReplicaCatchUp.Merge([wire]);
        foreach (var filtered in new[] { hidden, catchUp })
            Assert.Equal(MapDeltaEventKind.ThingDespawned, Assert.Single(MapDeltaEvent.DecodeList(filtered.CustomDeltaBlob)).Kind);
    }
}
