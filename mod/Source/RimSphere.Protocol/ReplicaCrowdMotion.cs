using Signature = RimSphere.Protocol.ReplicaViewportPolicy.PawnSignature;

namespace RimSphere.Protocol;

/// <summary>Host-only cadence for large groups of unselected NPCs. The receiver
/// still gets ordinary reliable position records and validated route hints.</summary>
public static class ReplicaCrowdMotion
{
    public const int MinimumGroup = 64;

    public static int PeriodMs(int count) => count switch
    {
        < MinimumGroup => 0,
        < 100 => 160,
        < 160 => 235,
        _ => 345
    };

    // Only unseen crowds can use this cadence. Entering the margin restores
    // the shorter interval and forces an immediate position and route refresh.
    public static int IntervalMs(int groupPeriod, bool outside) =>
        outside && groupPeriod > 0 ? Math.Min(600, groupPeriod * 2) : groupPeriod;

    // Each actor has an absolute phase, independent of list order, health
    // events and frame jitter. Never postpone the deadline on a skipped frame.
    private static bool Due(int id, long stamp, long last, int period)
    {
        if (stamp <= last || stamp - last >= period) return true;
        int phase = (int)((unchecked((uint)id * 2654435761u) >> 16) * (uint)period >> 16);
        return (stamp + phase) / period != (last + phase) / period;
    }

    // A recent reliable row already carried the full correction for this pawn.
    // Do not resend walkers at the stationary actors' calibration slot.
    public static bool Refresh(int id, long stamp, long last, bool moving) =>
        (!moving || stamp <= last || stamp - last >= 350) && Due(id, stamp, last, 1900);

    public static bool Defer(int id, long stamp, long last, int period, bool force,
        in Signature current, in Signature previous)
    {
        if (force || period <= 0 || (current.Flags & 15) != 8 || !current.SameState(previous) ||
            Due(id, stamp, last, period) || Math.Abs(current.QX - previous.QX) >= 160 ||
            Math.Abs(current.QZ - previous.QZ) >= 160) return false;

        // A route becoming blocked or newly available changes the renderer's
        // prediction. On a replan do not wait for a rotation change to correct it.
        uint path = previous.WalkRoute, next = current.WalkRoute;
        if (path == 0 || next == 0) return path == next;
        if (!ReplicaWalkRoute.TryStart(ref path, previous.QX >> 6, previous.QZ >> 6, out int x, out int z) ||
            !ReplicaWalkRoute.TryStart(ref next, current.QX >> 6, current.QZ >> 6, out int nx, out int nz)) return false;
        while (x != nx || z != nz)
            if (!ReplicaWalkRoute.TryNext(ref path, ref x, ref z)) return false;
        if (path == 0) return next == 0;
        return ReplicaWalkRoute.TryNext(ref path, ref x, ref z) &&
            ReplicaWalkRoute.TryNext(ref next, ref nx, ref nz) && x == nx && z == nz;
    }
}
