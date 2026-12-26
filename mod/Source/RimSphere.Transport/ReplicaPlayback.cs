namespace RimSphere.Transport;

/// <summary>Plays a short history on the sender's monotonic time axis. No synchronized clocks required.</summary>
public sealed class ReplicaPlaybackClock
{
    private double _lastHostMs, _lastArrivalMs, _groupHostMs, _groupArrivalMs;
    private double _rate = 1, _peakGapMs, _silentMs;
    private bool _started, _newFrame, _paused, _steady;
    public double RenderMs { get; private set; }
    public double JitterMs { get; private set; }
    // Target reserve. Even a perfectly regular 167 ms feed has to cover the
    // whole interval, despite its measured jitter being zero.
    public double BufferMs => Math.Clamp(Math.Max(68 + JitterMs * 1.1, _peakGapMs + 14), 68, 195);
    public double LastIntervalMs { get; private set; }
    public double HostIntervalMs { get; private set; }

    public void Receive(double hostMs, double arrivalMs, bool paused)
    {
        if (_started && hostMs < _lastHostMs) return;
        HostIntervalMs = _started ? hostMs - _lastHostMs : 0;
        LastIntervalMs = _started ? Math.Max(0, arrivalMs - _lastArrivalMs) : 0;
        if (!_started || paused || _paused || HostIntervalMs > 450)
        {
            JitterMs = _peakGapMs = 0;
            var start = paused ? hostMs : hostMs - BufferMs;
            RenderMs = _started ? Math.Max(RenderMs, start) : start;
            _rate = 1;
            _groupHostMs = hostMs;
            _groupArrivalMs = arrivalMs;
        }
        else if (HostIntervalMs > 0)
        {
            double deviation = Math.Min(96, Math.Abs(LastIntervalMs - HostIntervalMs));
            JitterMs += (deviation - JitterMs) * 0.125;
        }
        _started = _newFrame = true;
        _paused = paused;
        _lastHostMs = hostMs;
        _lastArrivalMs = arrivalMs;
    }

    public double Advance(double elapsedMs)
    {
        if (!_started || _paused) return RenderMs;
        double dt = Math.Clamp(elapsedMs, 0, 250);
        if (_newFrame)
        {
            // A burst can contain several samples with almost identical arrival
            // times. Retune once for the latest sample available to this draw.
            _newFrame = false;
            double gap = _lastArrivalMs - _groupArrivalMs;
            double span = _lastHostMs - _groupHostMs;
            _silentMs = 0;
            _groupArrivalMs = _lastArrivalMs;
            _groupHostMs = _lastHostMs;
            // Widen immediately, then release 120 ms per second of healthy
            // arrivals. Do not build up seconds of history after an outage.
            if (gap is > 0 and <= 450)
                _peakGapMs = Math.Max(gap, _peakGapMs - gap * .12);
            double available = _lastHostMs - RenderMs;
            // If the confirmed path lasts just until the next expected group,
            // a constant pace is smoother than easing on every last step.
            _steady = gap >= 120 && Math.Abs(gap - span) < 10 && Math.Abs(gap - available) < 10;
            if (available > 540)
            {
                RenderMs = _lastHostMs - BufferMs;
                _rate = 1;
            }
            else
            {
                // Never race through a 400ms group in 150ms and wait at its endpoint.
                double budget = Math.Max(BufferMs, Math.Min(span, gap));
                _rate = 1 + Math.Clamp((available - budget) / 600, -.12, .15);
            }
        }
        // Ease through the last part of the confirmed path if a delivery is
        // late. On a long silence stop at the last point without extrapolation.
        double left = _lastHostMs - RenderMs;
        double reserve = Math.Clamp(_peakGapMs * .25 - 16, 18, 92);
        double speed = _rate;
        if (!_steady && _silentMs < Math.Min(450, _peakGapMs * 1.6 + 50) && left < reserve)
            speed *= left / reserve;
        _silentMs += dt;
        RenderMs += Math.Min(left, dt * speed);
        return RenderMs;
    }
}

/// <summary>Bounded, allocation-free after creation. Holds the final position instead of guessing around corners.</summary>
public sealed class ReplicaMotionTrack
{
    public readonly record struct Point(double TimeMs, float X, float Z);
    private readonly Point[] _samples = new Point[12];
    private int _start;
    private int _count;
    public bool HasSamples => _count != 0;

    // Only the caller with access to the map can authorize a clear segment.
    internal void Restart(Point start, Point end)
    {
        _count = 0;
        Append(start);
        Append(end);
    }

    public void Push(double timeMs, float x, float z, float currentX, float currentZ)
    {
        var next = new Point(timeMs, x, z);
        Point last = _count == 0 ? new Point(timeMs - 50, currentX, currentZ) : At(_count - 1);
        float dx = last.X - x, dz = last.Z - z;
        if (timeMs < last.TimeMs) return;
        // A remote traversal through an unseen multi-second gap is not a
        // confirmed straight route. Snap instead of racing through walls.
        float distanceSq = dx * dx + dz * dz;
        if (distanceSq > 100 || (timeMs - last.TimeMs > 450 && distanceSq > 1))
        {
            _count = 0;
            Append(next);
            return;
        }
        if (_count == 0 || timeMs - last.TimeMs > 450)
        {
            _count = 0;
            Append(new Point(timeMs - 50, last.X, last.Z));
        }
        if (timeMs == last.TimeMs)
        {
            _samples[(_start + _count - 1) % _samples.Length] = next;
            return;
        }
        Append(next);
    }

    public Point Sample(double timeMs)
    {
        while (_count > 1 && At(1).TimeMs <= timeMs)
        {
            _start = (_start + 1) % _samples.Length;
            _count--;
        }
        Point a = At(0);
        if (_count < 2 || timeMs <= a.TimeMs) return a;
        Point b = At(1);
        float t = (float)((timeMs - a.TimeMs) / (b.TimeMs - a.TimeMs));
        return new Point(timeMs, a.X + (b.X - a.X) * t, a.Z + (b.Z - a.Z) * t);
    }

    private Point At(int index) => _samples[(_start + index) % _samples.Length];

    private void Append(Point point)
    {
        if (_count == _samples.Length)
        {
            _start = (_start + 1) % _samples.Length;
            _count--;
        }
        _samples[(_start + _count++) % _samples.Length] = point;
    }
}
