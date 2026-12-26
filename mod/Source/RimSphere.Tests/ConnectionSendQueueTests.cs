using System.Net;
using System.Net.Sockets;
using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;
using Xunit.Abstractions;

namespace RimSphere.Tests;

public sealed class ConnectionSendQueueTests(ITestOutputHelper output)
{
    private static async Task<RimSphereConnection> ConnectAsync(TcpClient peer, CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        var sender = await listener.AcceptTcpClientAsync(ct);
        sender.SendBufferSize = 16 * 1024;
        return new RimSphereConnection(sender);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowPeer_OnlyCountsEvictions_AndFlushesControlBeforeNewest16Frames(bool raid)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var peer = new TcpClient { ReceiveBufferSize = 32 * 1024 };
        await using var sender = await ConnectAsync(peer, ct);
        var stream = peer.GetStream();

        // Queue multiple reliable writes: a loopback socket can accept the entire first
        // write even when it exceeds SO_SNDBUF. Peek one byte to verify it's started.
        const int count = 32;
        byte[] block = new byte[64 * 1024];
        new Random(31).NextBytes(block);
        var prefix = FrameCodec.Encode(new ReplicaSnapshotChunkPacket { ChunkBytes = block, TotalChunks = 1 });
        for (int i = 0; i < count; i++) Assert.True(sender.TryEnqueueEncoded(prefix));
        Assert.Equal(1, await peer.Client.ReceiveAsync(new byte[1], SocketFlags.Peek, ct));
        Assert.True(sender.Telemetry.GetSnapshot().TotalPacketsSent < count);

        for (uint i = 1; i <= 20; i++)
        {
            var frame = new ReplicaDeltaBatchPacket { Sequence = i };
            if (raid && i == 1)
                frame.CustomDeltaBlob = MapDeltaEvent.EncodeList([new() { Kind = MapDeltaEventKind.PawnSpawned, ThingId = 80 }]);
            if (raid && i == 2) frame.HasRightPanelSync = true;
            Assert.True(sender.TryEnqueue(frame));
            Assert.Equal(Math.Max(0L, (long)i - (raid ? 18 : 16)), sender.Telemetry.GetSnapshot().DroppedStaleReplicaFrames);
        }

        Assert.True(sender.TryEnqueue(new PingPacket { TimestampMs = 123 }));
        sender.CloseAfterFlush(8000);
        Assert.False(sender.TryEnqueue(new ReplicaDeltaBatchPacket { Sequence = 21 }));
        int receivedChunks = 0;
        while (true)
        {
            var packet = (await FrameCodec.ReadPacketAsync(stream, ct))?.Packet;
            if (packet is PingPacket ping)
            {
                Assert.Equal(123, ping.TimestampMs);
                Assert.InRange(receivedChunks, 1, count - 1);
                output.WriteLine($"Heartbeat after {receivedChunks}/{count} 64 KiB snapshot chunks.");
                break;
            }
            Assert.IsType<ReplicaSnapshotChunkPacket>(packet);
            receivedChunks++;
        }
        for (; receivedChunks < count; receivedChunks++)
            Assert.IsType<ReplicaSnapshotChunkPacket>((await FrameCodec.ReadPacketAsync(stream, ct))?.Packet);
        if (raid)
        {
            var spawn = Assert.IsType<ReplicaDeltaBatchPacket>((await FrameCodec.ReadPacketAsync(stream, ct))?.Packet);
            Assert.Equal(1u, spawn.Sequence);
            Assert.Equal(80, Assert.Single(MapDeltaEvent.DecodeList(spawn.CustomDeltaBlob)).ThingId);
            var alert = Assert.IsType<ReplicaDeltaBatchPacket>((await FrameCodec.ReadPacketAsync(stream, ct))?.Packet);
            Assert.True(alert.HasRightPanelSync);
            Assert.Equal(2u, alert.Sequence);
        }
        for (uint i = 5; i <= 20; i++)
        {
            var next = await FrameCodec.ReadPacketAsync(stream, ct);
            Assert.Equal(i, Assert.IsType<ReplicaDeltaBatchPacket>(next?.Packet).Sequence);
        }
        Assert.Null(await FrameCodec.ReadPacketAsync(stream, ct));
        Assert.Equal(raid ? 2 : 4, sender.Telemetry.GetSnapshot().DroppedStaleReplicaFrames);
    }

    [Fact]
    public async Task Congestion_CoalescesMotionByPawnWithoutCrossingEventsMapTargetOrSpeed()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var peer = new TcpClient { ReceiveBufferSize = 32 * 1024 };
        await using var sender = await ConnectAsync(peer, ct);
        var wire = peer.GetStream();
        var block = new byte[64 * 1024];
        new Random(88).NextBytes(block);
        var prefix = FrameCodec.Encode(new ReplicaSnapshotChunkPacket { ChunkBytes = block, TotalChunks = 1 });
        for (int i = 0; i < 32; i++) Assert.True(sender.TryEnqueueEncoded(prefix));
        Assert.Equal(1, await peer.Client.ReceiveAsync(new byte[1], SocketFlags.Peek, ct));

        for (uint i = 1; i <= 16; i++)
        {
            var frame = new ReplicaDeltaBatchPacket
            {
                SettlementKey = i < 15 ? "base" : "other", TargetViewerId = i < 11 ? "" : "attacker",
                Sequence = i, HostTimeSpeed = i < 13 ? (byte)1 : (byte)0, HostFrameMs = i * 50,
                PawnDeltas = [new() { ThingId = 17, X = i, Flags = 8 }]
            };
            // The last update of a stopped pawn cannot be inferred from the latest frame.
            if (i == 1) frame.PawnDeltas.Add(new() { ThingId = 81, X = 99, Flags = 0 });
            if (i == 6)
                frame.CustomDeltaBlob = MapDeltaEvent.EncodeList([new() { Kind = MapDeltaEventKind.PawnSpawned, ThingId = 82 }]);
            Assert.True(sender.TryEnqueue(frame));
            frame.PawnDeltas.Clear(); // A caller may reuse its list after enqueue.
        }
        sender.CloseAfterFlush(8000);
        await Task.Delay(175, ct);
        var deltas = new List<ReplicaDeltaBatchPacket>();
        while (await FrameCodec.ReadPacketAsync(wire, ct) is { } frame)
            if (frame.Packet is ReplicaDeltaBatchPacket delta) deltas.Add(delta);
        Assert.Equal(new uint[] { 5, 6, 10, 12, 14, 15, 16 }, deltas.Select(p => p.Sequence));
        Assert.Equal(99, deltas[0].PawnDeltas.Single(p => p.ThingId == 81).X);
        Assert.Equal(82, Assert.Single(MapDeltaEvent.DecodeList(deltas[1].CustomDeltaBlob)).ThingId);
        Assert.All(deltas, p => Assert.Equal(p.Sequence, p.PawnDeltas.Single(row => row.ThingId == 17).X));
        Assert.Equal(9, sender.Telemetry.GetSnapshot().CoalescedReplicaFrames);
        Assert.Equal(0, sender.Telemetry.GetSnapshot().DroppedStaleReplicaFrames);
        var wait = sender.ReadSendPeaks();
        Assert.True(wait.QueueMs >= 125, $"queue wait = {wait.QueueMs}ms");
        // OS buffering can spread one stalled reader across multiple socket writes.
        Assert.True(wait.WriteMs > 0, $"write wait = {wait.WriteMs}ms");
        Assert.Equal(0, wait.PendingMs);
        Assert.Equal((0L, 0L, 0L), sender.ReadSendPeaks());
        output.WriteLine($"175 ms paused reader, measured queue {wait.QueueMs} ms, max socket write {wait.WriteMs} ms.");
        output.WriteLine($"16 samples sent as {deltas.Count} frames with all final positions and the spawn event.");
    }

    [Fact]
    public async Task SaturatedQueue_RetainsLastStepBeforeRaidAndDoesNotReplaySupersededStops()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var peer = new TcpClient { ReceiveBufferSize = 32 * 1024 };
        await using var sender = await ConnectAsync(peer, ct);
        var block = new byte[64 * 1024];
        new Random(37).NextBytes(block);
        var chunk = FrameCodec.Encode(new ReplicaSnapshotChunkPacket { ChunkBytes = block, TotalChunks = 1 });
        for (int i = 0; i < 32; i++) Assert.True(sender.TryEnqueueEncoded(chunk));
        Assert.Equal(1, await peer.Client.ReceiveAsync(new byte[1], SocketFlags.Peek, ct));
        for (uint i = 1; i <= 279; i++)
        {
            var f = new ReplicaDeltaBatchPacket
            {
                SettlementKey = "home", Sequence = i, HostFrameMs = i * 50, HostTimeSpeed = 1,
                PawnDeltas = [new() { ThingId = 1, X = i, Flags = 8 }]
            };
            if (i == 4) f.PawnDeltas.Add(new() { ThingId = 2, X = 37, Flags = 0 });
            if (i == 5) f.PawnDeltas.Add(new() { ThingId = 3, X = 31, Flags = 0 });
            if (i == 6) f.PawnDeltas.Add(new() { ThingId = 3, X = 32, Flags = 8 });
            if (i == 55)
                f.CustomDeltaBlob = MapDeltaEvent.EncodeList([new() { Kind = MapDeltaEventKind.PawnSpawned, ThingId = 90 }]);
            if (i == 80) f.PawnDeltas.Add(new() { ThingId = 4, X = 54, Flags = 0 });
            Assert.True(sender.TryEnqueue(f));
        }
        sender.CloseAfterFlush(8000);
        var received = new List<ReplicaDeltaBatchPacket>();
        while (await FrameCodec.ReadPacketAsync(peer.GetStream(), ct) is { } frame)
            if (frame.Packet is ReplicaDeltaBatchPacket change) received.Add(change);
        Assert.Equal(54u, received[0].Sequence);
        Assert.Equal(37, received[0].PawnDeltas.Single(p => p.ThingId == 2).X);
        Assert.Equal(32, received[0].PawnDeltas.Single(p => p.ThingId == 3).X);
        Assert.Equal(90, Assert.Single(MapDeltaEvent.DecodeList(received[1].CustomDeltaBlob)).ThingId);
        Assert.Equal(54, received[2].PawnDeltas.Single(p => p.ThingId == 4).X);
        Assert.Equal(279, received[^1].PawnDeltas.Single(p => p.ThingId == 1).X);
        var t = sender.Telemetry.GetSnapshot();
        Assert.Equal(279, received.Count + t.CoalescedReplicaFrames + t.DroppedStaleReplicaFrames);
    }

    [Fact]
    public async Task HeartbeatAndArrivalStamp_DoNotWaitForTheMainThreadOrUseRemoteTime()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new RimSphereClientTransport();
        client.Connect("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, new HelloPacket());
        using var server = await listener.AcceptTcpClientAsync(ct);
        var wire = server.GetStream();
        Assert.IsType<HelloPacket>((await FrameCodec.ReadPacketAsync(wire, ct))?.Packet);
        await wire.WriteAsync(FrameCodec.Encode(new WelcomePacket()).Buffer, ct);
        var ping = Assert.IsType<PingPacket>((await FrameCodec.ReadPacketAsync(wire, ct))?.Packet);
        await Task.Delay(75, ct);
        await wire.WriteAsync(FrameCodec.Encode(new PongPacket { EchoTimestampMs = ping.TimestampMs }).Buffer, ct);
        var delta = new ReplicaDeltaBatchPacket { ReceivedAtMs = long.MaxValue, HostFrameMs = 45231 };
        var bytes = FrameCodec.Encode(delta).Buffer;
        delta.ReceivedAtMs = 0;
        Assert.Equal(bytes, FrameCodec.Encode(delta).Buffer);
        long before = Environment.TickCount64;
        await wire.WriteAsync(bytes, ct);
        // Ping in the same stream proves the receiver has already queued the delta.
        await wire.WriteAsync(FrameCodec.Encode(new PingPacket { TimestampMs = 77 }).Buffer, ct);
        Assert.Equal(77, Assert.IsType<PongPacket>((await FrameCodec.ReadPacketAsync(wire, ct))?.Packet).EchoTimestampMs);
        long after = Environment.TickCount64;
        Assert.InRange(client.LastPingMs, 55, 9999);
        Assert.Equal(client.LastPingMs, client.PeakPingMs);
        await Task.Delay(120, ct);
        ReplicaDeltaBatchPacket? received = null;
        client.DrainEvents(ev => { if (ev.PacketData is ReplicaDeltaBatchPacket d) received = d; });
        Assert.NotNull(received);
        Assert.InRange(received.ReceivedAtMs, before, after);
        Assert.Equal(45231, received.HostFrameMs);
        output.WriteLine($"Echo RTT {client.PingMs} ms, main-thread delay {Environment.TickCount64 - received.ReceivedAtMs} ms.");
    }

    [Fact]
    public async Task SwitchingAfterSingleQueueTraffic_WakesBothChannelsWithoutLosingFrames()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var peer = new TcpClient();
        await using var sender = await ConnectAsync(peer, ct);
        var stream = peer.GetStream();
        for (int run = 0; run < 2; run++)
        {
            for (uint i = 0; i < 100; i++)
            {
                Assert.True(sender.TryEnqueue(new PingPacket { TimestampMs = i }));
                var next = await FrameCodec.ReadPacketAsync(stream, ct);
                Assert.Equal(i, Assert.IsType<PingPacket>(next?.Packet).TimestampMs);
            }
            for (uint i = 0; i < 100; i++)
            {
                Assert.True(sender.TryEnqueue(new ReplicaDeltaBatchPacket { Sequence = i }));
                var next = await FrameCodec.ReadPacketAsync(stream, ct);
                Assert.Equal(i, Assert.IsType<ReplicaDeltaBatchPacket>(next?.Packet).Sequence);
            }
        }
        sender.CloseAfterFlush();
        Assert.Null(await FrameCodec.ReadPacketAsync(stream, ct));
        Assert.Equal(0, sender.Telemetry.GetSnapshot().DroppedStaleReplicaFrames);
    }
}
