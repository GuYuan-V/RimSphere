using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;
using Xunit.Abstractions;

namespace RimSphere.Tests;

public sealed class ReplicaRecoveryTests(ITestOutputHelper output)
{
    private static ReplicaDeltaBatchPacket Frame(int i) => new()
    {
        SettlementKey = "home", HostFrameMs = 50L * i, HostTimeSpeed = 1, Sequence = (uint)i,
        HostTicksGame = i * 3, ReceivedAtMs = 8000 + i * 50L,
        PawnDeltas = [new() { ThingId = 2, X = i % 325, Z = 1, Flags = 8, PathSignature = 4 }]
    };

    [Fact]
    public void RecoverAfter43296msWithOrderedEventsAndOverlappingFieldPages()
    {
        ReplicaInbox inbox = new();
        List<ReplicaDeltaBatchPacket> applied = new();
        for (int i = 1; i <= 866; i++)
        {
            var f = Frame(i);
            if (i == 227) f.PawnDeltas.Add(new() { ThingId = 9, X = 14 });
            if (i is 111 or 385 or 640)
                f.CustomDeltaBlob = MapDeltaEvent.EncodeList([new() { Kind = MapDeltaEventKind.ThingSpawned, ThingId = i }]);
            if (i % 20 == 0)
            {
                f.HasEnvSync = true;
                f.ColonyStatus = new() { Fields = new() { Buildings = { new(i, 42, 0, 0, "") },
                    Rooms = { new(3, i / 100f) } } };
            }
            inbox.Observe(f, 8000 + 43296);
            inbox.Add(f, applied.Add, inbox.QueueMs >= 300);
        }
        inbox.Flush(applied.Add);
        Assert.Equal(0, inbox.SequenceGaps);
        Assert.Equal(new[] { 111, 385, 640 }, applied.Where(f => f.CustomDeltaBlob.Length > 0)
            .SelectMany(f => MapDeltaEvent.DecodeList(f.CustomDeltaBlob)).Select(e => e.ThingId));
        Assert.Equal(43, applied.Sum(f => f.ColonyStatus?.Fields?.Buildings.Count ?? 0));
        Assert.Equal(8.60f, applied.Last(f => f.HasEnvSync).ColonyStatus!.Fields!.Rooms.Single().Degrees);
        Assert.Equal(14, applied.SelectMany(f => f.PawnDeltas).Single(p => p.ThingId == 9).X);
        Assert.Equal(866u, applied[^1].Sequence);
        Assert.InRange(applied.Count, 4, 22);
        Assert.Equal(866, applied.Count + inbox.Retired + inbox.Coalesced);
        output.WriteLine($"43.296s backlog simulation: 866 -> {applied.Count} updates, all 3 events and 43 field rows retained");
    }

    [Fact]
    public void DifferentItemPagesAndPauseEdgesAreNotDiscarded()
    {
        ReplicaInbox inbox = new();
        List<ReplicaDeltaBatchPacket> seen = new();
        for (int i = 1; i <= 30; i++)
        {
            var f = Frame(i);
            if (i is 7 or 9)
                f.ColonyStatus = new() { Items = ReplicaItems.Pack(i, i, [new(i, "steel", "", 1, 1, 0, 1, 70, 0)]) };
            if (i is >= 11 and <= 13) f.HostTimeSpeed = 0;
            inbox.Add(f, seen.Add, true);
        }
        inbox.Flush(seen.Add);
        Assert.Equal(new[] { 7, 9 }, seen.Where(p => p.ColonyStatus != null).Select(p => p.ColonyStatus!.Items!.FirstId));
        Assert.True(seen.Single(p => p.HostTimeSpeed == 0).Sequence == 13);
        Assert.Equal(30u, seen[^1].Sequence);
    }

    [Fact]
    public void MotionOnlySkipsDuplicatesWithAnActiveRoute()
    {
        var relay = new ReplicaMotionRelay();
        Assert.False(relay.CanSkipDuplicate(Frame(1), true));
        relay.Reset("home", 2);
        Assert.False(relay.CanSkipDuplicate(Frame(1), true));
        Assert.True(relay.CanSkipDuplicate(Frame(2), true));
        Assert.False(relay.CanSkipDuplicate(Frame(3), false));
        var changed = Frame(4);
        changed.PawnDeltas[0].Flags |= 1;
        Assert.False(relay.CanSkipDuplicate(changed, true));
        Assert.False(relay.CanSkipDuplicate(Frame(5), true));
        for (int i = 6; i <= 8; i++) Assert.True(relay.CanSkipDuplicate(Frame(i), true));
        Assert.False(relay.CanSkipDuplicate(Frame(9), true));
        var barrier = Frame(10);
        barrier.WorkProgress = [];
        Assert.False(relay.CanSkipDuplicate(barrier, true));
        var panel = Frame(11);
        panel.HasRightPanelSync = true;
        Assert.False(relay.CanSkipDuplicate(panel, true));
        var paused = Frame(12);
        paused.HostTimeSpeed = 0;
        Assert.Null(ReplicaMotionPreview.Encode(paused, 2));
        Assert.False(relay.CanSkipDuplicate(paused, true));
        var fog = Frame(13);
        fog.TargetViewerId = "enemy";
        Assert.Null(ReplicaMotionPreview.Encode(fog, 2));
        Assert.False(relay.CanSkipDuplicate(fog, true));
    }

    [Fact]
    public void PreviewCarriesOnlyDrawingCoordinatesForOneView()
    {
        var f = Frame(10);
        var bytes = ReplicaMotionPreview.Encode(f, 141)!;
        var preview = ReplicaMotionPreview.Decode(bytes, 6500)!;
        Assert.True(preview.Matches("home", 141));
        Assert.False(preview.Matches("home", 142));
        Assert.False(preview.Matches("other", 141));
        Assert.Equal(new ReplicaMotionPreview.Point(2, 10f, 1f), preview.Points.Single());
        for (int i = 0; i < bytes.Length; i++) Assert.Null(ReplicaMotionPreview.Decode(bytes.AsSpan(0, i), 0));
        Assert.Null(ReplicaMotionPreview.Decode([..bytes, 0], 0));
        Assert.Null(ReplicaMotionPreview.Encode(f, 0));
        f.PawnDeltas.AddRange(Enumerable.Repeat(f.PawnDeltas[0], 112));
        Assert.Null(ReplicaMotionPreview.Encode(f, 141));
    }
}
