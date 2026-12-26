namespace RimSphere.Protocol;

/// <summary>Draw-only hints. One cell relative to the quantized pose plus up
/// to six adjacent steps from the host's path. Zero means hold the last point.</summary>
public static class ReplicaWalkRoute
{
    public static uint Start(int offsetX, int offsetZ) =>
        offsetX is < -3 or > 3 || offsetZ is < -3 or > 3 ? 0 :
            (uint)(1 + offsetX + 3 + 7 * (offsetZ + 3));

    public static uint Append(uint route, int dx, int dz)
    {
        if (route == 0 || dx is < -1 or > 1 || dz is < -1 or > 1 || (dx | dz) == 0)
            return route;
        int shift = 8;
        while (shift < 32 && (route >> shift) != 0) shift += 4;
        return shift < 32 ? route | ((uint)(5 + dx + dz * 3) << shift) : route;
    }

    public static bool TryStart(ref uint route, int x, int z, out int firstX, out int firstZ)
    {
        int n = (int)(route & 255) - 1;
        route >>= 8;
        firstX = x + n % 7 - 3;
        firstZ = z + n / 7 - 3;
        return n is >= 0 and < 49;
    }

    public static bool TryNext(ref uint route, ref int x, ref int z)
    {
        int n = (int)(route & 15) - 1;
        route >>= 4;
        if (n is < 0 or > 8 or 4) return false;
        x += n % 3 - 1;
        z += n / 3 - 1;
        return true;
    }

    // The optional trailer is never included in a fogged/targeted update.
    // Use ascending indices and a hard cap to bound work on crowded maps.
    private const int MaxRows = 512;
    private const byte Marker = 0x71;
    internal static void WriteTail(BinaryPackWriter w, List<CompactPawnDelta> pawns)
    {
        int start = w.Length, count = 0;
        for (int i = 0; i < pawns.Count && count < MaxRows; i++)
        {
            var p = pawns[i];
            if (p.WalkRoute == 0 || (p.Flags & 14) != 8) continue;
            if (count++ == 0) w.WriteByte(Marker);
            w.WriteVarUInt32((uint)i);
            w.WriteInt32(unchecked((int)p.WalkRoute));
        }
        if (w.Length > ProtocolConstants.MaxBulkPayloadBytes) w.Rewind(start);
    }

    internal static void ReadTail(ref BinaryPackReader r, List<CompactPawnDelta> pawns)
    {
        if (r.ReadByte() != Marker) return;
        int prev = -1, count = 0;
        while (r.Remaining > 0)
        {
            int i = (int)r.ReadVarUInt32();
            if (++count > MaxRows || i <= prev || i >= pawns.Count)
                throw new InvalidDataException("Invalid walk route index.");
            uint route = unchecked((uint)r.ReadInt32());
            if ((pawns[i].Flags & 14) == 8) pawns[i].WalkRoute = route;
            prev = i;
        }
    }
}
