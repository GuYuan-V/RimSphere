namespace RimSphere.Protocol;

// Complete sparse replacement. A missing update means "unchanged", an empty
// one clears all previous suppression, even when a pawn just left the map.
public sealed class ReplicaSuppression
{
    [Flags]
    public enum State : byte { Building = 0, Suppressed = 1, Hunkering = 2, Crouching = 4, SeekingCover = 8 }

    public readonly record struct Entry(int PawnId, ushort Amount10, ushort Threshold10, State Flags)
    {
        public bool Suppressed => (Flags & State.Suppressed) != 0;
        // In CE a pawn can remain hunkered after the amount reaches zero.
        public bool Valid => PawnId > 0 && Amount10 <= 10500 && (byte)Flags < 16 &&
            (Suppressed || (Flags == State.Building && Amount10 > 0));
    }

    public const int MaxRows = 512;
    public long Revision { get; init; }
    public List<Entry> Rows { get; } = new();

    public static void Write(BinaryPackWriter w, ReplicaSuppression? value)
    {
        if (value == null) { w.WriteByte(0); return; }
        if (value.Rows.Count > MaxRows || value.Revision < 1)
            throw new InvalidDataException("Invalid suppression update.");
        w.WriteVarUInt32((uint)value.Rows.Count + 1);
        w.WriteVarInt64(value.Revision);
        foreach (var row in value.Rows)
        {
            w.WriteVarInt32(row.PawnId);
            w.WriteUInt16(row.Amount10);
            w.WriteUInt16(row.Threshold10);
            w.WriteByte((byte)row.Flags);
        }
    }

    public static ReplicaSuppression? Read(ref BinaryPackReader r)
    {
        uint size = r.ReadVarUInt32();
        if (size == 0) return null;
        if (size > MaxRows + 1) throw new InvalidDataException("Too many suppressed pawns.");
        var data = new ReplicaSuppression { Revision = r.ReadVarInt64() };
        if (data.Revision < 1) throw new InvalidDataException("Invalid suppression revision.");
        var ids = new HashSet<int>();
        for (int i = 1; i < size; i++)
        {
            var row = new Entry(r.ReadVarInt32(), r.ReadUInt16(), r.ReadUInt16(), (State)r.ReadByte());
            if (!row.Valid || !ids.Add(row.PawnId)) throw new InvalidDataException("Invalid suppression state.");
            data.Rows.Add(row);
        }
        return data;
    }
}
