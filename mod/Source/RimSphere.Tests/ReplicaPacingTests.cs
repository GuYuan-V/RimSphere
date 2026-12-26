using RimSphere.Transport;
using Xunit;
using Xunit.Abstractions;

namespace RimSphere.Tests;

public sealed class ReplicaPacingTests(ITestOutputHelper output)
{
    // Feed 30 seconds of four-cells/second motion. "burst" means every packet
    // contains one 50 ms sample and the network releases several together.
    [Theory]
    [InlineData(60, 50, false)]
    [InlineData(120, 50, false)]
    [InlineData(120, 100, false)]
    [InlineData(60, 167, false)]
    [InlineData(120, 167, false)]
    [InlineData(144, 180, false)]
    [InlineData(120, 400, false)]
    [InlineData(60, 150, true)]
    [InlineData(120, 250, true)]
    [InlineData(60, 400, true)]
    [InlineData(120, 400, true)]
    [InlineData(144, 400, true)]
    [InlineData(120, 0, true)]
    public void PaceDeliveryGroupsWithoutSkippingTurnsOrRunningAhead(int fps, int gap, bool burst)
    {
        int[] schedule = gap == 0 ? [150, 350, 250, 400, 150, 200, 350, 100] : [gap];
        var clock = new ReplicaPlaybackClock();
        var track = new ReplicaMotionTrack();
        double dt = 1000d / fps;
        int due = 0, next = 0, group = 0, count = 0, stalls = 0, slow = 0;
        double lag = 0, maxSpeed = 0, lastHost = 0;
        float previous = 0;
        for (int i = 0; i < fps * 30; i++)
        {
            double now = i * dt;
            while (now + .00001 >= due)
            {
                while (next <= due)
                {
                    lastHost = 1000 + next;
                    clock.Receive(lastHost, due, false);
                    track.Push(lastHost, next * .004f, 1, previous, 1);
                    if (!burst) break;
                    next += 50;
                }
                due += schedule[group++ % schedule.Length];
                if (!burst) next = due;
            }
            var renderMs = clock.Advance(dt);
            Assert.True(renderMs <= lastHost);
            var point = track.Sample(renderMs);
            Assert.True(point.X >= previous);
            if (now > 3000)
            {
                double speed = (point.X - previous) * 250 / dt;
                if (speed == 0) stalls++;
                if (speed < .1) slow++;
                maxSpeed = Math.Max(maxSpeed, speed);
                lag += now - point.X * 250;
                count++;
            }
            previous = point.X;
        }
        lag /= count;
        output.WriteLine($"{fps} FPS {gap}ms burst={burst}, stalls/s={stalls / 27d:F1}, <10%/s={slow / 27d:F1}, lag={lag:F1}ms, peak speed={maxSpeed:F2}x");
        Assert.Equal(0, stalls);
        Assert.InRange(slow, 0, gap == 0 ? count / 40 : 0);
        Assert.InRange(maxSpeed, 1 - .001, 1.16);
        // A long group can take its natural duration to play. The stable
        // low-latency case must still deliver positions in less than 70 ms.
        Assert.InRange(lag, 0, gap == 0 ? 400 : gap + 20);
        Assert.InRange(clock.BufferMs, 68, 195);
    }

    [Fact]
    public void ReorderedPacketsPauseAndOutageCannotUndoConfirmedMotion()
    {
        var clock = new ReplicaPlaybackClock();
        var track = new ReplicaMotionTrack();
        void Push(int stamp, float x, float z, bool paused = false)
        {
            clock.Receive(stamp, stamp + 78, paused);
            track.Push(stamp, x, z, 4, 3);
        }
        Push(1000, 4, 3);
        Push(1050, 5, 3);
        Push(1100, 5, 4);
        Assert.Equal(3f, track.Sample(1030).Z);
        Assert.Equal(5f, track.Sample(1080).X);
        Push(1100, 5, 4, true);
        Push(1090, 4, 3);
        Assert.Equal(1100, clock.Advance(16));
        Assert.Equal(4f, track.Sample(clock.RenderMs).Z);
        Push(1200, 5, 4);
        Assert.True(clock.Advance(8) >= 1100);
        Push(1250, 5, 4.2f);
        for (int i = 0; i < 1200; i++) clock.Advance(8);
        Assert.Equal(1250, clock.RenderMs);
        Assert.Equal(4.2f, track.Sample(clock.RenderMs).Z);
        Push(10594, 9, 7);
        Assert.Equal(9f, track.Sample(clock.Advance(8)).X);
        Assert.InRange(clock.RenderMs, 10594 - 70, 10594);
        Assert.Equal(68, clock.BufferMs);
    }

    [Fact]
    public void ATemporaryBurstDoesNotPermanentlyIncreaseGoodLinkLatency()
    {
        var clock = new ReplicaPlaybackClock();
        clock.Receive(1000, 0, false);
        clock.Advance(10);
        for (int i = 1; i <= 8; i++) clock.Receive(1000 + i * 50, 400, false);
        clock.Advance(10);
        Assert.True(clock.BufferMs > 150);
        for (int ms = 10; ms <= 6000; ms += 10)
        {
            if (ms % 50 == 0) clock.Receive(1400 + ms, 400 + ms, false);
            clock.Advance(10);
        }
        Assert.InRange(clock.BufferMs, 68, 69);
        Assert.InRange(7400 - clock.RenderMs, 50, 70);
    }
}
