using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaPlaybackTests
{
    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    public void BufferedMovementStaysSmoothThroughBursts(int fps)
    {
        var clock = new ReplicaPlaybackClock();
        var track = new ReplicaMotionTrack();
        double dt = 1000d / fps;
        // A 20Hz sender with TCP-delivered batches (including two samples in a single render).
        int[] delays = [0, 35, 0, 50, 0, 5, 10, 0];
        double previous = 0, maxStep = 0;
        int next = 0, stalls = 0;
        for (int i = 0; i < fps * 6; i++)
        {
            double now = i * dt;
            while (next <= 100 && 50 * next + delays[next % delays.Length] <= now)
            {
                double host = next * 50 + 1000;
                clock.Receive(host, now, false);
                track.Push(host, next * 0.2f, 1, (float)previous, 1);
                next++;
            }
            var point = track.Sample(clock.Advance(dt));
            Assert.InRange(point.X, (float)previous, 20f);
            if (now is > 1000 and < 4800)
            {
                maxStep = Math.Max(maxStep, point.X - previous);
                if (point.X == previous) stalls++;
            }
            previous = point.X;
        }
        Assert.Equal(0, stalls);
        Assert.InRange(maxStep, 0, (4.0 / fps) * 1.16);
        Assert.InRange(clock.BufferMs, 86, 200);
        Assert.Equal(20, previous);
    }

    [Fact]
    public void StopsOnPauseAndDoesNotInterpolateAcrossTeleports()
    {
        var clock = new ReplicaPlaybackClock();
        var track = new ReplicaMotionTrack();
        track.Push(1100, 8, 7, 7, 7);
        clock.Receive(1100, 100, false);
        track.Push(1150, 9, 7, 7, 7);
        clock.Receive(1150, 170, true);
        Assert.Equal(9f, track.Sample(clock.Advance(0)).X);
        Assert.Equal(9f, track.Sample(clock.Advance(500)).X);
        track.Push(2000, 21, 72, 9, 7);
        Assert.Equal(21f, track.Sample(1900).X);
        track.Push(2000, 22, 72, 21, 72);
        Assert.Equal(22f, track.Sample(2010).X);
    }

    [Fact]
    public void LoadingBurstPreservesOneTimeEventsAndLatestUnchangedState()
    {
        var batches = Enumerable.Range(1, 120).Select(i => new ReplicaDeltaBatchPacket
        {
            SettlementKey = "base", Sequence = (uint)i, HostFrameMs = i * 50, HostTicksGame = i * 3,
            HostTimeSpeed = (byte)(i == 120 ? 0 : 1), PawnDeltas = [new() { ThingId = 42, X = i }]
        }).ToArray();
        batches[0].CustomDeltaBlob = MapDeltaEvent.EncodeList([new() { Kind = MapDeltaEventKind.PawnSpawned, ThingId = 91 }]);
        batches[0].PawnDeltas.Add(new() { ThingId = 91, X = 5 });
        batches[0].PawnDeltas.Add(new() { ThingId = 2, X = 20 });
        batches[2].WorkProgress = [new(32, 64, 120, false)];
        batches[3].HasEnvSync = true;
        batches[3].HostWeatherDefName = "Rain";
        batches[3].HasRightPanelSync = true;
        batches[92].WorkProgress = [];
        batches[116].CustomDeltaBlob = MapDeltaEvent.EncodeList([new() { Kind = MapDeltaEventKind.PawnDespawned, ThingId = 91 }]);
        var merged = ReplicaCatchUp.Merge(batches);
        Assert.Equal(120u, merged.Sequence);
        Assert.Equal(6000, merged.HostFrameMs);
        Assert.Equal(360, merged.HostTicksGame);
        Assert.Equal((byte)0, merged.HostTimeSpeed);
        Assert.True(merged.HasRightPanelSync);
        Assert.Equal("Rain", merged.HostWeatherDefName);
        Assert.Empty(merged.WorkProgress!);
        Assert.Equal(2, merged.PawnDeltas.Count);
        Assert.Equal(120f, merged.PawnDeltas.Single(d => d.ThingId == 42).X);
        Assert.Equal(20f, merged.PawnDeltas.Single(d => d.ThingId == 2).X);
        var events = MapDeltaEvent.DecodeList(merged.CustomDeltaBlob);
        Assert.Equal(MapDeltaEventKind.PawnSpawned, events[0].Kind);
        Assert.Equal(MapDeltaEventKind.PawnDespawned, events[1].Kind);
        Assert.Empty(ReplicaCatchUp.Merge([merged, new() { SettlementKey = "new" }]).PawnDeltas);
    }

    [Fact]
    public void ExplorationPersistsAcrossCatchupButNotAcrossMapsOrHostileViews()
    {
        var mask = new byte[(325 * 325 + 7) / 8];
        mask[0] = 0b01010010;
        mask[^1] = 1;
        var first = new ReplicaDeltaBatchPacket { SettlementKey = "home", ColonyStatus = new() { FogMask = mask } };
        var next = new ReplicaDeltaBatchPacket { SettlementKey = "home", ColonyStatus = new() };
        var merged = ReplicaCatchUp.Merge([first, next]);
        Assert.Equal(mask, merged.ColonyStatus!.FogMask);
        Assert.Empty(next.ColonyStatus!.FogMask);
        var copy = Assert.IsType<ReplicaDeltaBatchPacket>(PacketRegistry.DeserializePayload(
            merged.Type, PacketRegistry.SerializePayload(merged)));
        Assert.Equal(mask, copy.ColonyStatus!.FogMask);
        Assert.Null(FogOfWarFilter.ClipDeltaBatch(copy, new HashSet<int>(), []).ColonyStatus);
        Assert.Empty(ReplicaCatchUp.Merge([first, new() { SettlementKey = "away", ColonyStatus = new() }])
            .ColonyStatus!.FogMask);
        copy.ColonyStatus.FogMask = new byte[ReplicaColonyStatus.MaxFogBytes + 1];
        Assert.Throws<InvalidDataException>(() => PacketRegistry.SerializePayload(copy));
    }

    [Fact]
    public void NearLimitFrameRetainsOneShotChangesAndNextFrameCanRecoverAllReadouts()
    {
        var status = new ReplicaColonyStatus { Sleep = new(), FogMask = new byte[13204],
            Items = ReplicaItems.Pack(1, 1, Enumerable.Range(1, 500).Select(id =>
                new ReplicaItems.Row(id, "Steel", "", 1, 1, 0, 50, 67, 0))) };
        status.Sleep.Beds.Add(new(71, 0, false, [new(42, "owner")]));
        var frame = new ReplicaDeltaBatchPacket { SettlementKey = "home", ColonyStatus = status,
            CustomDeltaBlob = new byte[ProtocolConstants.MaxBulkPayloadBytes - 1024] };
        frame.CustomDeltaBlob[^1] = 57;
        ReplicaColonyStatus Read()
        {
            var data = PacketRegistry.SerializePayload(frame);
            Assert.True(data.Length <= ProtocolConstants.MaxBulkPayloadBytes);
            var copy = Assert.IsType<ReplicaDeltaBatchPacket>(PacketRegistry.DeserializePayload(frame.Type, data));
            Assert.True(copy.CustomDeltaBlob.AsSpan().SequenceEqual(frame.CustomDeltaBlob));
            return copy.ColonyStatus!;
        }
        var reduced = Read();
        Assert.Null(reduced.Items);
        Assert.Empty(reduced.FogMask);
        Assert.Single(reduced.Sleep!.Beds);
        frame.CustomDeltaBlob = [];
        var full = Read();
        Assert.Equal(500, full.Items!.Count);
        Assert.Equal(13204, full.FogMask.Length);
    }

    [Fact]
    public void ColonyReadoutsAndNativePlansRoundTripWhileHiddenFromAttackers()
    {
        var status = new ReplicaColonyStatus { Plans = new(), WorkSchedule = new(), Research = new() };
        status.Resources["Steel"] = 648;
        status.Colonists.Add(new(42, 80, 45, 35, ReplicaActivity.Sleeping, "睡眠"));
        status.Plans.Groups.Add(new("plan03", "Green", "厨房", true, [0, 10, 11, 250, 1023]));
        var snapshot = new MapSnapshotData
        {
            SizeX = 32, SizeZ = 32, TerrainGrid = new ushort[1024], RoofGrid = new ushort[1024],
            FogGrid = new byte[1024], ColonyStatus = status
        };
        var copy = MapSnapshotData.Decode(snapshot.Encode()).ColonyStatus!;
        Assert.Equal("厨房", copy.Plans!.Groups.Single().Label);
        Assert.Equal(status.Plans.Groups[0].Cells, copy.Plans.Groups[0].Cells);
        Assert.Equal(648, copy.Resources["Steel"]);
        Assert.Equal(ReplicaActivity.Sleeping, Assert.Single(copy.Colonists).Activity);
        var delta = new ReplicaDeltaBatchPacket { ColonyStatus = status, HostFrameMs = 210345, HostTimeSpeed = 0 };
        var packet = Assert.IsType<ReplicaDeltaBatchPacket>(PacketRegistry.DeserializePayload(
            delta.Type, PacketRegistry.SerializePayload(delta)));
        Assert.Equal(210345, packet.HostFrameMs);
        Assert.Equal(status.Colonists, packet.ColonyStatus!.Colonists);
        var observers = new[] { new FogOfWarFilter.ObserverPos(1, 1) };
        Assert.Null(FogOfWarFilter.ClipSnapshotForAttacker(snapshot, new HashSet<int>(), observers).ColonyStatus);
        Assert.Null(FogOfWarFilter.ClipDeltaBatch(delta, new HashSet<int>(), observers).ColonyStatus);
        status.Plans.Groups.Add(new("invalid", "Gray", "bad", false, [1, 1]));
        Assert.Throws<InvalidDataException>(() => PacketRegistry.SerializePayload(delta));
    }
}
