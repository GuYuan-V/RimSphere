using System.Numerics;
using RimSphere.Protocol;
using Xunit;
using static RimSphere.Protocol.ReplicaCrowdVisuals;

namespace RimSphere.Tests;

public sealed class CrowdVisualTests
{
    [Fact]
    public void OnlyShortMidFlightIntervalsCanBeGrouped()
    {
        foreach (var kind in Enum.GetValues<CombatVisualKind>())
        {
            Assert.Equal(kind == CombatVisualKind.ProjectileFlight, HoldFlight(true, false, kind, 3, 50));
            Assert.False(HoldFlight(true, true, kind, 3, 50));
            Assert.False(HoldFlight(false, false, kind, 3, 50));
            Assert.False(HoldFlight(true, false, kind, 6, 50));
            Assert.False(HoldFlight(true, false, kind, 3, 90));
            Assert.False(HoldFlight(true, false, kind, 0, 0));
            Assert.Equal(kind == CombatVisualKind.ProjectileFlight, HoldSecond(true, kind, true, 6, 100));
            Assert.False(HoldSecond(true, kind, false, 6, 100));
            Assert.False(HoldSecond(false, kind, true, 6, 100));
            Assert.False(HoldSecond(true, kind, true, 8, 100));
            Assert.False(HoldSecond(true, kind, true, 6, 111));
        }
    }

    [Fact]
    public void PreserveUnexpectedTrajectorySpeedAndBallisticLift()
    {
        var start = new Vector3(10, 0, 20);
        var middle = new Vector3(11, 0, 20);
        var end = new Vector3(13, 0, 20);
        Assert.False(KeepMidpoint(start, middle, end, 2, 6));
        Assert.True(KeepMidpoint(start, middle + Vector3.UnitZ, end, 2, 6));
        Assert.True(KeepMidpoint(start, middle + Vector3.UnitY * .2f, end, 2, 6));
        Assert.True(KeepMidpoint(start, middle, end, 4, 6));
        Assert.True(KeepMidpoint(start, middle, end, 6, 6));
    }

    [Fact]
    public void AimWraparoundAndOppositeAngleAreSafeAndSelectionGetsExactCell()
    {
        Assert.True(ChangeAim(false, 1, 0, 255, 0, 0, 0));
        Assert.False(ChangeAim(true, 1, 0, 255, 0, 0, 0));
        Assert.True(ChangeAim(true, 0, 0, 0, 128, 0, 0));
        Assert.True(ChangeAim(true, 0, 0, 128, 0, 0, 0));
        Assert.True(ChangeAim(true, 0, 0, 128, 128, 0, 1));
        Assert.True(ChangeAim(true, 0, -3, 128, 128, 0, 0));
        Assert.True(ChangeAim(true, 0, 0, 128, 136, 0, 0));
        Assert.False(ChangeAim(true, -1, -1, 128, 132, 2, 1));
    }

    [Fact]
    public void ABeamCrossingTheViewAndAnOffscreenBlastWithVisibleRimAreDrawn()
    {
        var fx = new CombatVisualEvent { Kind = CombatVisualKind.InstantBeam, StartX = 1, StartZ = 20,
            TargetX = 111, TargetZ = 20 };
        Assert.True(InView(fx, 30, 70, 10, 30));
        Assert.False(InView(fx, 30, 70, 25, 30));
        fx.TargetLift = 10;
        Assert.True(InView(fx, 30, 70, 25, 30));
        fx = new() { Kind = CombatVisualKind.Explosion, StartX = 75, StartZ = 20,
            TargetX = 75, TargetZ = 20, Value = 6 };
        Assert.True(InView(fx, 30, 70, 10, 30));
        Assert.False(InView(fx, 30, 60, 10, 30));
    }

    [Fact]
    public void NearbySalvosAreCombinedButNeverAcrossProtectedCellsOrUsingDifferentSounds()
    {
        var cues = new ReplicaCrowdCues();
        var sound = new MapDeltaEvent { Kind = MapDeltaEventKind.SoundCue,
            Flags = (byte)ReplicaCue.Sound, DefName = "Shot_A", CellX = 80, CellZ = 90 };
        Assert.True(cues.Accept(sound, 100));
        Assert.True(cues.Accept(sound, 150)); // standard cadence without crowd
        cues.Track(10, 80, 90, true);
        cues.Track(12, 85, 90, true);
        cues.Track(14, 140, 90, true);
        Assert.True(cues.Accept(sound, 200));
        sound.CellX = 85;
        Assert.False(cues.Accept(sound, 250));
        sound.CellX = 140;
        Assert.True(cues.Accept(sound, 251));
        sound.CellX = 85;
        Assert.True(cues.Accept(sound, 345));
        sound.DefName = "Shot_B";
        Assert.True(cues.Accept(sound, 360));
        sound.Flags = (byte)ReplicaCue.Loop;
        Assert.True(cues.Accept(sound, 361));
        sound.Flags = (byte)ReplicaCue.Sound;
        cues.Track(17, 85, 90, false);
        Assert.True(cues.Accept(sound, 362));
        cues.Reset();
        Assert.False(cues.IsCrowdPawn(12));
        Assert.True(cues.Accept(sound, 363));
    }

    [Fact]
    public void RepeatedNpcKicksOnlyMergeForSameFacingWithinOneBurst()
    {
        var cues = new ReplicaCrowdCues();
        var fx = new MapDeltaEvent { Kind = MapDeltaEventKind.PawnEffect,
            Flags = (byte)ReplicaCue.Fire, ThingId = 2, Rotation = 255 };
        cues.Track(2, 2, 2, true);
        Assert.True(cues.Accept(fx, 200));
        fx.Rotation = 2;
        Assert.False(cues.Accept(fx, 250));
        fx.Rotation = 130;
        Assert.True(cues.Accept(fx, 260));
        Assert.True(cues.Accept(fx, 385));
        cues.Begin();
        cues.Track(2, 2, 2, false);
        cues.Track(3, 2, 2, true);
        Assert.True(cues.Accept(fx, 395)); // selected between samples
        fx.ThingId = 3;
        foreach (var kind in new[] { ReplicaCue.StopAim, ReplicaCue.Aim, ReplicaCue.Animation, ReplicaCue.StopAnimation })
        {
            fx.Flags = (byte)kind;
            Assert.True(cues.Accept(fx, 400));
            Assert.True(cues.Accept(fx, 405));
        }
        fx.Kind = MapDeltaEventKind.ThingSpawned;
        fx.Flags = (byte)ReplicaCue.Fire;
        Assert.True(cues.Accept(fx, 410));
        Assert.True(cues.Accept(fx, 415));
    }

    [Fact]
    public void CameraCoverageProtectsCrossingSegmentsAndLossRestoresAllImmediately()
    {
        var views = new ReplicaViewportPolicy();
        views.Expect("friend", 5);
        views.Report(new() { ViewerId = "friend", SnapshotId = 5, Active = true,
            MinX = 100, MaxX = 160, MinZ = 100, MaxZ = 135 }, 250, 250, 0);
        Assert.True(views.BeginSample(true, 1, 0));
        var cues = new ReplicaCrowdCues();
        cues.Begin(views);
        cues.Track(7, 50, 50, true);
        var fx = new MapDeltaEvent { Kind = MapDeltaEventKind.PawnEffect,
            Flags = (byte)ReplicaCue.Fire, ThingId = 7, CellX = 50, CellZ = 50 };
        Assert.False(cues.Accept(fx, 20));
        Assert.True(cues.VisibleFlight(50, 100, 225, 100));
        Assert.True(cues.VisibleFlight(79, 100, 85, 100));
        Assert.False(cues.VisibleFlight(49, 40, 50, 40));
        fx.ThingId = 8; // player/selected
        Assert.True(cues.Accept(fx, 30));
        Assert.False(views.BeginSample(true, 1, 3000));
        fx.ThingId = 7;
        Assert.True(cues.Accept(fx, 3010));
        Assert.True(cues.VisibleFlight(49, 40, 50, 40));
    }
}
