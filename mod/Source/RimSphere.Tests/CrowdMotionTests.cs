using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;
using Xunit.Abstractions;
using Signature = RimSphere.Protocol.ReplicaViewportPolicy.PawnSignature;

namespace RimSphere.Tests;

public sealed class CrowdMotionTests(ITestOutputHelper output)
{
    private static Signature Moving => new(6400, 5120, 1, 100, 17, 24, 123, 0);

    [Fact]
    public void NeverDelayGameplayOrRepositionEvents()
    {
        var previous = Moving;
        bool Wait(Signature current, bool force = false) =>
            ReplicaCrowdMotion.Defer(42, 10001, 10000, 320, force, current, previous);
        Assert.True(Wait(previous with { QX = 6402 }));
        Assert.False(Wait(previous, true)); // subscription, clock or camera promotion
        Assert.False(Wait(previous with { QX = 6560 }));
        Assert.False(Wait(previous with { QZ = 4960 }));
        Assert.False(Wait(previous with { Rot = 2 }));
        Assert.False(Wait(previous with { Hp = 99 }));
        Assert.False(Wait(previous with { MoodBucket = 16 }));
        Assert.False(Wait(previous with { PathSig = 124 }));
        foreach (byte bit in new byte[] { 1, 2, 4, 8, 16, 32, 64 })
            Assert.False(Wait(previous with { Flags = (byte)(previous.Flags ^ bit) }));
        Assert.False(ReplicaCrowdMotion.Defer(42, 10001, 10000,
            ReplicaCrowdMotion.PeriodMs(63), false, previous, previous));
        Assert.False(ReplicaCrowdMotion.Defer(42, 9999, 10000, 320, false, previous, previous));
    }

    [Fact]
    public void ReenteringAnyCameraPromotesEvenBetweenDeadlines()
    {
        Assert.Equal(0, ReplicaCrowdMotion.IntervalMs(ReplicaCrowdMotion.PeriodMs(63), true));
        foreach (int count in new[] { 64, 100, 290 })
        {
            int normal = ReplicaCrowdMotion.PeriodMs(count);
            int outside = ReplicaCrowdMotion.IntervalMs(normal, true);
            int inside = ReplicaCrowdMotion.IntervalMs(normal, false);
            Assert.InRange(outside, normal + 1, 600);
            Assert.Equal(normal, inside);
            Assert.False(ReplicaCrowdMotion.Defer(42, 10001, 10000, inside,
                inside < outside, Moving, Moving));
            Assert.False(ReplicaCrowdMotion.Defer(42, 10001, 10000, outside,
                false, Moving with { Hp = 88 }, Moving));
        }
    }

    [Fact]
    public void FollowingSamePathCanWaitButBlockageOrTurnCannot()
    {
        uint start = ReplicaWalkRoute.Start(1, 0);
        uint east = ReplicaWalkRoute.Append(start, 1, 0);
        var previous = Moving with { WalkRoute = ReplicaWalkRoute.Append(east, 1, 0) };
        bool Wait(uint path) => ReplicaCrowdMotion.Defer(42, 10001, 10000, 320, false,
            previous with { QX = 6464, WalkRoute = path }, previous);
        Assert.True(Wait(east));
        Assert.False(Wait(0));
        Assert.False(Wait(ReplicaWalkRoute.Append(start, 0, 1)));
        Assert.False(Wait(ReplicaWalkRoute.Start(-1, 0)));
    }

    [Fact]
    public void StaggeredCorrectionsRemainBoundedEvenAfterAnIrregularFrame()
    {
        const int count = 290;
        int period = ReplicaCrowdMotion.PeriodMs(count);
        var last = Enumerable.Repeat(10000L, count).ToArray();
        var refresh = last.ToArray();
        for (long now = 10050; now < 18000; now += now % 350 == 0 ? 96 : 50)
        {
            int sent = 0, corrections = 0;
            for (int i = 0; i < count; i++)
            {
                int id = 35000 + 17 * i;
                Assert.InRange(now - last[i], 1, period + 96);
                Assert.InRange(now - refresh[i], 1, 2000);
                if (ReplicaCrowdMotion.Refresh(id, now, refresh[i], false)) { refresh[i] = now; corrections++; }
                if (ReplicaCrowdMotion.Defer(id, now, last[i], period, false, Moving, Moving)) continue;
                last[i] = now;
                sent++;
            }
            Assert.InRange(sent, 1, count / 2);
            Assert.InRange(corrections, 1, count / 4);
        }
    }

    // Motion-only TCP frames. Includes calibration rows for stationary units.
    // Gives a separate upper-load case with all 290 moving simultaneously.
    [Theory]
    [InlineData(120)]
    [InlineData(193)]
    [InlineData(290)]
    public void RaidAndReinforcementEncodedBudget(int moving)
    {
        int baseline = Simulate(false), grouped = Simulate(true);
        output.WriteLine($"290 NPCs, {moving} moving: TCP bytes/s {baseline / 10} -> {grouped / 10}");
        Assert.True(grouped < baseline * .35, $"Grouped {grouped}, original {baseline}");
        if (moving == 120) Assert.True(grouped < 10 * 8192, $"Motion-only bytes over 10s: {grouped}");

        int Simulate(bool stagger)
        {
            const int count = 290;
            int period = ReplicaCrowdMotion.PeriodMs(count);
            var last = new long[count];
            var prev = new Signature[count];
            int bytes = 0;
            for (int t = 0; t < 10000; t += 50)
            {
                var frame = new ReplicaDeltaBatchPacket { SettlementKey = "stl_p_aaaaaaaaaaaa_12345",
                    HostFrameMs = 10000 + t, HostTicksGame = t * 60 / 1000, HostTimeSpeed = 1,
                    Sequence = (uint)(t / 50 + 1) };
                for (int i = 0; i < count; i++)
                {
                    int id = 35000 + 13 * i;
                    bool walk = i < moving;
                    int x = 32 + i / 16, z = 102 + i % 16;
                    int x64 = x * 64 + 32 + (walk ? t * (200 + i % 71) / 1000 : 0);
                    int path = walk ? (z << 16) | (180 + i % 8) : 0;
                    byte flags = (byte)((walk ? 8 : 0) | (i < 193 ? 16 : 0));
                    var sig = new Signature((ushort)x64, (ushort)(64 * z + 32), 1, 100, 17, flags, path, 0);
                    bool refresh = stagger ? ReplicaCrowdMotion.Refresh(id, frame.HostFrameMs, last[i], walk) : t % 2000 == 0;
                    if (t != 0 && !refresh && (!walk || stagger && ReplicaCrowdMotion.Defer(id, frame.HostFrameMs,
                        last[i], period, false, sig, prev[i]))) continue;
                    last[i] = frame.HostFrameMs;
                    prev[i] = sig;
                    frame.PawnDeltas.Add(new CompactPawnDelta { ThingId = id, X = x64 / 64f, Z = z + .5f,
                        HealthPercent = 100, MoodPercent = (byte)(85 + i % 5), Flags = flags, Rotation = 1,
                        PathSignature = path, DestX = 180.5f + i % 8, DestZ = z + .5f });
                }
                bytes += FrameCodec.Encode(frame).WireBytes;
            }
            return bytes;
        }
    }
}
