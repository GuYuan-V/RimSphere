using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaQuestionMarkTests
{
    private static CompactPawnDelta Pawn(bool marked) => new()
    {
        ThingId = 42, X = 10, Z = 8, DestX = 15, DestZ = 10, PathSignature = 19,
        Flags = (byte)(0x08 | (marked ? CompactPawnDelta.QuestionMark : 0))
    };

    private static ReplicaDeltaBatchPacket Frame(bool marked, int ms) => new()
    {
        SettlementKey = "alpha", HostFrameMs = ms, HostTimeSpeed = 1,
        PawnDeltas = { Pawn(marked) }
    };

    [Fact]
    public void ActiveMerchantAtJoinSurvivesSnapshotAndKeepsTheLegacyWireSize()
    {
        var snapshot = new MapSnapshotData
        {
            Pawns = { new CompactPawnLook { ThingId = 42, FactionTag = 2 } },
            PawnStates = { Pawn(true) }
        };
        var state = Assert.Single(MapSnapshotData.Decode(snapshot.Encode()).PawnStates);
        Assert.Equal(0x08 | CompactPawnDelta.QuestionMark, state.Flags);
        Assert.Equal(19, state.PathSignature);
        Assert.Equal(15f, state.DestX);
        using var marked = new BinaryPackWriter();
        using var plain = new BinaryPackWriter();
        state.Write(marked);
        Pawn(false).Write(plain);
        Assert.Equal(plain.Length, marked.Length);
    }

    [Fact]
    public void TradeStartAndEndSurviveViewportAndMotionThinning()
    {
        var previous = new ReplicaViewportPolicy.PawnSignature(640, 512, 1, 100, 20, 8, 19, 0);
        var marked = previous with { Flags = Pawn(true).Flags };
        Assert.False(previous.SameState(marked));
        var relay = new ReplicaMotionRelay();
        relay.Reset("alpha", 1);
        Assert.False(relay.CanSkipDuplicate(Frame(false, 50), true));
        Assert.True(relay.CanSkipDuplicate(Frame(false, 100), true));
        Assert.False(relay.CanSkipDuplicate(Frame(true, 120), true));
        Assert.True(relay.CanSkipDuplicate(Frame(true, 150), true));
        Assert.False(relay.CanSkipDuplicate(Frame(false, 180), true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CatchUpUsesLatestQuestionMarkAndDropsItOnDeparture(bool trading)
    {
        var delta = ReplicaCatchUp.Merge([Frame(!trading, 50), Frame(trading, 100)]);
        using var writer = new BinaryPackWriter();
        delta.Write(writer);
        var reader = new BinaryPackReader(writer.ToArray());
        var state = Assert.Single(ReplicaDeltaBatchPacket.Read(ref reader).PawnDeltas);
        Assert.Equal(trading, (state.Flags & CompactPawnDelta.QuestionMark) != 0);
        var departure = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "alpha",
            CustomDeltaBlob = MapDeltaEvent.EncodeList(
                [new MapDeltaEvent { Kind = MapDeltaEventKind.PawnDespawned, ThingId = 42 }])
        };
        Assert.Empty(ReplicaCatchUp.Merge([delta, departure]).PawnDeltas);
    }

    [Fact]
    public void LetterTargetsSurvivePanelRefreshButNeverReachAnAttackerEvenInsideSight()
    {
        var first = new ReplicaDeltaBatchPacket
        {
            HasRightPanelSync = true,
            HostLetters = [new RemoteLetterDto { Id = 17, Label = "caravan" }],
            CustomDeltaBlob = MapDeltaEvent.EncodeList([
                new() { Kind = MapDeltaEventKind.LetterTarget, IntValue = 17, ThingId = 42, CellX = 2, CellZ = 2 },
                new() { Kind = MapDeltaEventKind.AlertTarget, IntValue = 0, ThingId = 99 }
            ])
        };
        var merged = ReplicaCatchUp.Merge([first, new ReplicaDeltaBatchPacket { HasRightPanelSync = true }]);
        var target = Assert.Single(MapDeltaEvent.DecodeList(merged.CustomDeltaBlob));
        Assert.Equal(MapDeltaEventKind.LetterTarget, target.Kind);
        Assert.Equal(Assert.Single(merged.HostLetters).Id, target.IntValue);
        Assert.Equal(42, target.ThingId);
        var clipped = FogOfWarFilter.ClipDeltaBatch(merged, new HashSet<int> { 42 }, [new(2, 2)], 4);
        Assert.Empty(clipped.HostLetters);
        Assert.Empty(MapDeltaEvent.DecodeList(clipped.CustomDeltaBlob));
    }

    [Fact]
    public void AttackerCannotLearnOfAMerchantOutsideSight()
    {
        var map = new MapSnapshotData
        {
            SizeX = 16, SizeZ = 16, FogGrid = new byte[256],
            Pawns = { new CompactPawnLook { ThingId = 42, FactionTag = 2 } },
            PawnStates = { Pawn(true) }
        };
        FogOfWarFilter.ObserverPos[] observers = [new(1, 1)];
        var hidden = FogOfWarFilter.ClipSnapshotForAttacker(map, new HashSet<int>(), observers, 4);
        Assert.Empty(hidden.Pawns);
        Assert.Empty(hidden.PawnStates);
        Assert.Empty(FogOfWarFilter.ClipDeltaBatch(Frame(true, 50), new HashSet<int>(), observers, 4).PawnDeltas);
    }
}
