using RimSphere.Protocol;
using Xunit;
using static RimSphere.Protocol.CombatVisualKind;

namespace RimSphere.Tests;

public sealed class ReplicaCombatVisualTests
{
    private static CombatVisualEvent Segment(CombatVisualKind kind = ProjectileFlight) => new()
    {
        Kind = kind, StartX = 8.25f, StartZ = 4.5f, TargetX = 13.5f, TargetZ = 7.75f,
        StartLift = 2.5f, TargetLift = -.25f, AgeTicks = 1, DurationTicks = 4
    };

    private static ReplicaDeltaBatchPacket Frame(uint seq, int tick, byte speed = 1) => new()
    {
        SettlementKey = "settlement", HostTicksGame = tick, Sequence = seq, HostTimeSpeed = speed
    };

    [Theory]
    [InlineData(ProjectileFlight)]
    [InlineData(ProjectileImpact)]
    [InlineData(ProjectileLanding)]
    [InlineData(ProjectileEnd)]
    [InlineData(InstantBeam)]
    public void HostSegmentsUseFifteenBytesWithoutShooterOrAimedTarget(CombatVisualKind kind)
    {
        var shot = Segment(kind);
        shot.SourceThingId = 991;
        shot.DefName = "NeverTransmitHiddenShooterInfo";
        using var w = new BinaryPackWriter();
        shot.Write(w);
        Assert.Equal(15, w.Length);
        var r = new BinaryPackReader(w.ToArray());
        var read = CombatVisualEvent.Read(ref r);
        Assert.Equal(0, r.Remaining);
        Assert.Equal(kind, read.Kind);
        Assert.Equal(shot.StartX, read.StartX);
        Assert.Equal(shot.TargetZ, read.TargetZ);
        Assert.Equal(shot.StartLift, read.StartLift);
        Assert.Equal(shot.TargetLift, read.TargetLift);
        Assert.Equal(shot.AgeTicks, read.AgeTicks);
        Assert.Equal(shot.DurationTicks, read.DurationTicks);
        Assert.Equal(0, read.SourceThingId);
        Assert.Empty(read.DefName);
    }

    [Fact]
    public void HiddenOriginsAndImpactsDoNotLeakFromVisibleOrOwnedEnd()
    {
        var frame = Frame(1, 100);
        var shot = Segment(ProjectileImpact);
        shot.SourceThingId = 3;
        shot.DefName = "Secret";
        frame.CombatVisuals.Add(shot);
        var owned = new HashSet<int> { 3 };
        Assert.Empty(FogOfWarFilter.ClipDeltaBatch(frame, owned, [new(8.25f, 4.5f)], 2).CombatVisuals);
        var hit = Assert.Single(FogOfWarFilter.ClipDeltaBatch(frame, owned, [new(13.5f, 7.75f)], 2).CombatVisuals);
        Assert.Equal(hit.TargetX, hit.StartX);
        Assert.Equal(hit.TargetZ, hit.StartZ);
        Assert.Equal(0, hit.DurationTicks);
        Assert.Equal(0, hit.SourceThingId);
        Assert.Empty(hit.DefName);
        Assert.Equal(8.25f, shot.StartX);
        shot.Kind = InstantBeam;
        Assert.Empty(FogOfWarFilter.ClipDeltaBatch(frame, owned, [new(8, 4), new(13, 7)], 2).CombatVisuals);
        Assert.Empty(FogOfWarFilter.ClipDeltaBatch(frame, owned, [new(13, 7)], 18, (x, z) => x == 11).CombatVisuals);
        Assert.Single(FogOfWarFilter.ClipDeltaBatch(frame, owned, [new(13, 7)], 18).CombatVisuals);
    }

    [Fact]
    public void TimelineFollowsRealHostTickSamplesAndFreezesEvenAfterLongPauses()
    {
        var timeline = new ReplicaCombatTimeline();
        timeline.Receive(Frame(1, 600), 1000);
        var fast = Frame(2, 609, 2);
        fast.CombatVisuals.Add(Segment());
        timeline.Receive(fast, 1050);
        timeline.Advance(975, 16);
        Assert.Equal(595.5, timeline.RenderTick);
        timeline.Advance(1025, 16);
        Assert.Equal(604.5, timeline.RenderTick);
        Assert.Equal(608, Assert.Single(timeline.Marks).EndTick);
        timeline.Receive(Frame(3, 610, 0), 1100);
        timeline.Receive(Frame(4, 610, 0), 51100);
        timeline.Advance(51100, 50000);
        Assert.Equal(610, timeline.RenderTick);
        Assert.Single(timeline.Marks);
        timeline.Receive(fast, 1050);
        Assert.Single(timeline.Marks);
        timeline.Receive(Frame(5, 613), 51150);
        timeline.Advance(51050, 16);
        Assert.Equal(610, timeline.RenderTick);
        timeline.Advance(51150, 16);
        timeline.Advance(51150, 500);
        Assert.Empty(timeline.Marks);
    }

    [Fact]
    public void CatchUpKeepsRecentHitsOnlyAndDoesNotMutateInput()
    {
        var shot = Frame(1, 80);
        shot.CombatVisuals.Add(Segment(ProjectileImpact));
        var merged = ReplicaCatchUp.Merge([shot, Frame(2, 82)]);
        Assert.Equal(3, Assert.Single(merged.CombatVisuals).AgeTicks);
        Assert.Equal(1, shot.CombatVisuals[0].AgeTicks);
        Assert.Empty(ReplicaCatchUp.Merge([merged, Frame(3, 96)]).CombatVisuals);
        var other = Frame(4, 82);
        other.TargetViewerId = "attacker";
        Assert.Empty(ReplicaCatchUp.Merge([merged, other]).CombatVisuals);
    }

    [Fact]
    public void HighRateBurstIsBoundedAndInvalidNumbersAreRejected()
    {
        var timeline = new ReplicaCombatTimeline();
        var frames = new List<ReplicaDeltaBatchPacket>();
        for (uint i = 1; i <= 30; i++)
        {
            var batch = Frame(i, 300);
            for (int j = 0; j < CombatVisualEvent.MaxPerBatch; j++) batch.CombatVisuals.Add(Segment());
            timeline.Receive(batch, 1000 + i);
            frames.Add(batch);
        }
        Assert.Equal(ReplicaCombatTimeline.MaxActive, timeline.Marks.Count);
        var merged = ReplicaCatchUp.Merge(frames);
        Assert.Equal(CombatVisualEvent.MaxPerBatch, merged.CombatVisuals.Count);
        Assert.True(PacketRegistry.SerializePayload(merged).Length < 2048);
        merged.CombatVisuals.Add(Segment());
        Assert.Throws<InvalidDataException>(() => PacketRegistry.SerializePayload(merged));
        using var w = new BinaryPackWriter();
        var bad = Segment();
        bad.StartLift = float.NaN;
        Assert.Throws<InvalidDataException>(() => bad.Write(w));
    }
}
