namespace RimSphere.Protocol;

public sealed partial class ReplicaBills
{
    [Flags]
    public enum Options : byte
    {
        Suspended = 1, PauseWhenSatisfied = 2, IncludeEquipped = 4, IncludeTainted = 8,
        LimitToAllowedStuff = 16, Paused = 32, HostOnly = 64
    }

    public enum Repeat : byte { Count, Target, Forever }
    public enum Store : byte { Best, Floor, Specific }

    // Positive IDs identify host bills. Negative IDs exist only until the host accepts an add.
    // Stockpile IDs are -(zoneID + 1), storage buildings use their positive thingIDNumber.
    public sealed record Row(int Id, string Recipe, Options Flags, Repeat Mode, int Times, int Target,
        int Unpause, float Radius, int Worker, byte MinSkill, byte MaxSkill, Store Output, int OutputId,
        int IncludeId, ReplicaHitPoints HitPoints, ReplicaQuality Quality, string Name, ReplicaStorageFilter Filter)
    {
        public bool Has(Options option) => (Flags & option) != 0;
        public bool Valid => Id is not (0 or int.MinValue) && Recipe.Length is > 0 and <= 256 &&
            (byte)Flags < 128 && (!Has(Options.HostOnly) || Id > 0) &&
            Mode <= Repeat.Forever && Output <= Store.Specific &&
            (Output == Store.Specific) == (OutputId != 0) && OutputId != int.MinValue && IncludeId != int.MinValue &&
            Times >= 0 && Target >= 0 && Unpause >= -1 && Radius is >= 0 and <= 999 &&
            Worker >= -3 && MinSkill <= MaxSkill && MaxSkill <= 20 && HitPoints.Valid && Quality.Valid &&
            Filter.HitPoints.Valid && Filter.Quality.Valid && Name.Length <= 256;

        // Record equality alone would compare arrays by reference after a network round trip.
        public bool SameSettings(Row other) =>
            this == (other with { Filter = Filter }) &&
            Filter.HitPoints == other.Filter.HitPoints && Filter.Quality == other.Filter.Quality &&
            Filter.Allowed.AsSpan().SequenceEqual(other.Filter.Allowed) &&
            Filter.BlockedSpecial.AsSpan().SequenceEqual(other.Filter.BlockedSpecial);
    }

    // A mod may keep state outside of the fields in Row. Protect both its slot and its
    // settings on the host; a client can't remove the marker or forge a new protected row.
    public static bool PreservesHostRows(Row[] before, Row[] after)
    {
        for (int i = 0; i < Math.Max(before.Length, after.Length); i++)
        {
            if (!(i < before.Length && before[i].Has(Options.HostOnly)) &&
                !(i < after.Length && after[i].Has(Options.HostOnly))) continue;
            if (i >= before.Length || i >= after.Length || !before[i].SameSettings(after[i])) return false;
        }
        return true;
    }

    public static byte[] Encode(IReadOnlyList<Row> rows) => Encode(rows, null);

    public static byte[] Encode(IReadOnlyList<Row> rows, IngredientCatalog? catalog)
    {
        // Keep every previously supported bill stack byte-for-byte compatible.
        // A queue of different filters may overflow even if each bill fits alone.
        var legacy = TryEncode(rows, null);
        if (legacy != null) return legacy;
        if (catalog != null && TryEncode(rows, catalog) is { } compact) return compact;
        throw new InvalidDataException("Bill stack exceeds size limit.");
    }

    // Use catalog indices when the ingredient set is shared.
    private static byte[]? TryEncode(IReadOnlyList<Row> rows, IngredientCatalog? catalog)
    {
        if (rows.Count > MaxBills) throw new InvalidDataException("Too many bills.");
        var ids = new HashSet<int>();
        using var w = new BinaryPackWriter();
        w.WriteByte((byte)rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            var b = rows[i];
            if (!b.Valid || !ids.Add(b.Id)) throw new InvalidDataException("Invalid bill.");
            w.WriteVarInt32(b.Id);
            w.WriteString(b.Recipe);
            w.WriteByte((byte)b.Flags);
            w.WriteByte((byte)b.Mode);
            w.WriteVarInt32(b.Times);
            w.WriteVarInt32(b.Target);
            w.WriteVarInt32(b.Unpause);
            w.WriteSingle(b.Radius);
            w.WriteVarInt32(b.Worker);
            w.WriteByte(b.MinSkill);
            w.WriteByte(b.MaxSkill);
            w.WriteByte((byte)b.Output);
            w.WriteVarInt32(b.OutputId);
            w.WriteVarInt32(b.IncludeId);
            WriteRange(w, b.HitPoints, b.Quality);
            w.WriteString(b.Name);
            WriteRange(w, b.Filter.HitPoints, b.Filter.Quality);
            // Repeated recipes typically share the exact same ingredient list.
            int source = 0;
            for (int j = 0; j < i; j++)
            {
                if (!rows[j].Filter.Allowed.AsSpan().SequenceEqual(b.Filter.Allowed) ||
                    !rows[j].Filter.BlockedSpecial.AsSpan().SequenceEqual(b.Filter.BlockedSpecial)) continue;
                source = j + 1;
                break;
            }
            if (source > 0)
                w.WriteByte((byte)source);
            else
            {
                var names = b.Filter.Allowed;
                int start = w.Length;
                bool useBits = names.Length > ReplicaZoneEdit.MaxNames ||
                    catalog != null && names.Length * 2 > catalog.SizeBound;
                if (!useBits)
                {
                    w.WriteByte(0);
                    ReplicaZoneEdit.WriteNames(w, names);
                }
                else if (catalog == null) return null;
                if (catalog != null && (useBits || w.Length - start > catalog.SizeBound + 1))
                {
                    w.Rewind(start);
                    w.WriteByte(CatalogFilter);
                    catalog.Write(w, names);
                }
                ReplicaZoneEdit.WriteNames(w, b.Filter.BlockedSpecial);
            }
            if (w.Length > MaxTableBytes) return null;
        }
        return w.ToArray();
    }

    private static void WriteRange(BinaryPackWriter w, ReplicaHitPoints hp, ReplicaQuality quality)
    {
        w.WriteSingle(hp.Min);
        w.WriteSingle(hp.Max);
        w.WriteByte(quality.Min);
        w.WriteByte(quality.Max);
    }

    public static Row[] Decode(byte[] bytes, bool editing = false) => Decode(bytes, null, editing);

    public static Row[] Decode(byte[] bytes, IngredientCatalog? catalog, bool editing = false)
    {
        if (bytes.Length > MaxTableBytes) throw new InvalidDataException("Bill stack exceeds size limit.");
        var r = new BinaryPackReader(bytes);
        int count = r.ReadByte();
        if (count > MaxBills) throw new InvalidDataException("Too many bills.");
        var rows = new Row[count];
        var ids = new HashSet<int>();
        for (int i = 0; i < rows.Length; i++)
        {
            int id = r.ReadVarInt32();
            if ((!editing && id < 0) || !ids.Add(id)) throw new InvalidDataException("Invalid bill ID.");
            var b = new Row(id, r.ReadString(), (Options)r.ReadByte(), (Repeat)r.ReadByte(),
                r.ReadVarInt32(), r.ReadVarInt32(), r.ReadVarInt32(), r.ReadSingle(), r.ReadVarInt32(),
                r.ReadByte(), r.ReadByte(), (Store)r.ReadByte(), r.ReadVarInt32(), r.ReadVarInt32(),
                new(r.ReadSingle(), r.ReadSingle()), new(r.ReadByte(), r.ReadByte()), r.ReadString(),
                ReadFilter(ref r, rows, i, catalog));
            if (!b.Valid) throw new InvalidDataException("Invalid bill settings.");
            rows[i] = b;
        }
        if (r.Remaining != 0) throw new InvalidDataException("Trailing bill data.");
        return rows;
    }

    private static ReplicaStorageFilter ReadFilter(ref BinaryPackReader r, Row[] rows, int i, IngredientCatalog? catalog)
    {
        var hp = new ReplicaHitPoints(r.ReadSingle(), r.ReadSingle());
        var quality = new ReplicaQuality(r.ReadByte(), r.ReadByte());
        int source = r.ReadByte();
        if (source != CatalogFilter && source > i) throw new InvalidDataException("Unknown bill ingredient list.");
        if (source is > 0 and < CatalogFilter) return rows[source - 1].Filter with { HitPoints = hp, Quality = quality };
        var allowed = source != CatalogFilter ? ReplicaZoneEdit.ReadNames(ref r) :
            (catalog ?? throw new InvalidDataException("Bill requires an ingredient catalog.")).Read(ref r);
        var blocked = ReplicaZoneEdit.ReadNames(ref r);
        CheckOrder(allowed);
        CheckOrder(blocked);
        return new(allowed, blocked, hp, quality);

        static void CheckOrder(string[] names)
        {
            for (int j = 1; j < names.Length; j++)
                if (string.CompareOrdinal(names[j - 1], names[j]) >= 0)
                    throw new InvalidDataException("Bill ingredient names must be unique and sorted.");
        }
    }
}
