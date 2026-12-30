using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class DamagePulseTests
{
    private static CombatVisualEvent Hit(int id, float x, float damage, byte age) => new()
    {
        Kind = CombatVisualKind.DamagePulse, SourceThingId = id, Value = damage, AgeTicks = age,
        StartX = x, StartZ = 10.5f, TargetX = x, TargetZ = 10.5f
    };

    private static ReplicaDeltaBatchPacket Clip(params CombatVisualEvent[] hits) =>
        FogOfWarFilter.ClipDeltaBatch(new ReplicaDeltaBatchPacket
        {
            SettlementKey = "combat", Sequence = 19, HostTicksGame = 320,
            HostTimeSpeed = 3, CombatVisuals = [.. hits]
        }, new HashSet<int> { 1 }, [new(10.5f, 10.5f)], 24f, (x, _) => x == 15);

    [Fact]
    public void VisibleHitsSurviveHighSpeedWithoutMotionOrProjectileTail()
    {
        var first = Hit(2, 12.5f, 4f, 24);
        var second = Hit(2, 12.5f, 4f, 24);
        var last = Hit(3, 14.5f, 28.5f, 30);
        var clipped = Clip(first, second, last, Hit(4, 16.5f, 15f, 2), Hit(1, 55f, 7f, 1));
        var received = (ReplicaDeltaBatchPacket)PacketRegistry.DeserializePayload(
            clipped.Type, PacketRegistry.SerializePayload(clipped));
        Assert.Empty(received.PawnDeltas);
        Assert.Equal(new[] { 2, 2, 3 }, received.CombatVisuals.Select(e => e.SourceThingId));
        Assert.Equal(new[] { 4f, 4f, 28.5f }, received.CombatVisuals.Select(e => e.Value));
        Assert.Equal(new byte[] { 24, 24, 30 }, received.CombatVisuals.Select(e => e.AgeTicks));
        Assert.NotSame(first, clipped.CombatVisuals[0]);
    }

    [Fact]
    public void PulseExportsOnlyVictimCellAndValidDamage()
    {
        var hit = Hit(2, 11.5f, 7.25f, 1);
        hit.StartX = 30.5f;
        hit.DefName = "hidden origin";
        var clipped = Clip(hit, Hit(3, 12f, 0.4f, 0), Hit(4, 13f, float.NaN, 0), Hit(5, float.NaN, 3f, 0));
        var copy = Assert.Single(clipped.CombatVisuals);
        Assert.Equal(hit.TargetX, copy.StartX);
        Assert.Equal(hit.TargetZ, copy.StartZ);
        Assert.Empty(copy.DefName);
        Assert.Equal(7.25f, copy.Value);
        Assert.Equal(30.5f, hit.StartX);
        Assert.Empty(FogOfWarFilter.ClipDeltaBatch(clipped, new HashSet<int> { 2 }, []).CombatVisuals);
    }

    [Fact]
    public void OnlyAVisibleHitInUnexploredFogSchedulesAnEarlyScan()
    {
        var mask = new byte[64 * 64 / 8];
        var visible = Clip(Hit(2, 11.5f, 9, 0));
        var hidden = Clip(Hit(2, 16.5f, 9, 0));
        Assert.False(FogOfWarFilter.HasUnrevealedDamage(visible, mask, 64, 64));
        mask[(10 * 64 + 11) >> 3] = 1 << 3;
        mask[(10 * 64 + 16) >> 3] = 1;
        var before = mask.ToArray();
        Assert.True(FogOfWarFilter.HasUnrevealedDamage(visible, mask, 64, 64));
        Assert.False(FogOfWarFilter.HasUnrevealedDamage(hidden, mask, 64, 64));
        Assert.False(FogOfWarFilter.HasUnrevealedDamage(visible, [], 64, 64));
        Assert.Equal(before, mask);
    }

    [Fact]
    public void ReplayIsRejectedAcrossPauseAndSequenceWrapWithoutLosingSuccessiveHits()
    {
        var timeline = new ReplicaCombatTimeline();
        var frame = Clip(Hit(2, 12f, 3f, 0));
        frame.HostTimeSpeed = 0;
        frame.Sequence = uint.MaxValue;
        Assert.True(timeline.TryReceive(frame, 2000));
        Assert.False(timeline.TryReceive(frame, 2001));
        frame.Sequence = 0;
        Assert.True(timeline.TryReceive(frame, 2002));
        Assert.False(timeline.TryReceive(frame, 2003));
        frame.Sequence = uint.MaxValue;
        Assert.False(timeline.TryReceive(frame, 2004));
        frame.Sequence = 1;
        Assert.True(timeline.TryReceive(frame, 2005));
        Assert.Empty(timeline.Marks);
    }
}
