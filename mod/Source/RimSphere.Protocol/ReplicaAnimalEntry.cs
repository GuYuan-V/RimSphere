namespace RimSphere.Protocol;

// Kept inside the v7 event envelope so old readers can skip this record.
// Never treat a truncated page as a complete roster, even when there are zero rows.
public readonly record struct ReplicaAnimalEntry(int Id, string Kind, byte Gender, int X, int Z,
    bool Held, string Name, long AgeTicks, bool Numerical = false)
{
    public const int MaxCount = 2048;
    private const int MaxPart = 12000;
    private const int MaxBytes = 256 * 1024;

    public static void Append(List<MapDeltaEvent> events, IReadOnlyList<ReplicaAnimalEntry> rows)
    {
        if (rows.Count > MaxCount) throw new InvalidDataException("Too many animals.");
        using var b = new BinaryPackWriter();
        b.WriteVarUInt32((uint)rows.Count);
        foreach (var row in rows)
        {
            b.WriteVarInt32(row.Id);
            b.WriteString(row.Kind);
            b.WriteByte(row.Gender);
            b.WriteVarInt32(row.X);
            b.WriteVarInt32(row.Z);
            b.WriteBool(row.Held);
            b.WriteString(row.Name);
            b.WriteVarInt64(row.AgeTicks);
            b.WriteBool(row.Numerical);
        }
        if (b.Length > MaxBytes) throw new InvalidDataException("Animal roster too large.");
        var data = Convert.ToBase64String(b.ToArray());
        int parts = (data.Length + MaxPart - 1) / MaxPart;
        for (int i = 0; i < parts; ++i)
            events.Add(new MapDeltaEvent { Kind = MapDeltaEventKind.AnimalRoster, IntValue = parts,
                Flags = (byte)i, Label = data.Substring(i * MaxPart, Math.Min(MaxPart, data.Length - i * MaxPart)) });
    }

    public static ReplicaAnimalEntry[] Decode(IReadOnlyList<MapDeltaEvent> parts)
    {
        if (parts.Count is < 1 or > 30) throw new InvalidDataException("Invalid roster length.");
        for (int i = 0; i < parts.Count; ++i)
            if (parts[i].Kind != MapDeltaEventKind.AnimalRoster || parts[i].IntValue != parts.Count ||
                parts[i].Flags != i || parts[i].Label.Length is 0 or > MaxPart)
                throw new InvalidDataException("Incomplete animal roster.");
        var bytes = Convert.FromBase64String(string.Concat(parts.Select(p => p.Label)));
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Oversized roster.");
        var r = new BinaryPackReader(bytes);
        int n = r.ReadListCount();
        if (n > MaxCount) throw new InvalidDataException("Too many animals.");
        var result = new ReplicaAnimalEntry[n];
        var ids = new HashSet<int>();
        for (int i = 0; i < n; ++i)
        {
            var row = new ReplicaAnimalEntry(r.ReadVarInt32(), r.ReadString(), r.ReadByte(),
                r.ReadVarInt32(), r.ReadVarInt32(), r.ReadBool(), r.ReadString(), r.ReadVarInt64(), r.ReadBool());
            if (row.Id <= 0 || !ids.Add(row.Id) || row.Kind.Length is 0 or > 256 ||
                row.Gender > 2 || row.Name.Length > 256 || row.AgeTicks < 0)
                throw new InvalidDataException("Invalid animal record.");
            result[i] = row;
        }
        if (r.Remaining != 0) throw new InvalidDataException("Trailing animal data.");
        return result;
    }
}
