namespace RimSphere.Protocol;

public enum WalkSwitchReason : byte { None, NoRoute, Deviation, Unstable, Traffic, Stable }

/// <summary>
/// One instance per walking pawn. The host always observes at its normal rate.
/// While sending coordinates, run the route cadence in shadow to measure whether
/// returning to it would actually help this pawn.
/// </summary>
public sealed class ReplicaWalkPolicy
{
    // Choose a motion representation within the packet budget.
    public readonly record struct Decision(bool Send, uint Route, bool Switched, WalkSwitchReason Reason,
        float Error, int RouteBytes, int CoordinateBytes);

    // Estimate the serialized cost of a candidate path.
    private readonly record struct Cost(long Stamp, int Route, int Coordinate);
    private readonly Cost[] _window = new Cost[16];
    private int _head, _count, _routeBytes, _coordinateBytes;
    private ReplicaWalkCadence _cadence;
    private bool _coordinates, _haveSample, _haveVelocity;
    private long _stamp, _stableSince, _lastChange;
    private int _destination;
    private float _x, _z, _vx, _vz;
    private long _anchorMs;
    private uint _anchorPath;
    private float _anchorX, _anchorZ, _speed;

    /// <param name="route">Zero for a stop, a pause, combat or an unusable path.</param>
    /// <param name="force">Always send changes to gameplay state, refreshes and speed changes.</param>
    /// <param name="rowIndex">Index this pawn would have in the current outgoing TCP batch.</param>
    public Decision Sample(long stamp, float x, float z, uint route, bool force,
        int thingId, int pathSignature, int rowIndex)
    {
        if (route == 0)
        {
            bool switched = !_coordinates && _haveSample;
            // Path requests can still be pending on the first walking frame.
            // Only cool down after leaving a previously usable path.
            _coordinates |= switched;
            ResetSamples(stamp);
            return new(true, 0, switched, switched ? WalkSwitchReason.NoRoute : WalkSwitchReason.None, 0, 0, 0);
        }

        bool gap = _haveSample && (stamp - _stamp is <= 0 or > 350);
        if (gap) ResetSamples(stamp);
        force |= !_haveSample || _destination != pathSignature;
        bool abrupt = ObserveVelocity(stamp, x, z);
        bool repeated = abrupt && stamp - _lastChange <= 300;
        if (abrupt) _lastChange = stamp;
        float error = ForecastError(stamp, x, z);
        bool sendRoute = _cadence.ShouldSend(stamp, x, z, route, force);
        if (sendRoute) Anchor(stamp, x, z, route);

        // Count the encoded per-pawn payload of a TCP record and one optional
        // preview. No packet headers, shared trailer marker, compression or
        // server-side thinning are attributed to an individual pawn.
        int idBytes = SignedSize(thingId);
        int tcp = idBytes + 4 + 4 + SignedSize(pathSignature) + 4;
        int udp = idBytes + 4;
        int plain = tcp + udp;
        int routed = plain + UnsignedSize((uint)rowIndex) + 4 + 4;
        Record(new(stamp, sendRoute ? routed : 0, force || x != _x || z != _z ? plain : 0));

        _stamp = stamp;
        _destination = pathSignature;
        _x = x;
        _z = z;
        _haveSample = true;

        bool measured = _count >= 8 && stamp - _window[_head].Stamp >= 350;
        var fallback = gap || repeated ? WalkSwitchReason.Unstable :
            error > .35f ? WalkSwitchReason.Deviation :
            measured && _routeBytes > _coordinateBytes ? WalkSwitchReason.Traffic :
            WalkSwitchReason.None;
        if (fallback != WalkSwitchReason.None || abrupt || error > .15f) _stableSince = stamp;
        WalkSwitchReason reason = WalkSwitchReason.None;
        if (!_coordinates && fallback != WalkSwitchReason.None)
        {
            _coordinates = true;
            reason = fallback;
        }
        else if (_coordinates && measured && _coordinateBytes > 0 && stamp - _stableSince >= 650 &&
                 _routeBytes * 5 <= _coordinateBytes * 4)
        {
            _coordinates = false;
            reason = WalkSwitchReason.Stable;
            // A suppressed shadow checkpoint was never seen by the viewer.
            // Start with a fresh pair so that speed can be measured immediately.
            _cadence = default;
            sendRoute = _cadence.ShouldSend(stamp, x, z, route, true);
            _anchorPath = 0;
            Anchor(stamp, x, z, route);
        }
        return new(_coordinates || sendRoute, _coordinates ? 0 : route,
            reason != WalkSwitchReason.None, reason, error, _routeBytes, _coordinateBytes);
    }

    private void ResetSamples(long stamp)
    {
        _head = _count = _routeBytes = _coordinateBytes = 0;
        _cadence = default;
        _haveSample = _haveVelocity = false;
        _stableSince = stamp;
        _anchorPath = 0;
        _speed = _vx = _vz = 0;
    }

    private bool ObserveVelocity(long stamp, float x, float z)
    {
        if (!_haveSample)
        {
            _lastChange = stamp - 301;
            return false;
        }
        float scale = 1000f / (stamp - _stamp);
        float dx = (x - _x) * scale, dz = (z - _z) * scale;
        float before = Length(_vx, _vz), now = Length(dx, dz);
        bool turned = before > .6f && now > .6f && dx * _vx + dz * _vz < .65f * before * now;
        bool changed = Math.Max(before, now) > Math.Max(2, Math.Min(before, now) * 2.6f);
        bool abrupt = _haveVelocity && (turned || changed);
        (_vx, _vz, _haveVelocity) = (dx, dz, true);
        return abrupt;
    }

    // Match the viewer's speed estimate at the last route checkpoint. Compare
    // on the host time axis, including bends, never against a delayed draw.
    private void Anchor(long stamp, float x, float z, uint path)
    {
        long elapsed = stamp - _anchorMs;
        if (_anchorPath != 0 && elapsed is > 0 and <= 450)
        {
            float measured = Length(x - _anchorX, z - _anchorZ) * 1000 / elapsed;
            _speed = measured is < .1f or > 40 ? 0 :
                _speed == 0 ? measured : _speed + (measured - _speed) * .38f;
        }
        else _speed = 0;
        (_anchorMs, _anchorX, _anchorZ, _anchorPath) = (stamp, x, z, path);
    }

    private float ForecastError(long stamp, float x, float z)
    {
        uint path = _anchorPath;
        float px = _anchorX, pz = _anchorZ;
        if (_speed <= 0 || !ReplicaWalkRoute.TryStart(ref path, (int)px, (int)pz, out int cx, out int cz))
            return 0;
        float left = Math.Min(4, (stamp - _anchorMs) * .001f * _speed);
        do
        {
            float dx = cx + .5f - px, dz = cz + .5f - pz;
            float distance = Length(dx, dz);
            if (distance > left)
            {
                float fraction = left / distance;
                px += dx * fraction;
                pz += dz * fraction;
                break;
            }
            px = cx + .5f;
            pz = cz + .5f;
            left -= distance;
        } while (ReplicaWalkRoute.TryNext(ref path, ref cx, ref cz));
        return Length(px - x, pz - z);
    }

    private void Record(Cost next)
    {
        while (_count > 0 && (_count == _window.Length || next.Stamp - _window[_head].Stamp > 800))
        {
            var old = _window[_head];
            _routeBytes -= old.Route;
            _coordinateBytes -= old.Coordinate;
            _head = (_head + 1) % _window.Length;
            _count--;
        }
        _window[(_head + _count++) % _window.Length] = next;
        _routeBytes += next.Route;
        _coordinateBytes += next.Coordinate;
    }

    private static int SignedSize(int value) => UnsignedSize((uint)((value << 1) ^ (value >> 31)));
    private static int UnsignedSize(uint value) => value switch
    {
        < 128 => 1, < 16384 => 2, < 2097152 => 3, < 268435456 => 4, _ => 5
    };
    private static float Length(float x, float z) => MathF.Sqrt(x * x + z * z);
}
