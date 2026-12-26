namespace RimSphere.Protocol;

/// <summary>Host-side decision for one pawn, in quantized coordinates. Keep sampling
/// at full rate. Omit a checkpoint only while the previous path still predicts it.</summary>
public struct ReplicaWalkCadence
{
    private long _stamp;
    private uint _path;
    private float _x, _z, _vx, _vz;

    public bool ShouldSend(long stamp, float x, float z, uint route, bool force)
    {
        long dt = stamp - _stamp;
        bool consecutive = route != 0 && _path != 0 && dt is > 0 and <= 300;
        float dx = x - _x, dz = z - _z;
        if (consecutive && !force && dt < 190 && (_vx != 0 || _vz != 0) &&
            dx * dx + dz * dz < 2.25f &&
            Math.Abs(dx - _vx * dt) <= .075f && Math.Abs(dz - _vz * dt) <= .075f &&
            SameRemainingPath(_path, (int)_x, (int)_z, route, (int)x, (int)z))
            return false;
        _vx = consecutive ? dx / dt : 0;
        _vz = consecutive ? dz / dt : 0;
        _stamp = stamp;
        _path = route;
        _x = x;
        _z = z;
        return true;
    }

    private static bool SameRemainingPath(uint sent, int sx, int sz, uint current, int x, int z)
    {
        if (!ReplicaWalkRoute.TryStart(ref sent, sx, sz, out int px, out int pz) ||
            !ReplicaWalkRoute.TryStart(ref current, x, z, out int cx, out int cz)) return false;
        // Consuming a step changes both the first cell and the tail of the
        // rolling prefix. Compare absolute cells throughout their overlap.
        while (px != cx || pz != cz)
            if (!ReplicaWalkRoute.TryNext(ref sent, ref px, ref pz)) return false;
        if (sent == 0) return false;
        while (sent != 0)
            if (!ReplicaWalkRoute.TryNext(ref sent, ref px, ref pz) ||
                !ReplicaWalkRoute.TryNext(ref current, ref cx, ref cz) || px != cx || pz != cz)
                return false;
        return true;
    }
}
