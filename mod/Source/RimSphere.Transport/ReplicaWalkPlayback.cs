using RimSphere.Protocol;
using Point = RimSphere.Transport.ReplicaMotionTrack.Point;

namespace RimSphere.Transport;

/// <summary>Per-pawn drawing only. The combat and game clocks never use this cursor.
/// Interpolate confirmed positions first. On a short underrun only, follow a bounded
/// prefix of the host's path at the pawn's observed speed. Never aim at its job target.</summary>
public sealed class ReplicaWalkPlayback
{
    public readonly ReplicaMotionTrack Track = new();
    private Point _last, _draw;
    private uint _route;
    private double _cursor, _rate = 1, _sinceSample, _coordinateReserve;
    private double _recoverUntil;
    private float _speed;
    private bool _active, _fresh, _moving;
    private const double ReserveMs = 60;
    public const double MaxLeadMs = 850;
    public const float MaxDistance = 4;
    public bool HasRoute => _route != 0;
    public bool UsingCoordinates => _active && _moving && !HasRoute;
    public bool OutOfCoordinates { get; private set; }
    public bool Extending { get; private set; }
    public bool Waiting { get; private set; }
    public double LastStamp => _last.TimeMs;

    public bool NeedsRecovery
    {
        get
        {
            if (!_active || !_moving || !_fresh || _sinceSample is < 400 or > 2000 ||
                _last.TimeMs - _cursor is < 140 or > 2200) return false;
            float dx = _last.X - _draw.X, dz = _last.Z - _draw.Z;
            float d2 = dx * dx + dz * dz;
            return d2 is >= 1 and <= 64 && d2 <= _sinceSample * _sinceSample * .000144;
        }
    }

    // No motion is invented during a gap. Only after a new confirmed position
    // arrives, replace a large one-frame snap over open ground by a short glide.
    public void Recover(bool clear)
    {
        if (!NeedsRecovery) return;
        _recoverUntil = 0;
        if (!clear)
        {
            _draw = _last;
            _cursor = _last.TimeMs;
            Track.Sample(_cursor);
            return;
        }
        float distance = Length(_last.X - _draw.X, _last.Z - _draw.Z);
        double duration = Math.Clamp(distance * 50, 130, 360);
        _cursor = _last.TimeMs - duration;
        _recoverUntil = _last.TimeMs + 75;
        Track.Restart(_draw with { TimeMs = _cursor }, _last);
    }

    public bool Push(double stamp, float x, float z, float currentX, float currentZ, uint path,
        int width, int height) => Push(stamp, x, z, currentX, currentZ, path, width, height, false);

    public bool Push(double stamp, float x, float z, float currentX, float currentZ, uint path,
        int width, int height, bool moving, bool useRoute = true)
    {
        if (stamp <= _last.TimeMs && Track.HasSamples) return false;
        if (!(x >= 0 && x < width && z >= 0 && z < height)) return false;
        // Mixed rooms can deliver route hints to a coordinate-only client.
        // Ignore the hint here, after selection overlays have read the packet.
        if (!useRoute) path = 0;
        if (path != 0 && !Valid(path, x, z, width, height)) path = 0;
        double interval = stamp - _last.TimeMs;
        float distance = Length(x - _last.X, z - _last.Z);
        // A path by itself is not proof of motion (waiting for a door, collision,
        // or a first packet after a pause). Require measured displacement.
        moving |= path != 0;
        if (moving && _moving && interval is > 0 and <= 450)
        {
            float measured = distance * 1000 / (float)interval;
            if (measured is < .1f or > 40) _speed = 0;
            else _speed = _speed == 0 ? measured : _speed + (measured - _speed) * .38f;
        }
        else if (!moving || !_moving || interval > MaxLeadMs)
            _speed = 0;

        if (!_active && moving)
        {
            _recoverUntil = 0;
            _active = true;
            _cursor = stamp - ReserveMs;
            _draw = new(_cursor, currentX, currentZ);
            _coordinateReserve = 72;
            _sinceSample = 0;
        }
        _fresh = true;
        _moving = moving;
        _route = path;
        _last = new(stamp, x, z);
        Track.Push(stamp, x, z, currentX, currentZ);
        return true;
    }

    // A position-only preview can win the race against the reliable stop.
    // Apply the stop at the same timestamp without re-inserting a sample.
    public void ConfirmStop(double stamp)
    {
        if (stamp != _last.TimeMs) return;
        _moving = false;
        _route = 0;
        _speed = 0;
    }

    // Advance presentation time along the last known route.
    public Point Advance(double sharedMs, double elapsedMs, bool paused)
    {
        Extending = Waiting = OutOfCoordinates = false;
        if (paused)
        {
            // Even if no pawn delta accompanied the pause, discard the preview.
            _active = _moving = false;
            _route = 0;
            _speed = 0;
            return Track.Sample(double.MaxValue);
        }
        if (!_active) return Track.Sample(sharedMs);
        double dt = Math.Clamp(elapsedMs, 0, 100);
        if (_fresh)
        {
            // Use only the newest point of a burst to correct drift. Another pawn,
            // a clock heartbeat or a delayed TCP frame cannot spend this reserve.
            if (UsingCoordinates)
            {
                // Count time between groups the player could actually draw.
                // Freezing here at the map-wide clock used to let fast actors
                // consume every other pawn's last sample before its next arrived.
                if (_sinceSample is > 0 and <= 450)
                    _coordinateReserve = Math.Clamp(Math.Max(_sinceSample + 12,
                        _coordinateReserve - _sinceSample * .15), 72, 210);
                _cursor = Math.Min(_cursor, _last.TimeMs);
            }
            else _coordinateReserve = 72;
            _sinceSample = 0;
            double reserve = UsingCoordinates ? _coordinateReserve : ReserveMs;
            double error = _last.TimeMs - _cursor - reserve;
            if (error > 400)
            {
                _cursor = _last.TimeMs - reserve;
                _rate = 1;
            }
            else
            {
                // Release the temporary catch-up buffer promptly, then return
                // to the ordinary, gentler correction for arrival jitter.
                bool recovering = _recoverUntil > 0 && _cursor < _recoverUntil + 500;
                _rate = 1 + Math.Clamp(error / 650, -.09, recovering ? .20 : .12);
            }
            _fresh = false;
        }
        _sinceSample += dt;
        if (UsingCoordinates)
        {
            // Ease the remaining distance if the next coordinate is late.
            // Do not extrapolate around an unknown corner or beyond a stop.
            double left = Math.Max(0, _last.TimeMs - _cursor);
            double tail = Math.Clamp(_coordinateReserve * .30, 18, 60);
            double step = dt * _rate;
            if (left < tail && _sinceSample < _coordinateReserve * 2 + 60)
                step *= left / tail;
            _cursor += Math.Min(left, step);
            OutOfCoordinates = _cursor >= _last.TimeMs - .01;
        }
        else _cursor = Math.Min(_last.TimeMs + MaxLeadMs, _cursor + dt * _rate);
        double lead = _cursor - _last.TimeMs;
        Point target = Track.Sample(_cursor);
        if (lead > 0 && _route != 0)
        {
            float distance = (float)(lead * .001) * _speed;
            target = Follow(Math.Min(distance, MaxDistance), out bool ended);
            Waiting = ended || _speed == 0 || lead >= MaxLeadMs || distance >= MaxDistance;
            Extending = !Waiting;
        }

        // Correct a changed route or a missed group over multiple draws. Large
        // discontinuities (teleports, long suspension) must not glide across rooms.
        float dx = target.X - _draw.X, dz = target.Z - _draw.Z;
        float diff = Length(dx, dz);
        if (diff < 3 && diff > .0002f)
        {
            float smoothing = (float)(1 - Math.Exp(-dt / 29));
            float limit = Math.Max(_cursor < _recoverUntil ? 24 : 6, _speed * 1.55f) * (float)(dt * .001);
            float scale = Math.Min(smoothing, limit / diff);
            target = new(_cursor, _draw.X + dx * scale, _draw.Z + dz * scale);
        }
        else if (!_moving && lead >= 0)
        {
            _active = false;
            target = _last;
        }
        return _draw = target;
    }

    private static bool Valid(uint route, float x, float z, int width, int height)
    {
        if (!ReplicaWalkRoute.TryStart(ref route, (int)x, (int)z, out int cx, out int cz) ||
            (uint)cx >= width || (uint)cz >= height ||
            Math.Abs(cx + .5f - x) > 1.6f || Math.Abs(cz + .5f - z) > 1.6f) return false;
        while (route != 0)
            if (!ReplicaWalkRoute.TryNext(ref route, ref cx, ref cz) || (uint)cx >= width || (uint)cz >= height)
                return false;
        return true;
    }

    private Point Follow(float distance, out bool ended)
    {
        uint route = _route;
        float x = _last.X, z = _last.Z;
        ReplicaWalkRoute.TryStart(ref route, (int)x, (int)z, out int cx, out int cz);
        do
        {
            float dx = cx + .5f - x, dz = cz + .5f - z;
            float length = Length(dx, dz);
            if (length > distance)
            {
                ended = false;
                float fraction = distance / length;
                return new(_cursor, x + dx * fraction, z + dz * fraction);
            }
            x = cx + .5f;
            z = cz + .5f;
            distance -= length;
        } while (ReplicaWalkRoute.TryNext(ref route, ref cx, ref cz));
        ended = true;
        return new(_cursor, x, z);
    }

    private static float Length(float x, float z) => MathF.Sqrt(x * x + z * z);
}
