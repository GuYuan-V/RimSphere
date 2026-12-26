using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class WalkPolicyTests
{
    private static uint East(float x)
    {
        uint path = ReplicaWalkRoute.Start((int)(x + .5f) - (int)x, 0);
        for (int i = 0; i < 6; i++) path = ReplicaWalkRoute.Append(path, 1, 0);
        return path;
    }

    private static ReplicaWalkPolicy.Decision Move(ReplicaWalkPolicy policy, int ms,
        bool force = false, int destination = 164488, int step = 0)
    {
        float x = MathF.Round((5.5f + ms * .004f + step) * 64) / 64;
        return policy.Sample(10000 + ms, x, 7.5f, East(x), force, 2701, destination, 7);
    }

    [Theory]
    [InlineData(1, 42, 0)]
    [InlineData(64, 10000, 127)]
    [InlineData(8200, 16394752, 128)]
    [InlineData(int.MaxValue, int.MinValue, 511)]
    public void ComparesEncodedPawnPayloadsWithOptionalPreview(int id, int destination, int row)
    {
        var p = new CompactPawnDelta
        {
            ThingId = id, PathSignature = destination, X = 5.5f, Z = 7.5f, Flags = 8,
            WalkRoute = East(5.5f), DestX = 80.5f, DestZ = 7.5f
        };
        var decision = new ReplicaWalkPolicy().Sample(10000, p.X, p.Z, p.WalkRoute, false, id, destination, row);
        using var w = new BinaryPackWriter();
        p.Write(w);
        w.WriteVarInt32(id);
        w.WriteCoord16(p.X);
        w.WriteCoord16(p.Z);
        Assert.Equal(w.Length, decision.CoordinateBytes);
        w.WriteVarUInt32((uint)row);
        w.WriteInt32((int)p.WalkRoute);
        w.WriteInt32((int)p.WalkRoute);
        Assert.Equal(w.Length, decision.RouteBytes);
    }

    [Fact]
    public void StableWalkStartsImmediatelyAndPreservesStateAndStop()
    {
        var policy = new ReplicaWalkPolicy();
        int sent = 0;
        for (int ms = 0; ms < 30000; ms += 50)
        {
            var d = Move(policy, ms);
            if (d.Send) sent++;
            Assert.NotEqual(0u, d.Route);
            Assert.False(d.Switched);
            Assert.InRange(d.Error, 0, .08f);
            if (ms > 500) Assert.True(d.RouteBytes < d.CoordinateBytes);
        }
        Assert.Equal(151, sent);
        Assert.True(Move(policy, 30000, force: true).Send);
        Assert.True(Move(policy, 30050, destination: 998).Send);
        var stop = policy.Sample(40100, 125.75f, 7.5f, 0, true, 2701, 0, 0);
        Assert.True(stop.Switched && stop.Send);
        Assert.Equal(0u, stop.Route);
        Assert.Equal(WalkSwitchReason.NoRoute, stop.Reason);
        var repeat = policy.Sample(40150, 125.75f, 7.5f, 0, true, 2701, 0, 0);
        Assert.True(repeat.Send && !repeat.Switched);
        Assert.Equal(0u, repeat.Route);
    }

    [Fact]
    public void InitialPathRequestDoesNotForceTheFirstWalkIntoCooldown()
    {
        var policy = new ReplicaWalkPolicy();
        var pending = policy.Sample(9950, 5.5f, 7.5f, 0, true, 2701, 164488, 7);
        Assert.True(pending.Send && !pending.Switched && pending.Route == 0);
        Assert.NotEqual(0u, Move(policy, 0).Route);
        Assert.NotEqual(0u, Move(policy, 50).Route);
        var door = policy.Sample(10100, 5.875f, 7.5f, 0, true, 2701, 164488, 7);
        Assert.True(door.Send && door.Switched && door.Route == 0);
        Assert.Equal(0u, Move(policy, 150).Route);
        Assert.Equal(0u, Move(policy, 200).Route);
    }

    [Fact]
    public void CostSwitchIsLocalAndHysteresisProtectsRecovery()
    {
        var busy = new ReplicaWalkPolicy();
        var other = new ReplicaWalkPolicy();
        int falls = 0, returns = 0;
        for (int ms = 0; ms <= 2600; ms += 50)
        {
            var normal = Move(other, ms);
            Assert.NotEqual(0u, normal.Route);
            bool force = ms < 900;
            var d = Move(busy, ms, force);
            if (force) Assert.True(d.Send);
            if (ms < 350) Assert.NotEqual(0u, d.Route);
            if (ms is >= 350 and < 1500) Assert.Equal(0u, d.Route);
            if (!d.Switched) continue;
            Assert.True(d.Send);
            if (d.Reason == WalkSwitchReason.Traffic)
            {
                falls++;
                Assert.True(d.RouteBytes > d.CoordinateBytes);
            }
            else
            {
                returns++;
                Assert.Equal(WalkSwitchReason.Stable, d.Reason);
                Assert.True(d.RouteBytes * 5 <= d.CoordinateBytes * 4);
                Assert.NotEqual(0u, d.Route);
            }
        }
        Assert.Equal(1, falls);
        Assert.Equal(1, returns);
    }

    [Fact]
    public void ADeviationCorrectsAtTheSameStampAndRequiresStableSamplesToResume()
    {
        var policy = new ReplicaWalkPolicy();
        for (int ms = 0; ms <= 600; ms += 50) Move(policy, ms);
        var deviation = Move(policy, 650, step: 1);
        Assert.True(deviation.Send && deviation.Switched);
        Assert.Equal(WalkSwitchReason.Deviation, deviation.Reason);
        Assert.InRange(deviation.Error, .94f, 1.07f);
        Assert.Equal(0u, deviation.Route);
        int resumed = 0;
        for (int ms = 700; ms <= 3000; ms += 50)
        {
            var d = Move(policy, ms, step: 1);
            if (ms < 1300) Assert.True(d.Send && d.Route == 0);
            if (d.Reason == WalkSwitchReason.Stable)
            {
                Assert.True(d.Send);
                resumed = ms;
            }
        }
        Assert.InRange(resumed, 1300, 3000);
    }

    [Fact]
    public void ExpectedCornerDoesNotTriggerDeviationButRepeatedTurnsDo()
    {
        var p = new ReplicaWalkPolicy();
        uint turn = ReplicaWalkRoute.Append(ReplicaWalkRoute.Start(0, 0), 0, 1);
        p.Sample(1000, 6f, 5.5f, turn, false, 1, 99, 0);
        p.Sample(1050, 6.25f, 5.5f, turn, false, 1, 99, 0);
        uint north = ReplicaWalkRoute.Append(ReplicaWalkRoute.Start(0, 1), 0, 1);
        var corner = p.Sample(1150, 6.5f, 5.75f, north, true, 1, 99, 0);
        Assert.True(corner.Send && !corner.Switched);
        Assert.InRange(corner.Error, 0, .001f);
        var next = p.Sample(1200, 6.25f, 5.75f, ReplicaWalkRoute.Start(-1, 0), true, 1, 99, 0);
        Assert.True(next.Send);
        var again = p.Sample(1250, 6.25f, 5.5f, ReplicaWalkRoute.Start(0, -1), true, 1, 99, 0);
        Assert.Equal(WalkSwitchReason.Unstable, again.Reason);
        Assert.True(again.Switched && again.Send && again.Route == 0);
    }

    [Fact]
    public void SparseSamplesDoNotReuseOldSpeedAfterAHostHitch()
    {
        var policy = new ReplicaWalkPolicy();
        for (int ms = 0; ms <= 300; ms += 50) Move(policy, ms);
        var gap = Move(policy, 1150);
        Assert.True(gap.Switched && gap.Send && gap.Route == 0);
        Assert.Equal(WalkSwitchReason.Unstable, gap.Reason);
        Assert.Equal(0, gap.Error);
        Assert.True(Move(policy, 1200).Send);
    }
}
