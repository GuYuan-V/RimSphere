using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;
using Cell = RimSphere.Protocol.ReplicaSelectionPath.Cell;

namespace RimSphere.Tests;

public sealed class ReplicaSelectionPathTests
{
    private static MapDeltaEvent Route(string steps = "666666668877") => new()
    {
        Kind = MapDeltaEventKind.PawnSelectionPath, Flags = 1, CellX = 10, CellZ = 5,
        IntValue = 44, ThingId = 777, Label = steps
    };

    [Fact]
    public void HidingAndShowingLongSelectedPathsKeepsUpWithThePawn()
    {
        var path = new ReplicaSelectionPath();
        path.Receive(Route(new string('6', 50)), 80, 80);
        for (float x = 9.5f; x < 45f; x++)
            Assert.True(path.Remaining(x, 5.5f, visible: false).IsEmpty);
        Assert.Equal(new Cell(45, 5), path.Remaining(44.5f, 5.5f, visible: true)[0]);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void PathLineAndPlaybackAreIndependent(bool playback, bool visible)
    {
        var path = new ReplicaSelectionPath();
        var route = ReplicaWalkRoute.Append(ReplicaWalkRoute.Start(1, 0), 1, 0);
        var pawn = new CompactPawnDelta { Flags = 8, X = 9.5f, Z = 5.5f, PathSignature = 44, WalkRoute = route };
        var walk = new ReplicaWalkPlayback();
        path.Observe(pawn);
        Assert.True(walk.Push(100, pawn.X, pawn.Z, pawn.X, pawn.Z, pawn.WalkRoute, 80, 80, true, playback));
        Assert.Equal(playback, walk.HasRoute);
        Assert.Equal(!playback, walk.UsingCoordinates);
        Assert.Equal(visible, !path.Remaining(pawn.X, pawn.Z, visible).IsEmpty);
        // Explicitly selected routes remain available even in a coordinates-only room.
        pawn.WalkRoute = 0;
        path.Receive(Route(), 80, 80);
        path.Observe(pawn);
        Assert.True(walk.Push(150, 9.75f, pawn.Z, pawn.X, pawn.Z, 0, 80, 80, true, playback));
        Assert.False(walk.HasRoute);
        Assert.Equal(visible, !path.Remaining(9.75f, pawn.Z, visible).IsEmpty);
    }

    [Fact]
    public void UndraftDropsCachedRouteButAcceptsFreshCivilianPathToSameCell()
    {
        var path = new ReplicaSelectionPath();
        var pawn = new CompactPawnDelta { Flags = 9, PathSignature = 44, X = 9.5f, Z = 5.5f };
        path.Receive(Route(), 80, 80);
        path.Observe(pawn);
        Assert.False(path.Remaining(pawn.X, pawn.Z).IsEmpty);
        pawn.Flags = 8;
        path.Observe(pawn);
        Assert.True(path.Remaining(pawn.X, pawn.Z).IsEmpty);
        pawn.Flags = 9;
        path.Observe(pawn);
        pawn.Flags = 8;
        path.Receive(Route(), 80, 80);
        path.Observe(pawn);
        Assert.False(path.Remaining(pawn.X, pawn.Z).IsEmpty);
    }

    [Fact]
    public void LongBendsRemainVisibleWithoutChangingTheWalkPrefixOrPause()
    {
        var frame = new ReplicaDeltaBatchPacket
        {
            HostTimeSpeed = 0, CustomDeltaBlob = MapDeltaEvent.EncodeList([Route()]),
            PawnDeltas = [new() { ThingId = 777, Flags = 8, X = 9.5f, Z = 5.5f, PathSignature = 44 }]
        };
        var packet = Assert.IsType<ReplicaDeltaBatchPacket>(
            PacketRegistry.DeserializePayload(frame.Type, PacketRegistry.SerializePayload(frame)));
        var path = new ReplicaSelectionPath();
        path.Receive(Assert.Single(MapDeltaEvent.DecodeList(packet.CustomDeltaBlob)), 80, 80);
        var pawn = Assert.Single(packet.PawnDeltas);
        path.Observe(pawn);
        var route = path.Remaining(9.5f, 5.5f).ToArray();
        Assert.Equal(13, route.Length);
        Assert.Equal(new Cell(18, 5), route[8]);
        Assert.Equal(new Cell(18, 7), route[10]);
        Assert.Equal(new Cell(16, 9), route[^1]);
        Assert.Equal(route, path.Remaining(9.5f, 5.5f).ToArray());
        Assert.Equal(new Cell(18, 5), path.Remaining(18.25f, 5.5f)[0]);
        Assert.Equal(new Cell(18, 6), path.Remaining(18.5f, 5.5f)[0]);
        Assert.Equal(new Cell(18, 6), path.Remaining(18.5f, 5.4f)[0]);
        Assert.Equal(0u, pawn.WalkRoute);
        Assert.True(path.Remaining(16.5f, 9.5f).IsEmpty);
    }

    [Fact]
    public void TwoSelectedPawnsStopAndChangeDestinationIndependently()
    {
        var a = new ReplicaSelectionPath();
        var b = new ReplicaSelectionPath();
        a.Receive(Route("666"), 80, 80);
        b.Receive(Route("8888"), 80, 80);
        a.Observe(new() { Flags = 0 });
        Assert.True(a.Remaining(9.5f, 5.5f).IsEmpty);
        Assert.Equal(5, b.Remaining(9.5f, 5.5f).Length);
        b.Observe(new() { Flags = 8, PathSignature = 45 });
        Assert.True(b.Remaining(9.5f, 5.5f).IsEmpty);
        b.Receive(Route("111"), 80, 80);
        b.Observe(new() { Flags = 10, PathSignature = 44 });
        Assert.True(b.Remaining(9.5f, 5.5f).IsEmpty);
    }

    [Fact]
    public void LegacyUpdatesUseOnlyTheProvidedPrefix()
    {
        var path = new ReplicaSelectionPath();
        path.Observe(new()
        {
            Flags = 8, X = 9.5f, Z = 5.5f, DestX = 70, DestZ = 70,
            WalkRoute = ReplicaWalkRoute.Append(ReplicaWalkRoute.Start(1, 0), 1, 1)
        });
        Assert.Equal(new Cell[] { new(10, 5), new(11, 6) }, path.Remaining(9.5f, 5.5f).ToArray());
        path.Observe(new() { Flags = 8, DestX = 70, DestZ = 70 });
        Assert.True(path.Remaining(9.5f, 5.5f).IsEmpty);
    }

    [Fact]
    public void InvalidStepsAndOutOfMapRoutesClearTheOldPath()
    {
        var path = new ReplicaSelectionPath();
        foreach (var invalid in new[] { "5", "0", "x", "222222", new string('6', ReplicaSelectionPath.MaxNodes) })
        {
            path.Receive(Route("6"), 80, 80);
            path.Receive(Route(invalid), 80, 80);
            Assert.True(path.Remaining(9.5f, 5.5f).IsEmpty);
        }
        for (int dx = -1; dx <= 1; dx++)
        for (int dz = -1; dz <= 1; dz++)
        {
            if (dx == 0 && dz == 0) continue;
            path.Receive(Route(ReplicaSelectionPath.Step(dx, dz).ToString()), 80, 80);
            Assert.Equal(new Cell(10 + dx, 5 + dz), path.Remaining(8.5f, 5.5f)[1]);
        }
    }

    [Fact]
    public void AttackersNeverReceiveSelectionRoutesEvenWhenFirstCellIsVisible()
    {
        var frame = new ReplicaDeltaBatchPacket
        {
            CustomDeltaBlob = MapDeltaEvent.EncodeList([Route(), new() { Kind = MapDeltaEventKind.PawnDespawned }])
        };
        var clipped = FogOfWarFilter.ClipDeltaBatch(frame, new HashSet<int> { 777 }, []);
        Assert.Equal(MapDeltaEventKind.PawnDespawned, Assert.Single(MapDeltaEvent.DecodeList(clipped.CustomDeltaBlob)).Kind);
    }
}
