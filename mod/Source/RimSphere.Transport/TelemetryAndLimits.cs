namespace RimSphere.Transport;

/// <summary>
/// Thread-safe lightweight telemetry for real-time bandwidth & compression monitoring.
/// </summary>
public sealed class BandwidthTracker
{
    private long _totalWireSent;
    private long _totalRawSent;
    private long _totalWireReceived;
    private long _totalRawReceived;
    private long _packetsSent;
    private long _packetsReceived;
    private long _droppedStaleReplicaFrames;
    private long _coalescedReplicaFrames;

    private long _windowStartMs = Environment.TickCount64;
    private long _windowSentBytes;
    private long _windowRecvBytes;
    private double _lastSentBytesPerSec;
    private double _lastRecvBytesPerSec;
    private readonly object _lock = new();

    public void RecordSent(int wireBytes, int rawBytes)
    {
        Interlocked.Add(ref _totalWireSent, wireBytes);
        Interlocked.Add(ref _totalRawSent, rawBytes);
        Interlocked.Increment(ref _packetsSent);
        lock (_lock)
        {
            RotateWindowIfNeeded();
            _windowSentBytes += wireBytes;
        }
    }

    public void RecordReceived(int wireBytes, int rawBytes)
    {
        Interlocked.Add(ref _totalWireReceived, wireBytes);
        Interlocked.Add(ref _totalRawReceived, rawBytes);
        Interlocked.Increment(ref _packetsReceived);
        lock (_lock)
        {
            RotateWindowIfNeeded();
            _windowRecvBytes += wireBytes;
        }
    }

    public void RecordDroppedReplicaFrame() => Interlocked.Increment(ref _droppedStaleReplicaFrames);
    internal void RecordCoalescedReplicaFrames(int count) => Interlocked.Add(ref _coalescedReplicaFrames, count);

    public BandwidthSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            RotateWindowIfNeeded();
            long rawSent = Interlocked.Read(ref _totalRawSent);
            long wireSent = Interlocked.Read(ref _totalWireSent);
            double ratio = rawSent > 0 ? (double)wireSent / rawSent : 1.0;

            return new BandwidthSnapshot(
                SentBytesPerSec: _lastSentBytesPerSec,
                RecvBytesPerSec: _lastRecvBytesPerSec,
                TotalWireSent: wireSent,
                TotalWireReceived: Interlocked.Read(ref _totalWireReceived),
                TotalPacketsSent: Interlocked.Read(ref _packetsSent),
                TotalPacketsReceived: Interlocked.Read(ref _packetsReceived),
                CompressionRatio: ratio,
                DroppedStaleReplicaFrames: Interlocked.Read(ref _droppedStaleReplicaFrames))
            {
                CoalescedReplicaFrames = Interlocked.Read(ref _coalescedReplicaFrames)
            };
        }
    }

    private void RotateWindowIfNeeded()
    {
        long now = Environment.TickCount64;
        long elapsed = now - _windowStartMs;
        if (elapsed >= 1000)
        {
            double sec = elapsed / 1000.0;
            _lastSentBytesPerSec = _windowSentBytes / sec;
            _lastRecvBytesPerSec = _windowRecvBytes / sec;
            _windowSentBytes = 0;
            _windowRecvBytes = 0;
            _windowStartMs = now;
        }
    }

    public static string FormatMegabytes(double bytes)
    {
        double mb = bytes / (1024.0 * 1024.0);
        return FormattableString.Invariant($"{mb:0.00} MB");
    }

    public static string FormatRate(double bytesPerSec) => FormatMegabytes(bytesPerSec) + "/s";

    public static string FormatCount(long count) => count < 1000
        ? count.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : FormattableString.Invariant($"{count / 1000d:F2}K");
}

public readonly record struct BandwidthSnapshot(
    double SentBytesPerSec,
    double RecvBytesPerSec,
    long TotalWireSent,
    long TotalWireReceived,
    long TotalPacketsSent,
    long TotalPacketsReceived,
    double CompressionRatio,
    long DroppedStaleReplicaFrames)
{
    public long CoalescedReplicaFrames { get; init; }
}

/// <summary>
/// Per-connection token bucket protecting 10+ player public servers from packet/bandwidth floods.
/// </summary>
public sealed class TokenBucketRateLimiter
{
    private readonly double _tokensPerSecond;
    private readonly double _burstCapacity;
    private double _tokens;
    private long _lastRefillMs;
    private readonly object _lock = new();

    public TokenBucketRateLimiter(double tokensPerSecond, double burstCapacity)
    {
        _tokensPerSecond = tokensPerSecond;
        _burstCapacity = burstCapacity;
        _tokens = burstCapacity;
        _lastRefillMs = Environment.TickCount64;
    }

    public bool TryConsume(double cost = 1.0)
    {
        lock (_lock)
        {
            long now = Environment.TickCount64;
            double elapsedSec = Math.Max(0, (now - _lastRefillMs) / 1000.0);
            _lastRefillMs = now;
            _tokens = Math.Min(_burstCapacity, _tokens + elapsedSec * _tokensPerSecond);

            if (_tokens < cost)
                return false;

            _tokens -= cost;
            return true;
        }
    }
}
