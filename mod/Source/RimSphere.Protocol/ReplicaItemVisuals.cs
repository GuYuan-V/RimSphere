namespace RimSphere.Protocol;

/// <summary>
/// Generic, string-table-interned visual override descriptor for spawned items &amp; books.
/// Allows any mod that swaps Thing.Graphic, colors, styles, or book titles at runtime
/// (ResearchPapers, AlphaBooks, dyed/styled items, etc.) to render accurately on replicas.
/// </summary>
public sealed record ReplicaItemVisualRow(
    int ThingId,
    string TexPath = "",
    byte GraphicKind = 0,
    float DrawSizeX = 0f,
    float DrawSizeY = 0f,
    uint ColorRgba = 0,
    uint ColorTwoRgba = 0,
    string StyleDef = "",
    int GraphicIndex = -1,
    string CustomTitle = "");

public sealed class ReplicaItemVisuals
{
    public const int MaxSnapshotRows = 4096;
    public const int MaxDeltaRows = 256;
    public const int MaxStrings = 512;
    public const int MaxTitleLength = 128;
    public const int MaxSnapshotBytes = 96 * 1024;
    public const int MaxDeltaBytes = 16 * 1024;

    public const byte GraphicNone = 0;
    public const byte GraphicSingle = 1;
    public const byte GraphicMulti = 2;
    public const byte GraphicStackCount = 3;

    public List<ReplicaItemVisualRow> Rows { get; } = [];

    public static ReplicaItemVisuals? Merge(ReplicaItemVisuals? prior, ReplicaItemVisuals? current)
    {
        if (prior == null || prior.Rows.Count == 0) return current;
        if (current == null || current.Rows.Count == 0) return prior;
        var map = new Dictionary<int, ReplicaItemVisualRow>(prior.Rows.Count + current.Rows.Count);
        foreach (var r in prior.Rows) map[r.ThingId] = r;
        foreach (var r in current.Rows) map[r.ThingId] = r;
        var merged = new ReplicaItemVisuals();
        foreach (var r in map.Values)
        {
            if (merged.Rows.Count >= MaxSnapshotRows) break;
            merged.Rows.Add(r);
        }
        return merged;
    }

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    private static ushort Intern(string? value, List<string> table, Dictionary<string, ushort> lookup)
    {
        if (string.IsNullOrEmpty(value)) return 0;
        if (lookup.TryGetValue(value, out ushort existing)) return existing;
        if (table.Count >= MaxStrings) return 0;
        ushort next = (ushort)table.Count;
        table.Add(Clip(value, 256));
        lookup[value] = next;
        return next;
    }

    // Write visual details separately from stack counts.
    public static void Write(BinaryPackWriter w, ReplicaItemVisuals value, int maxRows = MaxSnapshotRows, int maxBytes = MaxSnapshotBytes)
    {
        var texTable = new List<string> { string.Empty };
        var texLookup = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var styleTable = new List<string> { string.Empty };
        var styleLookup = new Dictionary<string, ushort>(StringComparer.Ordinal);

        int count = Math.Min(value.Rows.Count, maxRows);
        var encoded = new List<(int Id, ushort Tex, byte Kind, float Sx, float Sy, uint C1, uint C2, ushort Style, int Idx, string Title)>(count);
        for (int i = 0; i < count; i++)
        {
            var r = value.Rows[i];
            if (r.ThingId <= 0) continue;
            ushort tex = Intern(r.TexPath, texTable, texLookup);
            byte kind = r.GraphicKind <= GraphicStackCount ? r.GraphicKind : GraphicNone;
            if (tex == 0) kind = GraphicNone;
            ushort style = Intern(r.StyleDef, styleTable, styleLookup);
            float sx = float.IsFinite(r.DrawSizeX) && r.DrawSizeX > 0f && r.DrawSizeX <= 16f ? r.DrawSizeX : 0f;
            float sy = float.IsFinite(r.DrawSizeY) && r.DrawSizeY > 0f && r.DrawSizeY <= 16f ? r.DrawSizeY : 0f;
            int idx = r.GraphicIndex is >= -1 and <= 255 ? r.GraphicIndex : -1;
            string title = Clip(r.CustomTitle, MaxTitleLength);
            if (kind == GraphicNone && r.ColorRgba == 0 && r.ColorTwoRgba == 0 && style == 0 && idx < 0 && title.Length == 0)
                continue;
            encoded.Add((r.ThingId, tex, kind, sx, sy, r.ColorRgba, r.ColorTwoRgba, style, idx, title));
        }

        int start = w.Length;
        w.WriteVarUInt32((uint)texTable.Count);
        for (int i = 0; i < texTable.Count; i++) w.WriteString(texTable[i]);
        w.WriteVarUInt32((uint)styleTable.Count);
        for (int i = 0; i < styleTable.Count; i++) w.WriteString(styleTable[i]);

        int rowCountPos = encoded.Count;
        // Write into temp writer to guarantee exact byte budget compliance.
        using var body = new BinaryPackWriter(Math.Min(4096, Math.Max(64, encoded.Count * 16)));
        int written = 0;
        foreach (var e in encoded)
        {
            int before = body.Length;
            body.WriteVarInt32(e.Id);
            body.WriteVarUInt32(e.Tex);
            byte flags = e.Kind;
            if (e.Sx > 0f || e.Sy > 0f) flags |= 0x04;
            if (e.C1 != 0) flags |= 0x08;
            if (e.C2 != 0) flags |= 0x10;
            if (e.Style != 0) flags |= 0x20;
            if (e.Idx >= 0) flags |= 0x40;
            if (e.Title.Length > 0) flags |= 0x80;
            body.WriteByte(flags);
            if ((flags & 0x04) != 0) { body.WriteSingle(e.Sx); body.WriteSingle(e.Sy); }
            if ((flags & 0x08) != 0) body.WriteInt32(unchecked((int)e.C1));
            if ((flags & 0x10) != 0) body.WriteInt32(unchecked((int)e.C2));
            if ((flags & 0x20) != 0) body.WriteVarUInt32(e.Style);
            if ((flags & 0x40) != 0) body.WriteVarInt32(e.Idx);
            if ((flags & 0x80) != 0) body.WriteString(e.Title);
            if ((w.Length - start) + 4 + body.Length > maxBytes)
            {
                body.Rewind(before);
                break;
            }
            written++;
        }
        w.WriteVarUInt32((uint)written);
        var span = body.WrittenSpan;
        for (int i = 0; i < span.Length; i++) w.WriteByte(span[i]);
        _ = rowCountPos;
    }

    public static ReplicaItemVisuals Read(ref BinaryPackReader r, int maxRows = MaxSnapshotRows, int maxBytes = MaxSnapshotBytes)
    {
        int startRemaining = r.Remaining;
        int texCount = r.ReadListCount();
        if (texCount is < 1 or > MaxStrings) throw new InvalidDataException("Invalid item visual tex table.");
        var texTable = new string[texCount];
        for (int i = 0; i < texCount; i++) texTable[i] = r.ReadString();

        int styleCount = r.ReadListCount();
        if (styleCount is < 1 or > MaxStrings) throw new InvalidDataException("Invalid item visual style table.");
        var styleTable = new string[styleCount];
        for (int i = 0; i < styleCount; i++) styleTable[i] = r.ReadString();

        int rowCount = r.ReadListCount();
        if (rowCount > maxRows) throw new InvalidDataException("Too many item visual rows.");

        var result = new ReplicaItemVisuals();
        for (int i = 0; i < rowCount; i++)
        {
            int id = r.ReadVarInt32();
            int texIdx = (int)r.ReadVarUInt32();
            byte flags = r.ReadByte();
            if (id <= 0 || (uint)texIdx >= (uint)texCount)
                throw new InvalidDataException("Invalid item visual row.");
            byte kind = (byte)(flags & 0x03);
            float sx = 0f, sy = 0f;
            if ((flags & 0x04) != 0)
            {
                sx = r.ReadSingle();
                sy = r.ReadSingle();
                if (!float.IsFinite(sx) || !float.IsFinite(sy) || sx < 0f || sy < 0f || sx > 16f || sy > 16f)
                    throw new InvalidDataException("Invalid item visual draw size.");
            }
            uint c1 = (flags & 0x08) != 0 ? unchecked((uint)r.ReadInt32()) : 0;
            uint c2 = (flags & 0x10) != 0 ? unchecked((uint)r.ReadInt32()) : 0;
            string style = string.Empty;
            if ((flags & 0x20) != 0)
            {
                int si = (int)r.ReadVarUInt32();
                if ((uint)si >= (uint)styleCount) throw new InvalidDataException("Invalid item visual style index.");
                style = styleTable[si];
            }
            int gIdx = (flags & 0x40) != 0 ? r.ReadVarInt32() : -1;
            string title = (flags & 0x80) != 0 ? r.ReadString() : string.Empty;
            if (title.Length > MaxTitleLength || startRemaining - r.Remaining > maxBytes + 64)
                throw new InvalidDataException("Oversized item visual payload.");
            result.Rows.Add(new ReplicaItemVisualRow(id, texTable[texIdx], kind, sx, sy, c1, c2, style, gIdx, title));
        }
        return result;
    }
}
