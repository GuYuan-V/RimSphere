namespace RimSphere.Protocol;

/// <summary>
/// One complete, inclusive interval of ground item IDs. Missing IDs in this interval are
/// removals. Other intervals are untouched, so dropping a page never wipes the rest of the map.
/// </summary>
public sealed class ReplicaItems
{
    public const int MaxRows = 2048;
    public const int MaxPageBytes = 32 * 1024;
    public readonly record struct Row(int Id, string Def, string Stuff, ushort X, ushort Z,
        byte Rotation, int Count, int HitPoints, byte Flags);

    public long Revision { get; }
    public int FirstId { get; }
    public int LastId { get; }
    public int NextId => LastId == int.MaxValue ? 1 : LastId + 1;
    public int Count { get; }
    private readonly byte[] _data;

    private ReplicaItems(long revision, int first, int last, int count, byte[] data)
    {
        if (revision < 1 || first < 1 || last < first || count > MaxRows || count > last - first + 1 ||
            data.Length > MaxPageBytes) throw new InvalidDataException("Invalid ground item page.");
        Revision = revision;
        FirstId = first;
        LastId = last;
        Count = count;
        _data = data;
    }

    public bool Covers(int id) => id >= FirstId && id <= LastId;

    public bool SameContents(ReplicaItems? other) => other != null && FirstId == other.FirstId &&
        LastId == other.LastId && Count == other.Count && _data.AsSpan().SequenceEqual(other._data);

    // Items dropped during a battle tend to have new (high) IDs. Keep the
    // smallest complete interval covering both old and new changes, including
    // gaps for removals. An empty replacement is a real deletion, not null.
    internal ReplicaItems ChangedInterval(ReplicaItems? old)
    {
        if (old == null || FirstId != old.FirstId || LastId != old.LastId || _data.Length < 4096)
            return this;
        var before = old.Unpack();
        var after = Unpack();
        int start = 0, endOld = before.Length, end = after.Length;
        while (start < endOld && start < end && before[start] == after[start]) start++;
        while (end > start && endOld > start && before[endOld - 1] == after[end - 1]) { endOld--; end--; }
        if (end == start && endOld == start) return this;
        int first = Math.Min(start < end ? after[start].Id : int.MaxValue,
            start < endOld ? before[start].Id : int.MaxValue);
        int last = Math.Max(end > start ? after[end - 1].Id : 0, endOld > start ? before[endOld - 1].Id : 0);
        var segment = Pack(Revision, first, new ArraySegment<Row>(after, start, end - start));
        if (segment.Count != end - start || segment._data.Length >= _data.Length) return this;
        return new ReplicaItems(Revision, first, last, segment.Count, segment._data);
    }

    public bool TryTake(long lastRevision, int mapWidth, int mapHeight, out Row[] rows)
    {
        rows = [];
        if (Revision <= lastRevision || mapWidth <= 0 || mapHeight <= 0) return false;
        var decoded = Unpack();
        foreach (var row in decoded)
            if (row.X >= mapWidth || row.Z >= mapHeight) return false;
        rows = decoded;
        return true;
    }

    // The four low bits of the existing Thing flags are reserved. Normal is a real quality;
    // zero in the high nibble means that this item has no quality component.
    public static byte WithQuality(byte flags, int quality) =>
        (byte)((flags & 15) | (quality is >= 0 and <= 6 ? (quality + 1) << 4 : 0));

    public static int Quality(byte flags) => (flags >> 4) - 1;

    public static ReplicaItems Pack(long revision, int first, IEnumerable<Row> sorted)
        => Pack(revision, first, sorted, MaxRows);

    public static ReplicaItems Pack(long revision, int first, IEnumerable<Row> sorted, int rowLimit)
    {
        if (rowLimit is < 1 or > MaxRows) throw new ArgumentOutOfRangeException(nameof(rowLimit));
        if (first < 1) throw new InvalidDataException("Invalid ground item ID.");
        using var w = new BinaryPackWriter();
        var names = new Dictionary<string, int>(StringComparer.Ordinal) { [string.Empty] = 0 };
        int previous = first - 1, last = int.MaxValue, count = 0, length = 0;
        foreach (var row in sorted)
        {
            if (row.Id <= previous) throw new InvalidDataException("Ground item IDs must be strictly increasing.");
            if (count == rowLimit)
            {
                last = row.Id - 1;
                break;
            }
            Validate(row);
            w.WriteVarUInt32((uint)(row.Id - previous));
            WriteName(row.Def);
            WriteName(row.Stuff);
            w.WriteUInt16(row.X);
            w.WriteUInt16(row.Z);
            w.WriteByte(row.Rotation);
            w.WriteVarUInt32((uint)row.Count);
            w.WriteVarInt32(row.HitPoints);
            w.WriteByte(row.Flags);
            if (w.Length > MaxPageBytes)
            {
                if (count == 0) throw new InvalidDataException("Ground item exceeds page size.");
                last = row.Id - 1;
                break;
            }
            previous = row.Id;
            length = w.Length;
            count++;
        }
        return new ReplicaItems(revision, first, last, count, w.WrittenSpan[..length].ToArray());

        void WriteName(string name)
        {
            if (names.TryGetValue(name, out int index))
            {
                w.WriteVarUInt32((uint)index);
                return;
            }
            w.WriteVarUInt32((uint)names.Count);
            names.Add(name, names.Count);
            w.WriteString(name);
        }
    }

    public Row[] Unpack()
    {
        var reader = new BinaryPackReader(_data);
        var names = new List<string> { string.Empty };
        var rows = new Row[Count];
        int previous = FirstId - 1;
        for (int i = 0; i < rows.Length; i++)
        {
            uint delta = reader.ReadVarUInt32();
            if (delta == 0 || delta > LastId - previous) throw new InvalidDataException("Invalid ground item interval.");
            previous += (int)delta;
            var row = new Row(previous, ReadName(ref reader, names), ReadName(ref reader, names),
                reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadByte(), (int)reader.ReadVarUInt32(),
                reader.ReadVarInt32(), reader.ReadByte());
            Validate(row);
            rows[i] = row;
        }
        if (reader.Remaining != 0) throw new InvalidDataException("Trailing ground item data.");
        return rows;
    }

    private static string ReadName(ref BinaryPackReader reader, List<string> names)
    {
        uint index = reader.ReadVarUInt32();
        if (index > names.Count) throw new InvalidDataException("Invalid ground item definition index.");
        if (index == names.Count) names.Add(reader.ReadString());
        return names[(int)index];
    }

    private static void Validate(Row row)
    {
        if (string.IsNullOrEmpty(row.Def) || row.Rotation > 3 || row.Count <= 0 ||
            row.HitPoints < -1 || Quality(row.Flags) > 6)
            throw new InvalidDataException("Invalid ground item data.");
    }

    public static void Write(BinaryPackWriter w, ReplicaItems? value)
    {
        w.WriteVarInt64(value?.Revision ?? 0);
        if (value == null) return;
        w.WriteVarInt32(value.FirstId);
        w.WriteVarInt32(value.LastId);
        w.WriteVarUInt32((uint)value.Count);
        w.WriteBytes(value._data);
    }

    public static ReplicaItems? Read(ref BinaryPackReader r)
    {
        long revision = r.ReadVarInt64();
        if (revision == 0) return null;
        return new ReplicaItems(revision, r.ReadVarInt32(), r.ReadVarInt32(), r.ReadListCount(), r.ReadBytes());
    }
}
