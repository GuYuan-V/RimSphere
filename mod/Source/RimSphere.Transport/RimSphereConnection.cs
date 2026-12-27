using System.Net.Sockets;
using System.Net;
using System.Threading.Channels;
using RimSphere.Protocol;

namespace RimSphere.Transport;

/// <summary>
/// Full-duplex non-blocking TCP connection with separate bounded queues for reliable control packets
/// and droppable live-replica delta frames so slow links never cause cascading lag or backlog kicks.
/// </summary>
public sealed class RimSphereConnection : IAsyncDisposable
{
    private readonly TcpClient? _tcp;
    private Stream _stream;
    public bool IsWebSocket => _stream is GameWebSocket;
    private readonly CancellationTokenSource _cts = new();

    // Heartbeats can pass not-yet-written snapshot chunks. Never interrupt a TCP
    // frame in progress or reorder reliable gameplay commands relative to each other.
    private readonly Channel<EncodedFrame> _heartbeatOut = Channel.CreateBounded<EncodedFrame>(
        new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    // Reliable packets (session, world, chat, transfers, RPC) never drop; backpressure kicks in only on severe stall.
    private readonly Channel<EncodedFrame> _reliableOut = Channel.CreateBounded<EncodedFrame>(
        new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    // Replica deltas drop oldest frame when congested so viewers always receive the freshest map state without lag buildup.
    private readonly Channel<EncodedFrame> _replicaOut;
    private readonly object _replicaGate = new();
    private List<MotionPayload>? _pendingStops;
    private int _stopBytes, _stopGroups;

    private readonly Task _sendLoopTask;
    private int _closed;
    private long _longestQueueMs, _longestWriteMs, _writingSinceMs;

    // One writer. The relay reads and resets peaks only on its diagnostic interval.
    public (long QueueMs, long WriteMs, long PendingMs) ReadSendPeaks()
    {
        long since = Volatile.Read(ref _writingSinceMs);
        return (Interlocked.Exchange(ref _longestQueueMs, 0), Interlocked.Exchange(ref _longestWriteMs, 0),
            since == 0 ? 0 : Math.Max(0, Environment.TickCount64 - since));
    }

    public string ConnectionId { get; } = Guid.NewGuid().ToString("N")[..12];
    public string RemoteEndpoint { get; }
    public IPEndPoint RemoteAddress { get; }
    public BandwidthTracker Telemetry { get; } = new();
    public long LastActivityMs { get; private set; } = Environment.TickCount64;
    public bool IsConnected => Volatile.Read(ref _closed) == 0 && (_tcp?.Connected ?? true);

    public RimSphereConnection(TcpClient tcp)
        : this(tcp.GetStream(), (IPEndPoint)tcp.Client.RemoteEndPoint!)
    {
        _tcp = tcp;
        _tcp.NoDelay = true; // Minimize interactive RPC latency (no Nagle stalls)
    }

    // Called only on newly accepted sockets, before reading Hello or queueing any replies.
    public async Task AcceptTransportAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        if (await GameWebSocket.AcceptAsync(_tcp!, linked.Token).ConfigureAwait(false) is { } ws)
            _stream = ws;
    }

    internal RimSphereConnection(Stream stream, IPEndPoint remote)
    {
        _stream = stream;
        RemoteEndpoint = remote.ToString();
        RemoteAddress = remote;
        // A queue depth sample can race the reader. Count only actual evictions.
        _replicaOut = Channel.CreateBounded<EncodedFrame>(
            new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            itemDropped: OnReplicaEvicted);
        _sendLoopTask = Task.Run(SendLoopAsync);
    }

    // Called under _replicaGate. After a long blocked write the last step of a pawn that
    // stopped may never be sampled again. Reserve a single slot for this run of changes.
    // Carry subsequent movement too, so resuming movement supersedes the earlier stop.
    // Never share this mutable list between viewers or across a non-motion frame.
    private void OnReplicaEvicted(EncodedFrame evicted)
    {
        if (evicted.Motion is { } sample)
        {
            if (_pendingStops is { Count: < 256 } group && group[0].SameStream(sample) &&
                _stopBytes + sample.Bytes.Length <= 65536)
            {
                group.Add(sample);
                _stopBytes += sample.Bytes.Length;
                return;
            }
            _pendingStops = null;
            if (sample.HasStop && _stopGroups < 8)
            {
                List<MotionPayload> next = [sample];
                if (_reliableOut.Writer.TryWrite(evicted with { PendingStops = next }))
                {
                    _pendingStops = next;
                    _stopBytes = sample.Bytes.Length;
                    _stopGroups++;
                    return;
                }
            }
        }
        else _pendingStops = null;
        // Raid spawns, blueprint cancellations and letters may occur just once.
        if (!evicted.HasOneShotEvents || !_reliableOut.Writer.TryWrite(evicted))
            Telemetry.RecordDroppedReplicaFrame();
    }

    public bool TryEnqueue(IPacket packet)
    {
        if (!IsConnected) return false;
        EncodedFrame frame = FrameCodec.Encode(packet);
        return TryEnqueueEncoded(frame);
    }

    /// <summary>Allows the server to encode once and fan-out the exact compressed frame to N viewers with zero re-encoding.</summary>
    public bool TryEnqueueEncoded(EncodedFrame frame)
    {
        if (!IsConnected) return false;

        if (frame.Type is PacketType.Ping or PacketType.Pong)
            return _heartbeatOut.Writer.TryWrite(frame);

        if (frame.Channel == PacketChannel.Replica && frame.Type == PacketType.ReplicaDeltaBatch)
        {
            lock (_replicaGate) return _replicaOut.Writer.TryWrite(frame with { QueuedAtMs = Environment.TickCount64 });
        }

        // A fresh snapshot can reopen the same map with the same viewer and speed.
        // Do not fold later positions into a group scheduled before that snapshot.
        if (frame.Type == PacketType.ReplicaSnapshotChunk)
        {
            lock (_replicaGate)
            {
                _pendingStops = null;
                return _reliableOut.Writer.TryWrite(frame);
            }
        }
        return _reliableOut.Writer.TryWrite(frame);
    }

    public async ValueTask<IPacket?> ReadNextPacketAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var result = await FrameCodec.ReadPacketAsync(_stream, linked.Token).ConfigureAwait(false);
        if (result == null) return null;

        LastActivityMs = Environment.TickCount64;
        Telemetry.RecordReceived(result.Value.WireBytes, result.Value.RawBytes);
        return result.Value.Packet;
    }

    private async Task SendLoopAsync()
    {
        CancellationToken ct = _cts.Token;
        Task<bool>? waitHeartbeat = null;
        Task<bool>? waitReliable = null;
        Task<bool>? waitReplica = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Keep the priority check atomic with the overflow callback. Never hold
                // the gate over a network write, a wait, or compression.
                bool ready;
                EncodedFrame frame;
                List<MotionPayload>? motion = null;
                lock (_replicaGate)
                {
                    ready = _heartbeatOut.Reader.TryRead(out frame) || _reliableOut.Reader.TryRead(out frame);
                    if (ready && frame.PendingStops is { } stops)
                    {
                        if (ReferenceEquals(stops, _pendingStops)) _pendingStops = null;
                        _stopGroups--;
                        if (stops.Count > 1) motion = stops;
                    }
                    if (!ready && _replicaOut.Reader.TryRead(out frame))
                    {
                        ready = true;
                        motion = CollectStaleMotion(frame);
                    }
                }
                if (ready)
                {
                    if (motion != null)
                    {
                        // Compress off the game thread and outside the send-queue lock.
                        var merged = ReplicaCatchUp.Merge(motion.Select(m => (ReplicaDeltaBatchPacket)
                            PacketRegistry.DeserializePayload(PacketType.ReplicaDeltaBatch, m.Bytes)));
                        frame = FrameCodec.Encode(merged) with { QueuedAtMs = frame.QueuedAtMs };
                        Telemetry.RecordCoalescedReplicaFrames(motion.Count - 1);
                    }
                    await WriteFrameAsync(frame, ct).ConfigureAwait(false);
                    continue;
                }

                // WhenAny leaves the other wait pending. Reuse it so even a long run of
                // one traffic type retains at most one waiter per channel.
                if (waitHeartbeat is { IsCompleted: true }) waitHeartbeat = null;
                if (waitReliable is { IsCompleted: true }) waitReliable = null;
                if (waitReplica is { IsCompleted: true }) waitReplica = null;
                if (!_heartbeatOut.Reader.Completion.IsCompleted)
                    waitHeartbeat ??= _heartbeatOut.Reader.WaitToReadAsync(ct).AsTask();
                if (!_reliableOut.Reader.Completion.IsCompleted)
                    waitReliable ??= _reliableOut.Reader.WaitToReadAsync(ct).AsTask();
                if (!_replicaOut.Reader.Completion.IsCompleted)
                    waitReplica ??= _replicaOut.Reader.WaitToReadAsync(ct).AsTask();

                if (waitHeartbeat != null && waitReliable != null && waitReplica != null)
                    await Task.WhenAny(waitHeartbeat, waitReliable, waitReplica).ConfigureAwait(false);
                else if (waitHeartbeat != null && (waitReliable ?? waitReplica) is { } second)
                    await Task.WhenAny(waitHeartbeat, second).ConfigureAwait(false);
                else if (waitReliable != null && waitReplica != null)
                    await Task.WhenAny(waitReliable, waitReplica).ConfigureAwait(false);
                else if ((waitHeartbeat ?? waitReliable ?? waitReplica) is { } remaining)
                    await remaining.ConfigureAwait(false);
                else
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            Close();
        }
    }

    private List<MotionPayload>? CollectStaleMotion(EncodedFrame first)
    {
        // At 20 Hz, wait for more than two frame intervals of real queueing.
        // Also handle a burst already delayed upstream. Leave the most recent
        // sample for interpolation and preserve the final state of *every* pawn.
        var reader = _replicaOut.Reader;
        if (first.Motion is not { } start || reader.Count < 2 ||
            (reader.Count < 8 && Environment.TickCount64 - first.QueuedAtMs < 125)) return null;
        List<MotionPayload>? motion = null;
        while (reader.Count > 1 && reader.TryPeek(out var next) && next.Motion is { } sample && start.SameStream(sample))
        {
            reader.TryRead(out _);
            (motion ??= [start]).Add(sample);
        }
        return motion;
    }

    private async ValueTask WriteFrameAsync(EncodedFrame frame, CancellationToken ct)
    {
        long started = Environment.TickCount64;
        if (frame.QueuedAtMs > 0 && started - frame.QueuedAtMs > Volatile.Read(ref _longestQueueMs))
            Volatile.Write(ref _longestQueueMs, started - frame.QueuedAtMs);
        Volatile.Write(ref _writingSinceMs, started);
        try
        {
            await _stream.WriteAsync(frame.Buffer, ct).ConfigureAwait(false);
        }
        finally
        {
            long elapsed = Environment.TickCount64 - started;
            if (elapsed > Volatile.Read(ref _longestWriteMs)) Volatile.Write(ref _longestWriteMs, elapsed);
            Volatile.Write(ref _writingSinceMs, 0);
        }
        Telemetry.RecordSent(frame.WireBytes, frame.RawPayloadBytes);
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { _heartbeatOut.Writer.TryComplete(); } catch { }
        try { _reliableOut.Writer.TryComplete(); } catch { }
        try { _replicaOut.Writer.TryComplete(); } catch { }
        try { _cts.Cancel(); } catch { }
        CloseTransport();
    }

    private void CloseTransport()
    {
        try { _stream.Dispose(); } catch { }
        try { _tcp?.Close(); } catch { }
    }

    /// <summary>Completes queues and allows queued reliable packets (e.g. Reject/Kick) to flush before closing.</summary>
    public void CloseAfterFlush(int maxWaitMs = 300)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { _heartbeatOut.Writer.TryComplete(); } catch { }
        try { _reliableOut.Writer.TryComplete(); } catch { }
        try { _replicaOut.Writer.TryComplete(); } catch { }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAny(_sendLoopTask, Task.Delay(maxWaitMs)).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                try { _cts.Cancel(); } catch { }
                CloseTransport();
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        try { await _sendLoopTask.ConfigureAwait(false); } catch { }
        _cts.Dispose();
        _tcp?.Dispose();
    }
}
