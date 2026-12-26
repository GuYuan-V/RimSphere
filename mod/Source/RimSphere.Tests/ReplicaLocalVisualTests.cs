using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public class ReplicaLocalVisualTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData(60, 1, 60)]
    [InlineData(120, 1, 60)]
    [InlineData(120, 2, 180)]
    [InlineData(144, 3, 360)]
    public void ContinuousLocalPhaseDoesNotRunWorldPastHost(int fps, byte speed, int tps)
    {
        var clock = new ReplicaVisualClock();
        clock.Start(120000, speed, 1000);
        int next = 1, stamp = 120000;
        for (int i = 1; i <= fps * 4; i++)
        {
            // A 20 Hz source stalls every second. Catch up in one receive pass.
            int ms = 1000 * i / fps;
            if (ms % 1000 >= 320)
                while (next * 50 <= ms)
                {
                    stamp = 120000 + next * tps / 20;
                    clock.Receive(stamp, speed, 1000 + 50 * next++);
                }
            double prior = clock.VisualTicks;
            clock.Advance(1000d / fps);
            Assert.Equal(tps / (double)fps, clock.VisualTicks - prior, 6);
            Assert.InRange(clock.DisplayTick, 120000, stamp);
        }
        Assert.Equal(120000 + tps * 4, clock.VisualTicks, 5);
    }

    [Fact]
    public void NoReplayAfterLongOutagePauseOrSlowMotion()
    {
        var clock = new ReplicaVisualClock();
        clock.Start(42000, 1, 1000);
        for (int i = 1; i <= 4; i++) clock.Advance(16);
        clock.Receive(42004, 0, 1064);
        double paused = clock.VisualTicks;
        for (int i = 1; i <= 500; i++) clock.Advance(16);
        Assert.Equal(paused, clock.VisualTicks);
        Assert.Equal(42004, clock.DisplayTick);
        clock.Receive(42004, 1, 10000);
        for (int i = 0; i < 872; i++) clock.Advance(16);
        double stopped = clock.VisualTicks;
        Assert.Equal(0, clock.VisualDeltaTicks);
        Assert.Equal(42004, clock.DisplayTick);
        clock.Receive(42840, 1, 23933);
        clock.Advance(16);
        Assert.InRange(clock.VisualTicks - stopped, .90, 1.0);
        Assert.InRange(clock.DisplayTick, 42834, 42840);
        for (int i = 1; i <= 12; i++) clock.Receive(42840 + i * 6, 1, 23933 + i * 200);
        clock.Advance(16);
        Assert.InRange(clock.VisualDeltaTicks, .47, .50);
        clock.Start(10, 0);
        Assert.Equal(10, clock.VisualTicks);
    }

    private static ReplicaDeltaBatchPacket Frame(uint i) => new()
    {
        SettlementKey = "base", Sequence = i, HostFrameMs = i * 50, ReceivedAtMs = 1000 + i * 50,
        HostTimeSpeed = 1, HostTicksGame = (int)i * 3,
        PawnDeltas = [new() { ThingId = 6, X = i }]
    };

    [Fact]
    public void SeparateWireHolesFromLocalCoalescingAndFrameDelay()
    {
        var queue = new ReplicaInbox();
        var applied = new List<ReplicaDeltaBatchPacket>();
        for (uint i = 1; i <= 20; i++)
        {
            var packet = Frame(i);
            if (i == 2) packet.PawnDeltas.Add(new() { ThingId = 10, X = 5 });
            queue.Observe(packet, 2012);
            queue.Add(packet, applied.Add);
        }
        queue.Flush(applied.Add);
        Assert.Equal(16, queue.Coalesced);
        Assert.Equal(0, queue.SequenceGaps);
        Assert.Equal(50, queue.PeakIntervalMs);
        Assert.Equal(962, queue.PeakQueueMs);
        Assert.Equal(12, queue.QueueMs);
        Assert.Equal(new uint[]{17,18,19,20}, applied.Select(p => p.Sequence));
        Assert.Equal(1850, applied[0].ReceivedAtMs);
        Assert.Contains(applied[0].PawnDeltas, p => p.ThingId == 10 && p.X == 5);
        var resumed = Frame(340);
        resumed.ReceivedAtMs = 15933;
        queue.Observe(resumed, 15935);
        Assert.Equal(13933, queue.PeakIntervalMs);
        Assert.Equal(2, queue.QueueMs);
        Assert.Equal(319, queue.SequenceGaps);
        var filtered = Frame(600);
        filtered.TargetViewerId = "enemy";
        queue.Observe(filtered, 31010);
        Assert.Equal(319, queue.SequenceGaps);
        var copy = Assert.IsType<ReplicaDeltaBatchPacket>(PacketRegistry.DeserializePayload(resumed.Type, PacketRegistry.SerializePayload(resumed)));
        Assert.Equal(0, copy.ReceivedAtMs);
    }

    [Fact]
    public void PausesEffectsMapChangesAndEventsAreMergeBoundaries()
    {
        var queue = new ReplicaInbox();
        var result = new List<ReplicaDeltaBatchPacket>();
        var source = Enumerable.Range(1,23).Select(n => Frame((uint)n)).ToArray();
        source[3].HostTimeSpeed = 0;
        source[6].CombatVisuals.Add(new() { Kind = CombatVisualKind.Explosion });
        source[9].CustomDeltaBlob = [44];
        source[12].HasRightPanelSync = true;
        source[15].SettlementKey = "other";
        source[18].ColonyStatus = new();
        source[21].TargetViewerId = "other";
        foreach (var item in source) queue.Add(item, result.Add);
        queue.Flush(result.Add);
        Assert.Equal(source, result);
    }

    [Fact]
    public void RestChangesRemainVisibleWithoutTransmittingSleepAnimationFrames()
    {
        var filter = new ReplicaReadoutFilter();
        static ReplicaColonyStatus Status(bool asleep) => new()
        {
            Sleep = new()
            {
                Beds = { new(123, 0, false, [new(6, "worker")]) },
                Sleepers = { new(6, 123, 0, 1, 2, asleep, !asleep) }
            }
        };
        var asleep = Status(true);
        filter.Trim(asleep, false);
        Assert.True(asleep.Sleep!.Sleepers.Single().Asleep);
        var refreshed = Status(true);
        filter.Trim(refreshed, false);
        Assert.NotNull(refreshed.Sleep);
        var noChange = Status(true);
        filter.Trim(noChange, false);
        Assert.Null(noChange.Sleep);
        var awake = Status(false);
        filter.Trim(awake, false);
        Assert.True(awake.Sleep!.Sleepers.Single().Awake);
        var leftBed = Status(false);
        leftBed.Sleep!.Sleepers.Clear();
        filter.Trim(leftBed, false);
        Assert.Empty(leftBed.Sleep!.Sleepers);
        var movedOut = new ReplicaColonyStatus { Sleep = new() };
        filter.Trim(movedOut, false);
        Assert.Empty(movedOut.Sleep!.Beds);
        var manual = Status(true);
        filter.Trim(manual, true);
        Assert.True(manual.Sleep!.Sleepers.Single().Asleep);
    }

    [Fact]
    public void IdenticalLargePagesAreOmittedButChangesDeletionsAndExplicitRefreshesArePreserved()
    {
        static ReplicaColonyStatus Capture(int number, int count, string name = "wood") => new()
        {
            Zones = ReplicaZones.Pack(new(25, 25, [0, 3], [], [], [])),
            Cargo = ReplicaCargo.Page(number, 1, []), Plans = new(), Sleep = new(),
            Fields = new() { Buildings = { new(1, 50, 8, 0, "") } },
            Items = ReplicaItems.Pack(number, 1, Enumerable.Range(1, count).Select(i =>
                new ReplicaItems.Row(i, name, "", (ushort)(i % 40 + 1), (ushort)(i / 40 + 1), 0, i % 75 + 1, 35, 0)))
        };
        var samples = new ReplicaReadoutFilter();
        int sent = 0;
        long size = 0, old = 0, newWire = 0, oldWire = 0;
        for (int i = 1; i <= 30; i++)
        {
            var page = Capture(i, 1200);
            var f = Frame((uint)i);
            f.ColonyStatus = page;
            var before = FrameCodec.Encode(f);
            old += before.RawPayloadBytes;
            oldWire += before.WireBytes;
            samples.Trim(page, false);
            var after = FrameCodec.Encode(f);
            size += after.RawPayloadBytes;
            newWire += after.WireBytes;
            if (page.Items != null) sent++;
        }
        Assert.InRange(sent, 6, 7);
        output.WriteLine($"30 samples: raw {old} -> {size}, including compression and headers {oldWire} -> {newWire}");
        Assert.True(newWire < oldWire * .60, $"wire {newWire} relative to {oldWire}");
        Assert.True(size < old * .30, $"filtered {size} relative to {old}");
        var removed = Capture(31, 0);
        samples.Trim(removed, false);
        Assert.Equal(0, removed.Items!.Count);
        var added = Capture(32, 1, "steel");
        samples.Trim(added, false);
        Assert.Equal("steel", Assert.Single(added.Items!.Unpack()).Def);
        var again = Capture(33, 1, "steel");
        samples.Trim(again, true);
        Assert.NotNull(again.Items);
        Assert.NotNull(again.Fields);
        Assert.NotNull(again.Sleep);
        Assert.NotNull(again.Zones);
        Assert.NotNull(again.Cargo);
        var newest = new ReplicaColonyStatus { Resources = { ["steel"] = 20 } };
        var collapsed = ReplicaCatchUp.Merge([new() { ColonyStatus = again }, new() { ColonyStatus = newest }]);
        Assert.Same(again.Items, collapsed.ColonyStatus!.Items);
        Assert.Same(again.Zones, collapsed.ColonyStatus.Zones);
        Assert.Equal(20, collapsed.ColonyStatus.Resources["steel"]);
        Assert.Null(newest.Items);
    }
}
