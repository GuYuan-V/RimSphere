using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;
using Xunit.Abstractions;

namespace RimSphere.Tests;

public sealed class CoordinatePlaybackTests(ITestOutputHelper output)
{
    // Compare the old coordinate-only path (map-wide time) and the new one
    // on exactly the same inputs. Another pawn keeps the map clock at 20 Hz.
    [Theory]
    [InlineData(60, 50)]
    [InlineData(120, 50)]
    [InlineData(120, 100)]
    [InlineData(120, 150)]
    [InlineData(120, 200)]
    [InlineData(120, 843)]
    [InlineData(120, 1750)]
    public void EachPawnCanRunOutOfCoordinatesIndependently(int fps, int gap)
    {
        var clock = new ReplicaPlaybackClock();
        var old = new ReplicaMotionTrack();
        var walk = new ReplicaWalkPlayback();
        double dt = 1000d / fps, lag = 0, peak = 0, oldPeak = 0;
        int update = 0, stalls = 0, oldStalls = 0, frames = 0, tiny = 0, recovered = 0;
        float x = 4.5f, cap = x, oldX = x;
        // End after a whole four-second cycle, including recovery from loss.
        for (int frame = 0; frame < fps * 32; frame++)
        {
            double now = frame * dt + .0001;
            while (update <= now)
            {
                clock.Receive(1000 + update, update, false);
                bool missing = gap > 200 ? update % 4000 >= 1000 && update % 4000 < 1000 + gap : update % gap != 0;
                if (!missing)
                {
                    cap = MathF.Round((4.5f + .004f * update) * 64) / 64;
                    old.Push(update + 1000, cap, 1, oldX, 1);
                    Assert.True(walk.Push(update + 1000, cap, 1, x, 1, 0, 256, 256, moving: true));
                }
                update += 50;
            }
            double time = clock.Advance(dt);
            float before = old.Sample(time).X;
            if (walk.NeedsRecovery)
            {
                walk.Recover(clear: true);
                recovered++;
            }
            float after = walk.Advance(time, dt, false).X;
            Assert.True(walk.UsingCoordinates);
            Assert.False(walk.Extending);
            Assert.InRange(after, x, cap);
            if (now > 4000)
            {
                if (after == x) stalls++;
                if (after - x < .1 * dt * .004) tiny++;
                if (before == oldX) oldStalls++;
                peak = Math.Max(peak, (after - x) * 250 / dt);
                oldPeak = Math.Max(oldPeak, (before - oldX) * 250 / dt);
                lag += now - (after - 4.5f) * 250;
                frames++;
            }
            oldX = before;
            x = after;
        }
        output.WriteLine($"coordinate {fps}fps gap={gap}ms still={oldStalls}->{stalls} of {frames}, slow={tiny}, peak={oldPeak:F2}->{peak:F2}, lag={lag/frames:F1}ms");
        if (gap <= 200)
        {
            Assert.Equal(0, stalls);
            Assert.True(tiny < frames / 100);
            Assert.InRange(peak, .995, 1.58);
            Assert.InRange(lag / frames, 0, gap + 60);
        }
        else
        {
            Assert.InRange(stalls, 1, oldStalls);
            Assert.Equal(8, recovered);
            Assert.InRange(peak, 1, 6.1);
            Assert.Equal(31950, walk.LastStamp - 1000);
            Assert.InRange(cap - x, 0f, .7f);
        }
    }

    [Fact]
    public void ClosedDoorDoesNotGetAnInventedWalkAcrossIt()
    {
        var walk = new ReplicaWalkPlayback();
        walk.Push(1000, 2, 5, 2, 5, 0, 64, 64, true);
        for (int i = 0; i < 90; i++) walk.Advance(1000, 10, false);
        walk.Push(1900, 6, 5, 2, 5, 0, 64, 64, true);
        Assert.True(walk.NeedsRecovery);
        walk.Recover(clear: false);
        Assert.Equal(6, walk.Advance(1900, 10, false).X);
    }

    [Fact]
    public void SwitchAndConfirmReliableStopEvenIfSameTimestampAlreadyDrawn()
    {
        var walk = new ReplicaWalkPlayback();
        float x = 5.5f;
        for (int i = 0; i < 80; i++)
        {
            float pos = 5.5f + i * .2f;
            uint path = 0;
            if (i < 20 || i >= 40)
            {
                path = ReplicaWalkRoute.Start((int)(pos + .5f) - (int)pos, 0);
                path = ReplicaWalkRoute.Append(path, 1, 0);
            }
            walk.Push(1000 + i * 50, pos, 7.5f, x, 7.5f, path, 64, 64, true);
            Assert.Equal(i >= 20 && i < 40, walk.UsingCoordinates);
            for (int j = 0; j < 5; j++)
            {
                var p = walk.Advance(1000 + i * 50, 10, false);
                Assert.InRange(p.X, x, x + .065f);
                x = p.X;
            }
        }
        walk.ConfirmStop(4800);
        Assert.True(walk.HasRoute);
        walk.ConfirmStop(4950);
        Assert.False(walk.HasRoute || walk.UsingCoordinates);
        for (int j = 0; j < 80; j++) walk.Advance(4950, 10, false);
        Assert.Equal(5.5f + 79 * .2f, walk.Advance(4950, 10, false).X);
    }

    [Fact]
    public void PauseCancelsCoordinateBufferAndOutageNeverGuessesPastDoor()
    {
        var w = new ReplicaWalkPlayback();
        w.Push(1000, 7, 12, 7, 12, 0, 25, 25, true);
        w.Push(1050, 7.3f, 12, 7, 12, 0, 25, 25, true);
        for (int i = 0; i < 120; i++)
            Assert.InRange(w.Advance(1100 + i * 10, 10, false).X, 7f, 7.3f);
        Assert.True(w.OutOfCoordinates);
        Assert.Equal(7.3f, w.Advance(3400, 10, true).X);
        Assert.False(w.UsingCoordinates || w.Extending);
        Assert.False(w.Push(1010, 1f, 12, 7.3f, 12, 0, 25, 25, true));
    }
}
