namespace RimSphere.Protocol;

public readonly record struct ReplicaHitPoints(float Min, float Max)
{
    internal bool Valid => Min >= 0 && Min <= Max && Max <= 1;
}

public readonly record struct ReplicaQuality(byte Min, byte Max)
{
    internal bool Valid => Min <= Max && Max <= 6;
}

/// <summary>Def names are sorted ordinally. Special filters use the game's disallowed list convention.</summary>
public sealed record ReplicaStorageFilter(string[] Allowed, string[] BlockedSpecial,
    ReplicaHitPoints HitPoints, ReplicaQuality Quality);

public enum ZoneAction : byte
{
    Settings, ShelfSettings, CreateGrowing, CreateStockpile, Expand, Shrink, Rename, Delete, Hide,
    HomeAdd, HomeRemove, IgnoreRoof, AreaCreate, AreaCopy, AreaAdd, AreaRemove, AreaDelete,
    AreaRename, AreaInvert, AreaColor, AssignPawn, GroupSettings, ShelfLink, ShelfUnlink, GroupRename
}

/// <summary>Only explicitly edited properties cross the wire. No list replacement or toggle operations.</summary>
public sealed record ReplicaZoneEdit
{
    public const int MaxEditCells = 8192;
    public ZoneAction Action { get; init; }
    public bool RequiresPawnControl => Action == ZoneAction.AssignPawn;
    public bool RequiresPlanning => Action is not (ZoneAction.Settings or ZoneAction.ShelfSettings or
        ZoneAction.GroupSettings or ZoneAction.AssignPawn);
    public bool GroupOperation => GroupAction(Action);
    public int[] ExpectedMembers { get; init; } = [];
    public int[] ShelfIds { get; init; } = [];
    public int PawnId { get; init; }
    public int ZoneId { get; init; }
    public int[] Cells { get; init; } = [];
    public string Name { get; init; } = string.Empty;
    public int Value { get; init; }
    public string? Plant { get; init; }
    public bool? AllowSow { get; init; }
    public bool? AllowCut { get; init; }
    public byte? Priority { get; init; }
    public ReplicaHitPoints? HitPoints { get; init; }
    public ReplicaQuality? Quality { get; init; }
    public string[] Allow { get; init; } = [];
    public string[] Disallow { get; init; } = [];
    public string[] AllowSpecial { get; init; } = [];
    public string[] DisallowSpecial { get; init; } = [];

    public bool Growing => Plant != null || AllowSow != null || AllowCut != null;
    public bool FilterChanged => HitPoints != null || Quality != null || Allow.Length != 0 ||
        Disallow.Length != 0 || AllowSpecial.Length != 0 || DisallowSpecial.Length != 0;
    public bool Storage => Priority != null || FilterChanged;

    public static ReplicaZoneEdit? Difference(ReplicaZones.Row before, ReplicaZones.Row after)
    {
        if (before.Id != after.Id || before.Growing != after.Growing)
            throw new ArgumentException("Cannot edit a different zone.");
        if (before.Growing)
        {
            var plants = new ReplicaZoneEdit
            {
                ZoneId = after.Id,
                Plant = before.Plant == after.Plant ? null : after.Plant,
                AllowSow = before.AllowSow == after.AllowSow ? null : after.AllowSow,
                AllowCut = before.AllowCut == after.AllowCut ? null : after.AllowCut
            };
            return plants.Growing ? plants : null;
        }

        var a = before.Filter;
        var b = after.Filter;
        bool diff = a != null && b != null && !ReferenceEquals(a, b);
        var storage = new ReplicaZoneEdit
        {
            ZoneId = after.Id,
            Priority = before.Priority == after.Priority ? null : after.Priority,
            HitPoints = diff && a!.HitPoints != b!.HitPoints ? b.HitPoints : null,
            Quality = diff && a!.Quality != b!.Quality ? b.Quality : null,
            Allow = diff ? b!.Allowed.Except(a!.Allowed, StringComparer.Ordinal).ToArray() : [],
            Disallow = diff ? a!.Allowed.Except(b!.Allowed, StringComparer.Ordinal).ToArray() : [],
            AllowSpecial = diff ? a!.BlockedSpecial.Except(b!.BlockedSpecial, StringComparer.Ordinal).ToArray() : [],
            DisallowSpecial = diff ? b!.BlockedSpecial.Except(a!.BlockedSpecial, StringComparer.Ordinal).ToArray() : []
        };
        return storage.Storage ? storage : null;
    }

    public bool Valid()
    {
        if (GroupOperation)
        {
            if (PawnId != 0 || Value != 0 || Cells.Length != 0 || Growing ||
                ExpectedMembers.Length > ReplicaZones.MaxZones || ShelfIds.Length > ReplicaZones.MaxZones ||
                ExpectedMembers.Any(id => id <= 0) || ShelfIds.Any(id => id <= 0)) return false;
            var members = ExpectedMembers.ToHashSet();
            if (members.Count != ExpectedMembers.Length || ShelfIds.Distinct().Count() != ShelfIds.Length) return false;
            if (Action == ZoneAction.ShelfLink && ShelfIds.Length == 1)
                return !Storage && ZoneId == -1 && members.Count == 0 && LabelValid(Name);
            if (Action == ZoneAction.ShelfLink)
                return !Storage && Name.Length == 0 && ShelfIds.Length >= 2 &&
                    ((ZoneId == -1 && members.Count == 0) ||
                     (ZoneId >= 0 && members.Count >= 1 && members.Contains(ShelfIds[0]) &&
                      !ShelfIds.Skip(1).Any(members.Contains) && members.Count + ShelfIds.Length - 1 <= ReplicaZones.MaxZones));
            if (ZoneId < 0 || members.Count == 0) return false;
            if (Action == ZoneAction.ShelfUnlink)
                return !Storage && Name.Length == 0 && ShelfIds.Length > 0 && ShelfIds.All(members.Contains);
            if (ShelfIds.Length != 0) return false;
        }
        else if (ExpectedMembers.Length != 0 || ShelfIds.Length != 0) return false;
        if (RequiresPawnControl)
            return PawnId > 0 && ZoneId >= ReplicaZones.HomeArea && !Growing && !Storage &&
                Cells.Length == 0 && Value == 0 && Name.Length == 0;
        if (PawnId != 0 || ZoneId < 0 || !Enum.IsDefined(Action)) return false;
        if (!RequiresPlanning)
            return Cells.Length == 0 && Value == 0 &&
                (Action == ZoneAction.ShelfSettings ? Storage && NameValid(Name) && ZoneId > 0 : Name.Length == 0) &&
                Growing != Storage && (Plant == null || NameValid(Plant)) && Priority is null or >= 1 and <= 5 &&
                HitPoints is not { Valid: false } && Quality is not { Valid: false } &&
                ValidChanges(Allow, Disallow) && ValidChanges(AllowSpecial, DisallowSpecial);
        if (Growing || Storage) return false;
        if (Action is ZoneAction.Rename or ZoneAction.AreaRename or ZoneAction.GroupRename)
            return Cells.Length == 0 && Value == 0 && LabelValid(Name);
        if (Name.Length != 0) return false;
        if (Action is ZoneAction.Hide) return Cells.Length == 0 && Value is 0 or 1;
        if (Action is ZoneAction.AreaColor) return Cells.Length == 0 && (Value & 255) == 255;
        if (Action == ZoneAction.CreateStockpile ? Value is < 0 or > 2 : Value != 0) return false;
        if (Action is ZoneAction.CreateGrowing or ZoneAction.CreateStockpile or ZoneAction.HomeAdd
            or ZoneAction.HomeRemove or ZoneAction.IgnoreRoof or ZoneAction.AreaCreate && ZoneId != 0) return false;
        if (Action is not (ZoneAction.CreateGrowing or ZoneAction.CreateStockpile or ZoneAction.Expand
            or ZoneAction.Shrink or ZoneAction.HomeAdd or ZoneAction.HomeRemove or ZoneAction.IgnoreRoof
            or ZoneAction.AreaAdd or ZoneAction.AreaRemove)) return Cells.Length == 0;
        if (Cells.Length is 0 or > MaxEditCells) return false;
        int previous = -1;
        foreach (int cell in Cells)
        {
            if (cell <= previous || cell >= 1024 * 1024) return false;
            previous = cell;
        }
        return true;
    }

    private static bool LabelValid(string label) => label.Length is > 0 and <= 80 &&
        !string.IsNullOrWhiteSpace(label) && !label.Any(c => char.IsControl(c) || c is '<' or '>');

    private static bool ValidChanges(string[] add, string[] remove)
    {
        if (add.Length + remove.Length > MaxNames) return false;
        if (add.Length + remove.Length == 0) return true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in add) if (!NameValid(name) || !names.Add(name)) return false;
        foreach (var name in remove) if (!NameValid(name) || !names.Add(name)) return false;
        return true;
    }

    public static void Write(BinaryPackWriter w, ReplicaZoneEdit? value)
    {
        w.WriteBool(value != null);
        if (value == null) return;
        if (!value.Valid()) throw new InvalidDataException("Invalid zone edit.");
        int start = w.Length;
        w.WriteVarInt32(value.ZoneId);
        // Keep 0/1 as the original stockpile and growing-settings tags.
        w.WriteByte(value.Action == ZoneAction.Settings ? (byte)(value.Growing ? 1 : 0) : (byte)(value.Action + 1));
        if (value.RequiresPawnControl)
        {
            w.WriteVarInt32(value.PawnId);
            return;
        }
        if (value.GroupOperation)
        {
            w.WriteList(value.ExpectedMembers, static (b, id) => b.WriteVarInt32(id));
            w.WriteList(value.ShelfIds, static (b, id) => b.WriteVarInt32(id));
        }
        if (value.RequiresPlanning)
        {
            w.WriteString(value.Name);
            w.WriteVarInt32(value.Value);
            ReplicaZones.WriteCells(w, value.Cells, 1024 * 1024);
            return;
        }
        if (value.Action == ZoneAction.ShelfSettings) w.WriteString(value.Name);
        if (value.Growing)
        {
            w.WriteString(value.Plant);
            w.WriteByte(Flag(value.AllowSow));
            w.WriteByte(Flag(value.AllowCut));
            return;
        }
        w.WriteByte(value.Priority ?? 0);
        w.WriteBool(value.HitPoints != null);
        if (value.HitPoints is { } hp) { w.WriteSingle(hp.Min); w.WriteSingle(hp.Max); }
        w.WriteBool(value.Quality != null);
        if (value.Quality is { } q) { w.WriteByte(q.Min); w.WriteByte(q.Max); }
        WriteNames(w, value.Allow);
        WriteNames(w, value.Disallow);
        WriteNames(w, value.AllowSpecial);
        WriteNames(w, value.DisallowSpecial);
        if (w.Length - start > MaxEditBytes) throw new InvalidDataException("Zone edit too large.");
    }

    public static ReplicaZoneEdit? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        int start = r.Remaining;
        int id = r.ReadVarInt32();
        byte tag = r.ReadByte();
        var action = tag <= 1 ? ZoneAction.Settings : (ZoneAction)(tag - 1);
        if (action == ZoneAction.AssignPawn)
        {
            var assignment = new ReplicaZoneEdit { Action = action, ZoneId = id, PawnId = r.ReadVarInt32() };
            if (!assignment.Valid()) throw new InvalidDataException("Invalid pawn area assignment.");
            return assignment;
        }
        int[] members = GroupAction(action) ? ReadShelfIds(ref r) : [];
        int[] shelves = GroupAction(action) ? ReadShelfIds(ref r) : [];
        if (action is not (ZoneAction.Settings or ZoneAction.ShelfSettings or ZoneAction.GroupSettings))
        {
            var shape = new ReplicaZoneEdit
            {
                Action = action, ZoneId = id, Name = r.ReadString(), Value = r.ReadVarInt32(),
                ExpectedMembers = members, ShelfIds = shelves,
                Cells = ReplicaZones.ReadCells(ref r, 1024 * 1024, MaxEditCells)
            };
            if (!shape.Valid()) throw new InvalidDataException("Invalid zone operation.");
            return shape;
        }
        string def = action == ZoneAction.ShelfSettings ? r.ReadString() : string.Empty;
        ReplicaZoneEdit value;
        if (tag == 1)
        {
            string plant = r.ReadString();
            value = new ReplicaZoneEdit
            {
                ZoneId = id, Action = action, Name = def, Plant = plant.Length > 0 ? plant : null,
                AllowSow = Flag(r.ReadByte()), AllowCut = Flag(r.ReadByte())
            };
        }
        else
        {
            byte priority = r.ReadByte();
            value = new ReplicaZoneEdit
            {
                ZoneId = id, Action = action, Name = def, Priority = priority == 0 ? null : priority,
                ExpectedMembers = members, ShelfIds = shelves,
                HitPoints = r.ReadBool() ? new(r.ReadSingle(), r.ReadSingle()) : null,
                Quality = r.ReadBool() ? new(r.ReadByte(), r.ReadByte()) : null,
                Allow = ReadNames(ref r), Disallow = ReadNames(ref r),
                AllowSpecial = ReadNames(ref r), DisallowSpecial = ReadNames(ref r)
            };
        }
        if (start - r.Remaining > MaxEditBytes || !value.Valid()) throw new InvalidDataException("Invalid zone edit.");
        return value;
    }

    internal const int MaxNames = 16384;
    private static bool GroupAction(ZoneAction action) => action is ZoneAction.GroupSettings or ZoneAction.ShelfLink or
        ZoneAction.ShelfUnlink or ZoneAction.GroupRename;
    private static int[] ReadShelfIds(ref BinaryPackReader r)
    {
        int count = r.ReadListCount();
        if (count > ReplicaZones.MaxZones || count > r.Remaining) throw new InvalidDataException("Too many shelves.");
        var ids = new int[count];
        for (int i = 0; i < count; i++) ids[i] = r.ReadVarInt32();
        return ids;
    }
    private const int MaxEditBytes = 220 * 1024;
    private static byte Flag(bool? value) => value == null ? (byte)0 : value.Value ? (byte)2 : (byte)1;
    private static bool? Flag(byte value) => value switch
    {
        0 => null, 1 => false, 2 => true, _ => throw new InvalidDataException("Invalid zone toggle.")
    };

    private static bool NameValid(string name) => name is { Length: > 0 and <= 256 } && !name.Any(char.IsControl);

    // Prefix compression for long mod def names. Never assume equal short hashes or def indices across peers.
    internal static void WriteNames(BinaryPackWriter w, string[] names)
    {
        if (names.Length > MaxNames) throw new InvalidDataException("Too many zone definitions.");
        w.WriteVarUInt32((uint)names.Length);
        string prev = string.Empty;
        foreach (string name in names)
        {
            if (!NameValid(name)) throw new InvalidDataException("Invalid zone definition.");
            int common = 0;
            while (common < name.Length && common < prev.Length && name[common] == prev[common]) common++;
            if (common > 0 && char.IsHighSurrogate(name[common - 1])) common--;
            w.WriteVarUInt32((uint)common);
            w.WriteString(name[common..]);
            prev = name;
        }
    }

    internal static string[] ReadNames(ref BinaryPackReader r)
    {
        int count = r.ReadListCount();
        if (count > MaxNames || count > r.Remaining / 2) throw new InvalidDataException("Too many zone definitions.");
        string[] names = new string[count];
        string prev = string.Empty;
        for (int i = 0; i < count; i++)
        {
            uint common = r.ReadVarUInt32();
            if (common > prev.Length) throw new InvalidDataException("Invalid zone definition prefix.");
            var name = string.Concat(prev.AsSpan(0, (int)common), r.ReadString().AsSpan());
            if (!NameValid(name)) throw new InvalidDataException("Invalid zone definition.");
            names[i] = prev = name;
        }
        return names;
    }
}
