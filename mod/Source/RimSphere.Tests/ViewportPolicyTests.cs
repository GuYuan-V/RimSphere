using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;
using Xunit.Abstractions;
using Signature = RimSphere.Protocol.ReplicaViewportPolicy.PawnSignature;

namespace RimSphere.Tests;

public sealed class ViewportPolicyTests(ITestOutputHelper output)
{
    private static ReplicaViewportPacket Camera(string viewer = "first", uint id = 17) => new()
    {
        ViewerId = viewer, SnapshotId = id, Active = true, SettlementKey = "home",
        MinX = 80, MaxX = 140, MinZ = 80, MaxZ = 105
    };

    private static ReplicaViewportPolicy Ready()
    {
        var policy = new ReplicaViewportPolicy();
        policy.Expect("first", 17);
        policy.Report(Camera(), 300, 250, 0);
        Assert.True(policy.Ready(1, 0));
        return policy;
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(12, 0)]
    [InlineData(13, 185)]
    [InlineData(28, 185)]
    [InlineData(29, 235)]
    [InlineData(52, 235)]
    [InlineData(53, 330)]
    public void ProtectsEdgesAndCorners(int distance, int interval)
    {
        var views = Ready();
        Assert.Equal(interval, views.IntervalMs(80 - distance, 80 - distance, 8));
        Assert.Equal(interval, views.IntervalMs(140 + distance, 105 + distance, 8));
        Assert.Equal(interval, views.IntervalMs(90, 80 - distance, 8));
        Assert.Equal(interval, views.IntervalMs(140 + distance, 90, 8 | 32));
    }

    [Fact]
    public void EveryViewerMustHaveAFreshValidCameraForThisSnapshot()
    {
        var views = Ready();
        Assert.False(views.Ready(0, 10));
        Assert.False(views.Ready(2, 10));
        Assert.True(views.Ready(1, 2999));
        Assert.False(views.Ready(1, 3000));
        views.Expect("first", 18);
        views.Report(Camera("first", 17), 300, 250, 10);
        views.Report(Camera("other", 18), 300, 250, 10);
        Assert.False(views.Ready(1, 10));
        var camera = Camera("first", 18);
        views.Report(camera, 300, 250, 10);
        Assert.True(views.Ready(1, 10));
        Assert.False(views.Ready(1, 9));
        views.Report(camera, 140, 250, 20);
        Assert.False(views.Ready(1, 20));
        views.Report(camera, 300, 105, 30);
        Assert.False(views.Ready(1, 30));
        camera.MinX = 150;
        views.Report(camera, 300, 250, 40);
        Assert.False(views.Ready(1, 40));
        camera.MinX = 80;
        views.Report(camera, 300, 250, 50);
        Assert.True(views.Ready(1, 50));
        camera.Active = false;
        views.Report(camera, 300, 250, 51);
        Assert.False(views.Ready(1, 51));
    }

    [Fact]
    public void HostDisablingViewportRequiresFullRefreshAndNewCameraOnResume()
    {
        var views = Ready();
        Assert.True(views.BeginSample(true, 1, 10));
        Assert.True(ReplicaViewportPolicy.Defer(views.IntervalMs(299, 249, 8), 330, 40, 8, 0));
        Assert.False(views.BeginSample(false, 1, 50));
        Assert.True(views.FullRefreshPending);
        Assert.Equal(0, views.IntervalMs(299, 249, 8));
        // An enqueue failure must not lose the catch-up sample.
        Assert.False(views.BeginSample(false, 1, 100));
        Assert.True(views.FullRefreshPending);
        views.ConfirmFullRefresh();
        views.Report(Camera(), 300, 250, 110);
        Assert.False(views.BeginSample(false, 1, 120));
        Assert.False(views.FullRefreshPending);
        Assert.False(views.BeginSample(true, 1, 130));
        views.Report(Camera(id: 16), 300, 250, 140);
        Assert.False(views.BeginSample(true, 1, 150));
        views.Report(Camera(), 300, 250, 160);
        Assert.True(views.BeginSample(true, 1, 170));
    }

    [Fact]
    public void OneGuestOptingOutRestoresFullMapEvenAcrossRapidToggle()
    {
        var views = Ready();
        var second = Camera("other", 4);
        views.Expect("other", 4);
        views.Report(second, 300, 250, 10);
        Assert.True(views.BeginSample(true, 2, 10));
        second.Active = false;
        views.Report(second, 300, 250, 14);
        Assert.True(views.FullRefreshPending);
        Assert.False(views.UsingViews);
        second.Active = true;
        views.Report(second, 300, 250, 15);
        Assert.False(views.BeginSample(true, 2, 60));
        Assert.False(ReplicaViewportPolicy.Defer(views.IntervalMs(299, 249, 8), 330, 50, 2, 0));
        views.ConfirmFullRefresh();
        Assert.True(views.BeginSample(true, 2, 110));
        second.Active = false;
        views.Report(second, 300, 250, 120);
        Assert.False(views.BeginSample(true, 2, 150));
        views.ConfirmFullRefresh();
        Assert.False(views.BeginSample(true, 2, 200));
        Assert.False(views.FullRefreshPending);
        Assert.Equal(0, views.IntervalMs(299, 249, 8));
    }

    [Fact]
    public void TwoDistantCamerasShareFullSpeedWithoutCoveringTheGap()
    {
        var views = Ready();
        var right = Camera("second", 19);
        right.MinX = 260;
        right.MaxX = 290;
        views.Expect("second", 19);
        Assert.False(views.Ready(2, 10));
        views.Report(right, 300, 250, 10);
        Assert.True(views.Ready(2, 20));
        Assert.Equal(0, views.IntervalMs(100, 90, 8));
        Assert.Equal(0, views.IntervalMs(270, 90, 8));
        Assert.Equal(330, views.IntervalMs(200, 90, 8));
        views.Remove("second");
        Assert.True(views.Ready(1, 20));
        Assert.Equal(330, views.IntervalMs(270, 90, 8));
    }

    [Fact]
    public void ZoomOrJumpPromotesTheNextSampleWithoutWaitingForPreviousDeadline()
    {
        var views = Ready();
        var camera = Camera();
        int last = views.IntervalMs(214, 95, 8);
        Assert.True(ReplicaViewportPolicy.Defer(last, last, 50, 1, -2));
        foreach (ushort edge in new ushort[] { 165, 195, 220 })
        {
            camera.MaxX = edge;
            views.Report(camera, 300, 250, edge);
            int rate = views.IntervalMs(214, 95, 8);
            Assert.True(rate < last);
            Assert.False(ReplicaViewportPolicy.Defer(rate, last, 50, 1, -2));
            last = rate;
        }
        camera.MinX = 210;
        views.Report(camera, 300, 250, 340);
        Assert.Equal(330, views.IntervalMs(100, 95, 8));
        Assert.Equal(0, views.IntervalMs(214, 95, 8));
    }

    [Fact]
    public void OnlyMinorMovementIsDeferrable()
    {
        var views = Ready();
        foreach (byte flags in new byte[] { 0, 9, 10, 12, 24, 56 })
            Assert.Equal(0, views.IntervalMs(5, 5, flags));
        var first = new Signature(300, 500, 1, 97, 16, 8, 123, 12);
        Assert.True(first.SameState(first with { QX = 301, QZ = 501, WalkRoute = 123 }));
        Assert.False(first.SameState(first with { Flags = 0 }));
        Assert.False(first.SameState(first with { Rot = 2 }));
        Assert.False(first.SameState(first with { Hp = 96 }));
        Assert.False(first.SameState(first with { MoodBucket = 15 }));
        Assert.False(first.SameState(first with { PathSig = 777 }));
        Assert.False(ReplicaViewportPolicy.Defer(330, 0, 50, 10, 10));
        Assert.False(ReplicaViewportPolicy.Defer(330, 330, 50, 160, 0));
        Assert.False(ReplicaViewportPolicy.Defer(330, 330, 50, 0, -160));
        Assert.False(ReplicaViewportPolicy.Defer(330, 330, 330, 1, 1));
        Assert.False(ReplicaViewportPolicy.Defer(330, 330, -1, 1, 1));
    }

    [Fact]
    public void EncodedMotionWithNearAndDistantWalkersPreservesAllNearSamples()
    {
        // 10 s, 20 observations/s. Half use a straight route, half require coordinates.
        var normal = Simulate(false);
        var limited = Simulate(true);
        output.WriteLine($"Host movement: rows {normal.rows} -> {limited.rows}, " +
            $"framed bytes {normal.bytes} -> {limited.bytes}, near rows {limited.near.Count}");
        Assert.Equal(normal.near, limited.near);
        Assert.True(limited.bytes < normal.bytes);
        Assert.True(limited.rows < normal.rows);
    }

    private static (int rows, int bytes, List<(int, int, uint)> near) Simulate(bool limit)
    {
        var views = Ready();
        var actors = Enumerable.Range(0, 32).Select(_ => new ReplicaWalkPolicy()).ToArray();
        var near = new List<(int, int, uint)>();
        int[] last = new int[32];
        int rows = 0, bytes = 0;
        for (int t = 0; t < 10000; t += 50)
        {
            if (t % 1000 == 0) views.Report(Camera(), 300, 250, t);
            var frame = new ReplicaDeltaBatchPacket { SettlementKey = "home", HostTimeSpeed = 1,
                HostFrameMs = t + 10000, HostTicksGame = t * 60 / 1000, Sequence = (uint)(t / 50 + 1) };
            for (int i = 0; i < 32; i++)
            {
                float x = MathF.Round((82.5f + t * .004f + i % 5) * 64) / 64;
                int z = i < 4 ? 90 + i : 170 + i;
                int interval = limit && views.Ready(1, t) ? views.IntervalMs((int)x, z, 8) : 0;
                uint route = 0;
                if (interval > 0)
                {
                    int elapsed = t - last[i];
                    if (t > 0 && ReplicaViewportPolicy.Defer(interval, interval, elapsed, (int)(elapsed * .256), 0)) continue;
                    Assert.InRange(elapsed, 0, 350);
                }
                else
                {
                    if (i % 2 == 0)
                    {
                        route = ReplicaWalkRoute.Start((int)(x + .5f) - (int)x, 0);
                        for (int step = 0; step < 6; step++) route = ReplicaWalkRoute.Append(route, 1, 0);
                    }
                    var action = actors[i].Sample(t + 10000, x, z + .5f, route, false, i + 10000, 123, frame.PawnDeltas.Count);
                    if (!action.Send) continue;
                    route = action.Route;
                }
                last[i] = t;
                if (i < 4) near.Add((i, t, route));
                frame.PawnDeltas.Add(new CompactPawnDelta { ThingId = i + 10000, X = x, Z = z + .5f,
                    HealthPercent = 100, Flags = 8, WalkRoute = route, PathSignature = 123, DestX = 149, DestZ = z });
            }
            rows += frame.PawnDeltas.Count;
            bytes += FrameCodec.Encode(frame).WireBytes;
        }
        return (rows, bytes, near);
    }

    [Fact]
    public void StackedFloorViewportCoversLowerBandsAndNotUpperBands()
    {
        const int slot = 252;
        var views = new ReplicaViewportPolicy();
        views.SetBandSlot(slot);
        views.Expect("first", 21);
        // Camera on Band 2 (z = 550..610 -> local z = 46..106)
        views.Report(new ReplicaViewportPacket
        {
            ViewerId = "first", SnapshotId = 21, Active = true, SettlementKey = "home",
            MinX = 80, MaxX = 140, MinZ = 2 * slot + 46, MaxZ = 2 * slot + 106
        }, 250, 3 * slot, 0);
        Assert.True(views.Ready(1, 0));
        Assert.True(views.BeginSample(true, 1, 0));

        // Same floor directly in view -> full rate
        Assert.Equal(0, views.IntervalMs(100, 2 * slot + 68, 8));
        Assert.True(views.IsNearAnyView(100, 2 * slot + 68));
        // Lower floor Band 1 directly underneath -> full rate (Open air stacked view)
        Assert.Equal(0, views.IntervalMs(100, 1 * slot + 68, 8));
        Assert.True(views.IsNearAnyView(100, 1 * slot + 68));
        // Lower floor Band 0 directly underneath -> full rate
        Assert.Equal(0, views.IntervalMs(100, 0 * slot + 68, 8));
        Assert.True(views.IsNearAnyView(100, 0 * slot + 68));
        // Distant X/Z on lower floor stays throttled
        Assert.True(views.IntervalMs(230, 1 * slot + 230, 8) > 0);
        Assert.False(views.IsNearAnyView(230, 1 * slot + 230));

        // Camera moved down to Band 1 -> Band 2 (above camera) is NOT covered underneath
        views.Report(new ReplicaViewportPacket
        {
            ViewerId = "first", SnapshotId = 21, Active = true, SettlementKey = "home",
            MinX = 80, MaxX = 140, MinZ = 1 * slot + 46, MaxZ = 1 * slot + 106
        }, 250, 3 * slot, 10);
        Assert.True(views.BeginSample(true, 1, 10));
        Assert.True(views.IntervalMs(100, 2 * slot + 68, 8) > 0);
        Assert.False(views.IsNearAnyView(100, 2 * slot + 68));
        Assert.Equal(0, views.IntervalMs(100, 0 * slot + 68, 8));
    }
}
