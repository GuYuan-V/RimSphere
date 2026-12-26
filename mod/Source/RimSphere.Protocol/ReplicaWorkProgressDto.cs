namespace RimSphere.Protocol;

/// <summary>One host work bar at its final map position. Each entry costs six bytes.</summary>
public readonly record struct ReplicaWorkProgressDto(ushort X64, ushort Z64, byte Fill, bool AlwaysShow)
{
    public const int MaxBars = 256;
    public float X => X64 / 64f;
    public float Z => Z64 / 64f;
    public float Progress => Fill / 255f;

    public static ReplicaWorkProgressDto Create(float x, float z, float progress, bool alwaysShow)
    {
        static ushort Coord(float value) => (ushort)Math.Clamp(MathF.Round(value * 64f), 0, ushort.MaxValue);
        return new(Coord(x), Coord(z), (byte)MathF.Round(Math.Clamp(progress, 0f, 1f) * 255f), alwaysShow);
    }

    // Zero leaves the client's current set alone. One explicitly removes every old bar.
    // All other values encode a complete replacement, so the next refresh heals lost frames.
    public static void WriteList(BinaryPackWriter w, IReadOnlyList<ReplicaWorkProgressDto>? bars)
    {
        if (bars == null)
        {
            w.WriteByte(0);
            return;
        }
        if (bars.Count > MaxBars) throw new InvalidDataException("Too many work progress bars.");
        w.WriteVarUInt32((uint)bars.Count + 1);
        for (int i = 0; i < bars.Count; i++)
        {
            var bar = bars[i];
            w.WriteUInt16(bar.X64);
            w.WriteUInt16(bar.Z64);
            w.WriteByte(bar.Fill);
            w.WriteBool(bar.AlwaysShow);
        }
    }

    public static List<ReplicaWorkProgressDto>? ReadList(ref BinaryPackReader r)
    {
        uint marker = r.ReadVarUInt32();
        if (marker == 0) return null;
        if (marker > MaxBars + 1) throw new InvalidDataException("Too many work progress bars.");
        int count = (int)marker - 1;
        var bars = new List<ReplicaWorkProgressDto>(count);
        for (int i = 0; i < count; i++)
            bars.Add(new(r.ReadUInt16(), r.ReadUInt16(), r.ReadByte(), r.ReadBool()));
        return bars;
    }
}
