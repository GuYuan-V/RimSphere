using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;
using Xunit.Abstractions;

namespace RimSphere.Tests;

public sealed class WalkPlaybackTests(ITestOutputHelper output)
{
    private static uint East(float x)
    {
        int cell = (int)MathF.Floor(x + .5f);
        uint route = ReplicaWalkRoute.Start(cell - (int)x, 0);
        for (int i = 0; i < 6; i++) route = ReplicaWalkRoute.Append(route, 1, 0);
        return route;
    }

    // The sender quantizes every position. Only the affected pawn is missing
    // samples in "single". In "burst" both channels catch up in the same draw.
    [Theory]
    [InlineData(120, 0, "single")]
    [InlineData(60, 100, "single")]
    [InlineData(120, 100, "single")]
    [InlineData(120, 300, "single")]
    [InlineData(120, 700, "single")]
    [InlineData(120, 100, "checkpoints")]
    [InlineData(120, 300, "checkpoints")]
    [InlineData(120, 700, "checkpoints")]
    [InlineData(120, 300, "burst")]
    [InlineData(120, 700, "burst")]
    [InlineData(120, 700, "all")]
    [InlineData(144, 484, "all")]
    [InlineData(120, 1781, "all")]
    [InlineData(120, 3750, "all")]
    public void IntermittentDelivery(int fps, int gap, string mode)
    {
        double dt = 1000d / fps;
        const float z = 7.5f;
        var clock = new ReplicaPlaybackClock();
        var track = new ReplicaMotionTrack();
        var walk = new ReplicaWalkPlayback();
        var cadence = new ReplicaWalkCadence();
        float oldX = 5.5f, x = oldX;
        int next = 0, stalls = 0, oldStalls = 0, frames = 0;
        double max = 0, oldMax = 0, lag = 0, minLag = 1e9;
        int period = gap > 2000 ? 6000 : 3000;
        for (int i = 0; i < fps * 30; i++)
        {
            double now = i * dt + .00001;
            bool Missing(double ms) => ms % period >= 1000 && ms % period < 1000 + gap;
            if (!Missing(now) || mode == "single")
                while (next <= now)
                {
                    double stamp = next + 1000;
                    if (mode != "all" || !Missing(next))
                        clock.Receive(stamp, Math.Floor(now / 15.625) * 15.625, false);
                    if (mode == "burst" || !Missing(next))
                    {
                        float px = MathF.Round((5.5f + next * .004f) * 64) / 64;
                        track.Push(stamp, px, z, oldX, z);
                        if (mode != "checkpoints" || cadence.ShouldSend((long)stamp, px, z, East(px), false))
                            walk.Push(stamp, px, z, x, z, East(px), 256, 256);
                    }
                    else if (mode == "checkpoints")
                    {
                        float px = MathF.Round((5.5f + next * .004f) * 64) / 64;
                        cadence.ShouldSend((long)stamp, px, z, East(px), false);
                    }
                    next += 50;
                }
            var shared = clock.Advance(dt);
            float before = track.Sample(shared).X;
            var after = walk.Advance(shared, dt, false);
            if (now > period)
            {
                if (before == oldX) oldStalls++;
                if (after.X == x) stalls++;
                oldMax = Math.Max(oldMax, (before - oldX) * 250 / dt);
                max = Math.Max(max, (after.X - x) * 250 / dt);
                double behind = now - (after.X - 5.5) * 250;
                lag += behind;
                minLag = Math.Min(minLag, behind);
                frames++;
            }
            Assert.Equal(z, after.Z);
            Assert.True(after.X >= x - .001f, $"backward at {now}: {x} -> {after.X}");
            oldX = before;
            x = after.X;
        }
        output.WriteLine($"{fps}fps {mode} {gap}ms, still/s={oldStalls * fps / (double)frames:F1}->{stalls * fps / (double)frames:F1}, max speed={oldMax:F2}->{max:F2}x, lag={lag/frames:F1}ms, min lag={minLag:F1}ms");
        if (gap <= 700)
        {
            Assert.Equal(0, stalls);
            Assert.InRange(max, .99, 1.57);
            Assert.InRange(lag / frames, 40, 110);
            Assert.True(minLag >= 0);
        }
        else
        {
            Assert.True(stalls > 0 && stalls < oldStalls);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealTickCadenceWithJitterReorderingAndIntermittentDropouts(bool sparse)
    {
        const int fps = 120;
        const double dt = 1000d / fps;
        var walk = new ReplicaWalkPlayback();
        var clock = new ReplicaPlaybackClock();
        var random = new Random(12026);
        var cadence = new ReplicaWalkCadence();
        int sent = 0;
        var deliveries = new List<(int arrive, int stamp, float px)>();
        // 60 Hz game, an extra host frame on some captures, missing UDP
        // groups and occasional TCP checkpoints arriving long after UDP.
        for (int ms = 0; ms < 30000; ms += 50)
        {
            int ticks = ms * 60 / 1000 + (random.Next(4) == 0 ? 1 : 0);
            int stamp = (int)Math.Round(ticks * 1000d / 60);
            float x = MathF.Round((5.5f + ticks / 15f) * 64) / 64;
            if (sparse && !cadence.ShouldSend(1000 + stamp, x, 7.5f, East(x), false)) continue;
            sent++;
            if (ms % 2600 is < 1000 or > 1400 && random.Next(5) != 0)
                deliveries.Add((stamp + random.Next(20, 90), stamp, x));
            if (sparse || ms % 200 == 0) deliveries.Add((stamp + 300 + random.Next(800), stamp, x));
        }
        deliveries.Sort();
        int index = 0, still = 0, backwards = 0;
        float prior = 5.5f;
        double peak = 0;
        for (int i = 0; i < fps * 30; i++)
        {
            var now = i * dt;
            while (index < deliveries.Count && deliveries[index].arrive <= now)
            {
                var (arrival, stamp, x) = deliveries[index++];
                clock.Receive(1000 + stamp, arrival, false);
                walk.Push(1000 + stamp, x, 7.5f, prior, 7.5f, East(x), 256, 256);
            }
            if (!walk.Track.HasSamples) continue;
            var draw = walk.Advance(clock.Advance(dt), dt, false);
            if (now > 1000)
            {
                if (draw.X == prior) still++;
                if (draw.X < prior) backwards++;
                peak = Math.Max(peak, (draw.X - prior) * 250 / dt);
            }
            prior = draw.X;
        }
        output.WriteLine($"mixed: sent={sent}, still={still}, backward={backwards}, peak={peak:F2}");
        if (sparse) Assert.InRange(sent, 100, 235);
        Assert.InRange(peak, 1, 1.7);
        Assert.Equal(0, backwards);
        Assert.Equal(0, still);
    }

    [Fact]
    public void CheckpointsTrackTheSameRouteAndDoNotSuppressAChange()
    {
        var cadence = new ReplicaWalkCadence();
        var times = new List<int>();
        for (int ms = 0; ms < 30000; ms += 50)
        {
            float x = MathF.Round((5.5f + ms * .004f) * 64) / 64;
            if (cadence.ShouldSend(1000 + ms, x, 7.5f, East(x), false)) times.Add(ms);
        }
        Assert.Equal(0, times[0]);
        Assert.Equal(50, times[1]);
        Assert.Equal(151, times.Count);
        Assert.All(times.Zip(times.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 50, 200));
        Assert.True(cadence.ShouldSend(31000, 125.5f, 7.5f, East(125.5f), true));
        Assert.False(cadence.ShouldSend(31050, 125.7f, 7.5f, East(125.7f), false));
        // A turn appears ahead even though the position, speed and end goal still agree.
        var turn = ReplicaWalkRoute.Append(ReplicaWalkRoute.Start(1, 0), 0, -1);
        Assert.True(cadence.ShouldSend(31100, 125.9f, 7.5f, turn, false));
        Assert.True(cadence.ShouldSend(31150, 126.0f, 7.5f, 0, false));
        Assert.True(cadence.ShouldSend(31200, 126.1f, 7.5f, East(126.1f), false));
        Assert.True(cadence.ShouldSend(31250, 126.3f, 7.5f, East(126.3f), false));
        Assert.True(cadence.ShouldSend(31300, 126.8f, 7.5f, East(126.8f), false));
    }

    [Fact]
    public void FollowsCornerEndsAtLastConfirmedWaypointAndNeverInventsDestination()
    {
        var w = new ReplicaWalkPlayback();
        var route = ReplicaWalkRoute.Append(ReplicaWalkRoute.Start(1, 0), 0, 1);
        w.Push(1000, 5.5f, 7.5f, 5.5f, 7.5f, route, 16, 16);
        w.Push(1050, 5.75f, 7.5f, 5.5f, 7.5f, route, 16, 16);
        bool turned = false;
        for (int i = 0; i < 240; i++)
        {
            var draw = w.Advance(1050, 10, false);
            Assert.InRange(draw.X, 5.5f, 6.5f);
            Assert.InRange(draw.Z, 7.5f, 8.5f);
            if (draw.Z > 7.65f)
            {
                Assert.True(draw.X > 6.45f);
                turned = true;
            }
        }
        Assert.True(turned && w.Waiting);
        Assert.Equal(8.5f, w.Advance(1050, 10, false).Z);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(255u)]
    [InlineData(0x5_1Au)]
    [InlineData(0x6_1Au)]
    public void NoWalkingOnMissingInvalidOrOffMapRoute(uint route)
    {
        var w = new ReplicaWalkPlayback();
        w.Push(1000, 14.5f, 7.5f, 14.5f, 7.5f, route, 16, 16);
        w.Push(1050, 14.75f, 7.5f, 14.5f, 7.5f, route, 16, 16);
        Assert.False(w.HasRoute);
        for (int i = 0; i < 125; i++) Assert.Equal(14.75f, w.Advance(1050, 8, false).X);
    }

    [Fact]
    public void StopsEvenWhenPauseHasNoPawnChangesAndRejectsLateSamples()
    {
        var w = new ReplicaWalkPlayback();
        w.Push(1000, 5.5f, 7.5f, 5.5f, 7.5f, East(5.5f), 16, 16);
        w.Push(1050, 5.75f, 7.5f, 5.5f, 7.5f, East(5.75f), 16, 16);
        Assert.False(w.Push(1025, 2, 7.5f, 5.5f, 7.5f, 0, 16, 16));
        for (int i = 0; i < 30; i++) w.Advance(1050, 10, false);
        Assert.True(w.Extending);
        Assert.Equal(5.75f, w.Advance(1200, 10, true).X);
        Assert.Equal(5.75f, w.Advance(1400, 10, false).X);
        Assert.False(w.HasRoute);
    }

    [Fact]
    public void SpeedAndDistanceAreBoundedAndStandstillConverges()
    {
        var w = new ReplicaWalkPlayback();
        w.Push(1000, 5.5f, 7.5f, 5.5f, 7.5f, East(5.5f), 16, 16);
        w.Push(1050, 6.5f, 7.5f, 5.5f, 7.5f, East(6.5f), 16, 16);
        for (int i = 0; i < 500; i++)
            Assert.InRange(w.Advance(1050, 10, false).X, 5.5f, 6.5f + ReplicaWalkPlayback.MaxDistance);
        Assert.True(w.Waiting);
        w.Push(2000, 9.5f, 7.5f, 10.5f, 7.5f, 0, 16, 16);
        for (int i = 0; i < 120; i++) w.Advance(2000, 10, false);
        Assert.Equal(9.5f, w.Advance(2000, 10, false).X);
        Assert.False(w.Extending);
    }

    [Fact]
    public void ReliableRouteSurvivesRoundTripAndStopsAreNeverThinned()
    {
        var f = new ReplicaDeltaBatchPacket { SettlementKey = "a", HostFrameMs = 1000, HostTimeSpeed = 1,
            PawnDeltas = [new() { ThingId = 1, X = 5.5f, Z = 7.5f, Flags = 8, WalkRoute = East(5.5f) }] };
        uint OriginalRoute() => Assert.IsType<ReplicaDeltaBatchPacket>(PacketRegistry.DeserializePayload(f.Type,
            PacketRegistry.SerializePayload(f))).PawnDeltas.Single().WalkRoute;
        Assert.Equal(East(5.5f), OriginalRoute());
        f.TargetViewerId = "attacker";
        Assert.Equal(0u, OriginalRoute());
        f.TargetViewerId = "";
        f.HostTimeSpeed = 0;
        Assert.Equal(0u, OriginalRoute());
        f.HostTimeSpeed = 1;
        var relay = new ReplicaMotionRelay();
        relay.Reset("a", 1);
        Assert.False(relay.CanSkipDuplicate(f, true));
        f.HostFrameMs += 50;
        Assert.True(relay.CanSkipDuplicate(f, true));
        f.PawnDeltas[0].WalkRoute = 0;
        f.HostFrameMs += 50;
        Assert.False(relay.CanSkipDuplicate(f, true));
    }
}
