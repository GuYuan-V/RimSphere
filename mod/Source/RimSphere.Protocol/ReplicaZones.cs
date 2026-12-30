namespace RimSphere.Protocol;

/// <summary>Self-contained, run-length encoded zone layer. Repeatable after a dropped delta.</summary>
public sealed class ReplicaZones
{
    public const int MaxZones = 2048;
    public const int Unrestricted = -1, HomeArea = -2;
    private const int MaxAssignments = 4096;
    private const int MaxBytes = 192 * 1024;
    private readonly byte[] _payload;

    public sealed record Row(int Id, string Label, int Rgba, bool Hidden, bool Growing,
        string Plant, bool AllowSow, bool AllowCut, byte Priority, int[] Cells, ReplicaStorageFilter? Filter = null);
    public sealed record Allowed(int Id, string Label, int Rgba, int[] Cells);
    public readonly record struct Assignment(int PawnId, int AreaId, bool Locked);
    public sealed record Shelf(int ThingId, string DefName, byte Priority, ReplicaStorageFilter Filter);
    public sealed record Member(int ThingId, string DefName);
    public sealed record Group(int Id, string Label, Member[] Members, byte Priority, ReplicaStorageFilter Filter);
    public sealed record Layer(int Width, int Height, int[] Home, int[] BuildRoof, int[] NoRoof, Row[] Zones)
    {
        public Allowed[] Areas { get; init; } = [];
        public Assignment[] Assignments { get; init; } = [];
        public Shelf[] Shelves { get; init; } = [];
        public Group[] Groups { get; init; } = [];
    }

    private ReplicaZones(byte[] payload) => _payload = payload;

    public bool SameAs(ReplicaZones? other) => other != null && _payload.AsSpan().SequenceEqual(other._payload);

    public bool Fits(int width, int height)
    {
        var r = new BinaryPackReader(_payload);
        return r.ReadUInt16() == width && r.ReadUInt16() == height;
    }

    public static void Write(BinaryPackWriter w, ReplicaZones? value) =>
        w.WriteBytes(value?._payload ?? Array.Empty<byte>());

    public static ReplicaZones? Read(ref BinaryPackReader r)
    {
        byte[] payload = r.ReadBytes();
        if (payload.Length > MaxBytes) throw new InvalidDataException("Zone layer too large.");
        return payload.Length == 0 ? null : new ReplicaZones(payload);
    }

    // Pack zone membership for transmission.
    public static ReplicaZones Pack(Layer layer)
    {
        int size = GridSize(layer.Width, layer.Height);
        if (layer.Zones.Length > MaxZones || layer.Shelves.Length > MaxZones ||
            layer.Groups.Length > MaxZones || layer.Areas.Length > 10)
            throw new InvalidDataException("Too many zones.");
        using var w = new BinaryPackWriter();
        w.WriteUInt16((ushort)layer.Width);
        w.WriteUInt16((ushort)layer.Height);
        WriteCells(w, layer.Home, size);
        WriteCells(w, layer.BuildRoof, size);
        WriteCells(w, layer.NoRoof, size);
        w.WriteVarUInt32((uint)layer.Zones.Length);
        // One dictionary for the whole map. Stockpiles with similar allowances share names,
        // and large categories of consecutive indices cost just one encoded run.
        string[] names = layer.Zones.Where(z => !z.Growing && z.Filter != null).Select(z => z.Filter!)
            .Concat(layer.Shelves.Select(s => s.Filter)).Concat(layer.Groups.Select(g => g.Filter))
            .SelectMany(f => f.Allowed.Concat(f.BlockedSpecial))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        ReplicaZoneEdit.WriteNames(w, names);
        var index = new Dictionary<string, int>(names.Length, StringComparer.Ordinal);
        for (int i = 0; i < names.Length; i++) index.Add(names[i], i);
        int filterBudget = 1024 * 1024;
        void WriteFilter(ReplicaStorageFilter filter)
        {
            if (!filter.HitPoints.Valid || !filter.Quality.Valid ||
                (filterBudget -= filter.Allowed.Length + filter.BlockedSpecial.Length) < 0)
                throw new InvalidDataException("Invalid zone filter.");
            w.WriteSingle(filter.HitPoints.Min);
            w.WriteSingle(filter.HitPoints.Max);
            w.WriteByte(filter.Quality.Min);
            w.WriteByte(filter.Quality.Max);
            WriteCells(w, Array.ConvertAll(filter.Allowed, name => index[name]), names.Length);
            WriteCells(w, Array.ConvertAll(filter.BlockedSpecial, name => index[name]), names.Length);
        }
        var ids = new HashSet<int>();
        var occupied = new System.Collections.BitArray(layer.Zones.Length > 1 ? size : 0);
        int remaining = size;
        foreach (var zone in layer.Zones)
        {
            if (zone.Id < 0 || !ids.Add(zone.Id) || zone.Cells.Length == 0 || (remaining -= zone.Cells.Length) < 0 ||
                zone.Priority > 5)
                throw new InvalidDataException("Invalid zone.");
            w.WriteVarInt32(zone.Id);
            w.WriteString(zone.Label);
            w.WriteInt32(zone.Rgba);
            w.WriteBool(zone.Hidden);
            w.WriteBool(zone.Growing);
            if (zone.Growing)
            {
                w.WriteString(zone.Plant);
                w.WriteBool(zone.AllowSow);
                w.WriteBool(zone.AllowCut);
            }
            else
            {
                w.WriteByte(zone.Priority);
                w.WriteBool(zone.Filter != null);
                if (zone.Filter is { } filter) WriteFilter(filter);
            }
            WriteCells(w, zone.Cells, size);
            CheckOverlap(occupied, zone.Cells);
            if (w.Length > MaxBytes) throw new InvalidDataException("Zone layer too large.");
        }
        ids.Clear();
        w.WriteVarUInt32((uint)layer.Shelves.Length);
        foreach (var shelf in layer.Shelves)
        {
            if (shelf.ThingId <= 0 || !ids.Add(shelf.ThingId) || shelf.Priority > 5 ||
                string.IsNullOrWhiteSpace(shelf.DefName)) throw new InvalidDataException("Invalid shelf.");
            w.WriteVarInt32(shelf.ThingId);
            w.WriteString(shelf.DefName);
            w.WriteByte(shelf.Priority);
            WriteFilter(shelf.Filter);
            if (w.Length > MaxBytes) throw new InvalidDataException("Zone layer too large.");
        }
        // Independent shelves and grouped members share the same thing-ID namespace.
        var groupIds = new HashSet<int>();
        w.WriteVarUInt32((uint)layer.Groups.Length);
        foreach (var group in layer.Groups)
        {
            CheckGroup(group.Id, group.Label, group.Priority, group.Members.Length, groupIds, ids.Count);
            w.WriteVarInt32(group.Id);
            w.WriteString(group.Label);
            w.WriteByte(group.Priority);
            w.WriteVarUInt32((uint)group.Members.Length);
            foreach (var item in group.Members)
            {
                CheckMember(item, ids);
                w.WriteVarInt32(item.ThingId);
                w.WriteString(item.DefName);
            }
            WriteFilter(group.Filter);
            if (w.Length > MaxBytes) throw new InvalidDataException("Zone layer too large.");
        }
        ids.Clear();
        w.WriteVarUInt32((uint)layer.Areas.Length);
        foreach (var area in layer.Areas)
        {
            if (area.Id < 0 || !ids.Add(area.Id)) throw new InvalidDataException("Invalid allowed area.");
            w.WriteVarInt32(area.Id);
            w.WriteString(area.Label);
            w.WriteInt32(area.Rgba);
            WriteCells(w, area.Cells, size);
        }
        if (layer.Assignments.Length > MaxAssignments) throw new InvalidDataException("Too many pawn assignments.");
        var pawnIds = new HashSet<int>();
        w.WriteVarUInt32((uint)layer.Assignments.Length);
        foreach (var row in layer.Assignments)
        {
            ValidateAssignment(row, ids, pawnIds);
            w.WriteVarInt32(row.PawnId);
            w.WriteVarInt32(row.AreaId);
            w.WriteBool(row.Locked);
        }
        if (w.Length > MaxBytes) throw new InvalidDataException("Zone layer too large.");
        return new ReplicaZones(w.ToArray());
    }

    // Decode only when the layer has changed. In particular a large rectangular home
    // area should not allocate a full grid of cell indices for each status refresh.
    public Layer Unpack()
    {
        var r = new BinaryPackReader(_payload);
        int width = r.ReadUInt16(), height = r.ReadUInt16();
        int size = GridSize(width, height);
        int[] home = ReadCells(ref r, size, size);
        int[] build = ReadCells(ref r, size, size);
        int[] noRoof = ReadCells(ref r, size, size);
        int count = r.ReadListCount();
        if (count > MaxZones) throw new InvalidDataException("Too many zones.");
        string[] names = ReplicaZoneEdit.ReadNames(ref r);
        for (int i = 1; i < names.Length; i++)
            if (string.CompareOrdinal(names[i - 1], names[i]) >= 0) throw new InvalidDataException("Invalid filter dictionary.");
        int filterBudget = 1024 * 1024;
        var rows = new Row[count];
        var ids = new HashSet<int>();
        int remaining = size;
        var occupied = new System.Collections.BitArray(count > 1 ? size : 0);
        for (int i = 0; i < count; i++)
        {
            int id = r.ReadVarInt32();
            if (id < 0 || !ids.Add(id)) throw new InvalidDataException("Invalid zone ID.");
            string label = r.ReadString();
            int rgba = r.ReadInt32();
            bool hidden = r.ReadBool(), growing = r.ReadBool();
            string plant = growing ? r.ReadString() : string.Empty;
            bool sow = growing && r.ReadBool(), cut = growing && r.ReadBool();
            byte priority = growing ? (byte)0 : r.ReadByte();
            ReplicaStorageFilter? filter = null;
            if (!growing && r.ReadBool()) filter = ReadFilter(ref r, names, ref filterBudget);
            int[] cells = ReadCells(ref r, size, remaining);
            if (cells.Length == 0 || priority > 5) throw new InvalidDataException("Invalid zone.");
            remaining -= cells.Length;
            CheckOverlap(occupied, cells);
            rows[i] = new Row(id, label, rgba, hidden, growing, plant, sow, cut, priority, cells, filter);
        }
        ids.Clear();
        int shelfCount = r.ReadListCount();
        if (shelfCount > MaxZones) throw new InvalidDataException("Too many shelves.");
        var shelves = new Shelf[shelfCount];
        for (int i = 0; i < shelfCount; i++)
        {
            int id = r.ReadVarInt32();
            string def = r.ReadString();
            byte priority = r.ReadByte();
            if (id <= 0 || !ids.Add(id) || string.IsNullOrWhiteSpace(def) || priority > 5)
                throw new InvalidDataException("Invalid shelf.");
            shelves[i] = new(id, def, priority, ReadFilter(ref r, names, ref filterBudget));
        }
        int groupCount = r.ReadListCount();
        if (groupCount > MaxZones) throw new InvalidDataException("Too many storage groups.");
        var groups = new Group[groupCount];
        var groupIds = new HashSet<int>();
        for (int i = 0; i < groupCount; i++)
        {
            int id = r.ReadVarInt32();
            string label = r.ReadString();
            byte priority = r.ReadByte();
            int members = r.ReadListCount();
            CheckGroup(id, label, priority, members, groupIds, ids.Count);
            var items = new Member[members];
            for (int j = 0; j < members; j++)
            {
                items[j] = new(r.ReadVarInt32(), r.ReadString());
                CheckMember(items[j], ids);
            }
            groups[i] = new(id, label, items, priority, ReadFilter(ref r, names, ref filterBudget));
        }
        ids.Clear();
        int areaCount = r.ReadListCount();
        if (areaCount > 10) throw new InvalidDataException("Too many allowed areas.");
        var areas = new Allowed[areaCount];
        for (int i = 0; i < areaCount; i++)
        {
            int id = r.ReadVarInt32();
            if (id < 0 || !ids.Add(id)) throw new InvalidDataException("Invalid allowed area.");
            areas[i] = new(id, r.ReadString(), r.ReadInt32(), ReadCells(ref r, size, size));
        }
        int assignmentCount = r.ReadListCount();
        if (assignmentCount > MaxAssignments) throw new InvalidDataException("Too many pawn assignments.");
        var pawnIds = new HashSet<int>();
        var assignments = new Assignment[assignmentCount];
        for (int i = 0; i < assignmentCount; i++)
        {
            assignments[i] = new(r.ReadVarInt32(), r.ReadVarInt32(), r.ReadBool());
            ValidateAssignment(assignments[i], ids, pawnIds);
        }
        if (r.Remaining != 0) throw new InvalidDataException("Unexpected zone data.");
        return new Layer(width, height, home, build, noRoof, rows)
            { Areas = areas, Shelves = shelves, Assignments = assignments, Groups = groups };
    }

    private static void CheckGroup(int id, string label, byte priority, int count, HashSet<int> ids, int used)
    {
        if (id < 0 || !ids.Add(id) || label.Length > 512 || priority > 5 || count < 1 || count > MaxZones - used)
            throw new InvalidDataException("Invalid storage group.");
    }

    private static void CheckMember(Member member, HashSet<int> ids)
    {
        if (member.ThingId <= 0 || !ids.Add(member.ThingId) || member.DefName.Length is 0 or > 512)
            throw new InvalidDataException("Invalid storage group member.");
    }

    private static void ValidateAssignment(Assignment row, HashSet<int> areas, HashSet<int> pawnIds)
    {
        if (row.PawnId <= 0 || !pawnIds.Add(row.PawnId) ||
            (row.AreaId is not (Unrestricted or HomeArea) && !areas.Contains(row.AreaId)))
            throw new InvalidDataException("Invalid pawn area assignment.");
    }

    private static ReplicaStorageFilter ReadFilter(ref BinaryPackReader r, string[] names, ref int budget)
    {
        var hp = new ReplicaHitPoints(r.ReadSingle(), r.ReadSingle());
        var quality = new ReplicaQuality(r.ReadByte(), r.ReadByte());
        if (!hp.Valid || !quality.Valid) throw new InvalidDataException("Invalid zone ranges.");
        int[] allowed = ReadCells(ref r, names.Length, Math.Min(names.Length, budget));
        budget -= allowed.Length;
        int[] special = ReadCells(ref r, names.Length, Math.Min(names.Length, budget));
        budget -= special.Length;
        return new(Array.ConvertAll(allowed, id => names[id]), Array.ConvertAll(special, id => names[id]), hp, quality);
    }

    private static void CheckOverlap(System.Collections.BitArray occupied, int[] cells)
    {
        if (occupied.Length == 0) return;
        foreach (int cell in cells)
        {
            if (occupied[cell]) throw new InvalidDataException("Overlapping zones.");
            occupied[cell] = true;
        }
    }

    private static int GridSize(int width, int height) =>
        width is > 0 and <= 1024 && height is > 0 and <= 1024
            ? width * height : throw new InvalidDataException("Invalid zone grid dimensions.");

    internal static void WriteCells(BinaryPackWriter w, int[] cells, int size)
    {
        w.WriteVarUInt32((uint)cells.Length);
        int next = 0;
        for (int i = 0; i < cells.Length;)
        {
            int start = cells[i++];
            if (start < next || start >= size) throw new InvalidDataException("Invalid zone cell order.");
            w.WriteVarUInt32((uint)(start - next));
            next = start + 1;
            while (i < cells.Length && cells[i] == next) { i++; next++; }
            if (next > size) throw new InvalidDataException("Invalid zone cell.");
            w.WriteVarUInt32((uint)(next - start));
        }
    }

    internal static int[] ReadCells(ref BinaryPackReader r, int size, int limit)
    {
        uint count = r.ReadVarUInt32();
        if (count > limit) throw new InvalidDataException("Too many zone cells.");
        var cells = new int[count];
        int next = 0;
        for (int i = 0; i < cells.Length;)
        {
            uint gap = r.ReadVarUInt32(), run = r.ReadVarUInt32();
            if (gap >= size - next || run == 0 || run > count - i || run > size - next - gap)
                throw new InvalidDataException("Invalid zone cell run.");
            next += (int)gap;
            for (int j = 0; j < run; j++) cells[i++] = next++;
        }
        return cells;
    }
}
