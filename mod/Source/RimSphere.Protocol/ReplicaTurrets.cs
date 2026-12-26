namespace RimSphere.Protocol;

/// <summary>One complete row per changed turret. Full refreshes also remove stale rows.</summary>
public sealed class ReplicaTurrets
{
    public const int MaxRows = 512;
    public const int MaxChars = 64 * 1024;

    [Flags]
    public enum Status : ushort
    {
        Hold = 1, CanHold = 2, CanForce = 4, Reloading = 8, CombatExtended = 16, Active = 32,
        Manned = 64, Extract = 128, Burst = 256, WorldTarget = 512, CanReload = 1024,
        CanFireMode = 2048, CanAimMode = 4096, CanTargetMode = 8192
    }

    // PackedCell is one-based so a default target never points at the origin.
    public readonly record struct Target(int ThingId, int PackedCell)
    {
        internal bool Valid => ThingId >= 0 && (PackedCell == 0 ? ThingId == 0 :
            PackedCell > 0 && ((PackedCell - 1) & 65535) < 1024 && ((PackedCell - 1) >> 16) < 1024);
    }

    // Angles in tenths of a degree. CE's non-snap turrets use a second heading.
    public sealed record Row(int Id, string DefName, ushort Angle, ushort NonSnapAngle, int Cooldown, int Warmup,
        Target Current, Target Forced, Status Flags, int Magazine = 0, int Capacity = 0,
        string Loaded = "", string Selected = "", string Fire = "", string Aim = "", string TargetMode = "",
        string AmmoChoices = "")
    {
        public int Chars => DefName.Length + Loaded.Length + Selected.Length + Fire.Length + Aim.Length +
                             TargetMode.Length + AmmoChoices.Length;
        public bool Valid => Id > 0 && DefName.Length is > 0 and <= 512 &&
            Angle < 3600 && NonSnapAngle < 3600 && Cooldown is >= 0 and <= 100_000_000 &&
            Warmup is >= 0 and <= 100_000_000 && Current.Valid && Forced.Valid && (ushort)Flags <= 16383 &&
            Magazine is >= 0 and <= 10_000_000 && Capacity is >= 0 and <= 10_000_000 &&
            Loaded.Length <= 512 && Selected.Length <= 512 && Fire.Length <= 64 && Aim.Length <= 64 &&
            TargetMode.Length <= 64 && AmmoChoices.Length <= 4096 &&
            (Flags.HasFlag(Status.CombatExtended) || (Selected.Length + Fire.Length + Aim.Length +
                TargetMode.Length + AmmoChoices.Length == 0 && NonSnapAngle == 0 &&
                (Flags & (Status.WorldTarget | Status.CanReload | Status.Reloading |
                          Status.CanFireMode | Status.CanAimMode | Status.CanTargetMode)) == 0));
    }

    public bool Full { get; init; }
    public List<Row> Rows { get; } = [];

    private static void Check(Row row, HashSet<int> ids, ref int chars)
    {
        if (!row.Valid || !ids.Add(row.Id) || (chars -= row.Chars) < 0)
            throw new InvalidDataException("Invalid turret state.");
    }

    public static void Write(BinaryPackWriter w, ReplicaTurrets? data)
    {
        w.WriteBool(data != null);
        if (data == null) return;
        if (data.Rows.Count > MaxRows) throw new InvalidDataException("Too many turrets.");
        w.WriteBool(data.Full);
        w.WriteVarUInt32((uint)data.Rows.Count);
        var ids = new HashSet<int>();
        int chars = MaxChars;
        foreach (var row in data.Rows)
        {
            Check(row, ids, ref chars);
            w.WriteVarInt32(row.Id);
            w.WriteString(row.DefName);
            w.WriteUInt16((ushort)row.Flags);
            w.WriteUInt16(row.Angle);
            w.WriteVarInt32(row.Cooldown);
            w.WriteVarInt32(row.Warmup);
            w.WriteVarInt32(row.Current.ThingId);
            w.WriteVarInt32(row.Current.PackedCell);
            w.WriteVarInt32(row.Forced.ThingId);
            w.WriteVarInt32(row.Forced.PackedCell);
            w.WriteVarInt32(row.Magazine);
            w.WriteVarInt32(row.Capacity);
            w.WriteString(row.Loaded);
            if (!row.Flags.HasFlag(Status.CombatExtended)) continue;
            w.WriteUInt16(row.NonSnapAngle);
            w.WriteString(row.Selected);
            w.WriteString(row.Fire);
            w.WriteString(row.Aim);
            w.WriteString(row.TargetMode);
            w.WriteString(row.AmmoChoices);
        }
    }

    public static ReplicaTurrets? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        var data = new ReplicaTurrets { Full = r.ReadBool() };
        int count = r.ReadListCount(), chars = MaxChars;
        if (count > MaxRows) throw new InvalidDataException("Too many turrets.");
        var ids = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            int id = r.ReadVarInt32();
            string def = r.ReadString();
            var flags = (Status)r.ReadUInt16();
            bool ce = flags.HasFlag(Status.CombatExtended);
            ushort angle = r.ReadUInt16();
            int cooldown = r.ReadVarInt32(), warmup = r.ReadVarInt32();
            Target current = new(r.ReadVarInt32(), r.ReadVarInt32());
            Target forced = new(r.ReadVarInt32(), r.ReadVarInt32());
            int magazine = r.ReadVarInt32(), capacity = r.ReadVarInt32();
            string loaded = r.ReadString();
            var row = new Row(id, def, angle, ce ? r.ReadUInt16() : (ushort)0, cooldown, warmup, current,
                forced, flags, magazine, capacity, loaded, ce ? r.ReadString() : "", ce ? r.ReadString() : "",
                ce ? r.ReadString() : "", ce ? r.ReadString() : "", ce ? r.ReadString() : "");
            Check(row, ids, ref chars);
            data.Rows.Add(row);
        }
        return data;
    }
}
