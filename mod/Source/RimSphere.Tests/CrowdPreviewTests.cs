using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;
using Xunit.Abstractions;

namespace RimSphere.Tests;

public sealed class CrowdPreviewTests(ITestOutputHelper log)
{
    private static ReplicaDeltaBatchPacket Frame(long now, int first, int count, bool battle = true) => new()
    {
        SettlementKey = "home", HostTimeSpeed = 1, HostFrameMs = now,
        PawnDeltas = Enumerable.Range(first, count)
            .Select(id => new CompactPawnDelta { ThingId = 35000 + id, Flags = 8, HealthPercent = 100 }).ToList(),
        CombatVisuals = battle ? [new() { Kind = CombatVisualKind.ProjectileImpact }] : [],
        CustomDeltaBlob = MapDeltaEvent.EncodeList([new() { Kind = MapDeltaEventKind.SoundCue,
            Flags = (byte)ReplicaCue.Sound, DefName = "Shot" }])
    };

    [Fact]
    public void RepeatedSmallPartyNeverTriggersEvenWithConstantFire()
    {
        var relay = new ReplicaMotionRelay();
        relay.Reset("home", 2);
        for (int t = 50; t <= 5000; t += 50)
        {
            var frame = Frame(t, 1, 25);
            Assert.True(relay.AllowPreview(frame));
            Assert.False(relay.CanSkipDuplicate(frame, true));
        }
    }

    [Fact]
    public void StaggeredArmyStillDetectedWhileSoundEffectsInvalidateTheCheckpointEveryFrame()
    {
        var relay = new ReplicaMotionRelay();
        relay.Reset("home", 2);
        int baseline = 0, sent = 0, packets = 0;
        for (int t = 50; t <= 10000; t += 50)
        {
            var frame = Frame(t, t / 50 % 10 * 29, 29);
            int bytes = ReplicaMotionPreview.EncodeCompact(frame, 2)!.Sum(part => part.Length);
            baseline += bytes;
            bool preview = relay.AllowPreview(frame);
            if (preview) { sent += bytes; packets++; }
            Assert.False(relay.CanSkipDuplicate(frame, preview));
        }
        log.WriteLine($"290 NPCs, staggered by 29/frame: UDP preview payload {baseline / 10} -> {sent / 10} bytes/s");
        Assert.InRange(packets, 40, 42);
        Assert.True(sent * 4 < baseline);
    }

    [Fact]
    public void OldObservationsExpireAndStateCannotCrossSubscriptionClockOrPause()
    {
        var relay = new ReplicaMotionRelay();
        relay.Reset("home", 2);
        Assert.True(relay.AllowPreview(Frame(100, 1, 32)));
        Assert.True(relay.AllowPreview(Frame(500, 33, 32)));
        Assert.True(relay.AllowPreview(Frame(550, 33, 32)));
        Assert.False(relay.AllowPreview(Frame(600, 1, 32)));
        Assert.True(relay.AllowPreview(Frame(800, 1, 16)));
        Assert.True(relay.AllowPreview(Frame(790, 1, 16))); // host clock rewound
        Assert.False(relay.AllowPreview(Frame(810, 1, 64)));
        var pause = Frame(820, 1, 64);
        pause.HostTimeSpeed = 0;
        Assert.False(relay.AllowPreview(pause));
        Assert.False(relay.CanSkipDuplicate(pause, false));
        Assert.True(relay.AllowPreview(Frame(840, 1, 64)));
        Assert.False(relay.AllowPreview(Frame(900, 1, 16)));
        relay.Reset("home", 3);
        Assert.True(relay.AllowPreview(Frame(950, 1, 64)));
        Assert.False(relay.AllowPreview(Frame(1050, 1, 16)));
        Assert.True(relay.AllowPreview(Frame(1110, 1, 16, battle: false)));
        Assert.True(relay.AllowPreview(Frame(1880, 1, 16)));
        Assert.True(relay.AllowPreview(Frame(1950, 1, 16)));
    }
}
