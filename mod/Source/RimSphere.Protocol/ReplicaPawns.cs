namespace RimSphere.Protocol;

public enum ReplicaPawnAction : byte
{
    Drop = 1, Consume, SetCare, SetSelfTend, AddOperation, CancelOperation, SuspendOperation, MoveOperation, Rename,
    PrisonerMode, PrisonerOption, SlaveMode, ConversionTarget, AssignPolicy, HostilityResponse,
    TrainAnimal, AnimalDesignation, AnimalSetting, InventoryStock
}

// The containing RemoteCommandPacket names exactly one controlled pawn.
// TargetId identifies a host-side held thing, medical bill or animal master.
public sealed class ReplicaPawnEdit
{
    public ReplicaPawnAction Action { get; set; }
    public int TargetId { get; set; }
    public int Value { get; set; }
    public string DefName { get; set; } = string.Empty;
    public int PartIndex { get; set; } = -1;

    public static void Write(BinaryPackWriter w, ReplicaPawnEdit? value)
    {
        w.WriteBool(value != null);
        if (value == null) return;
        w.WriteByte((byte)value.Action);
        w.WriteVarInt32(value.TargetId);
        w.WriteVarInt32(value.Value);
        w.WriteString(value.DefName);
        w.WriteVarInt32(value.PartIndex);
    }

    public static ReplicaPawnEdit? Read(ref BinaryPackReader r) => !r.ReadBool() ? null : new()
    {
        Action = (ReplicaPawnAction)r.ReadByte(), TargetId = r.ReadVarInt32(), Value = r.ReadVarInt32(),
        DefName = r.ReadString(), PartIndex = r.ReadVarInt32()
    };
}

public enum ReplicaHeldSlot : byte { Apparel, Equipment, Inventory }
public readonly record struct ReplicaHeldItem(
    int Id, ReplicaHeldSlot Slot, string DefName, string Stuff, int Count, int HitPoints, byte Quality, bool Locked);
public readonly record struct ReplicaCondition(
    int Id, string DefName, int PartIndex, float Severity, int Age, int TendTicks, float TendQuality,
    bool Permanent, bool Visible, string Source);
public readonly record struct ReplicaOperation(int Id, string Recipe, int PartIndex, bool Suspended);

// Optional, host-to-viewer state for a single equipped primary. Magazine = -1
// means this weapon has no supported ammo component. Modes are local enum
// names rather than version-dependent ordinals. Never send CLR type names.
public sealed record ReplicaCombatWeapon(int WeaponId, string DefName, int Magazine,
    string LoadedAmmo, string SelectedAmmo, string FireMode, string AimMode, string TargetMode)
{
    public bool Matches(IReadOnlyList<ReplicaHeldItem> held)
    {
        if (WeaponId <= 0 || DefName.Length is 0 or > 512 || Magazine is < -1 or > 10_000_000 ||
            LoadedAmmo.Length > 512 || SelectedAmmo.Length > 512 ||
            (Magazine < 0 && (LoadedAmmo.Length != 0 || SelectedAmmo.Length != 0)) ||
            FireMode.Length > 64 || AimMode.Length > 64 || TargetMode.Length > 64 ||
            (Magazine < 0 && FireMode.Length == 0 && AimMode.Length == 0 && TargetMode.Length == 0))
            return false;
        bool found = false;
        foreach (var item in held)
        {
            if (item.Id != WeaponId) continue;
            if (found || item.Slot != ReplicaHeldSlot.Equipment || item.DefName != DefName) return false;
            found = true;
        }
        return found;
    }
}

public sealed class ReplicaPawnDetails
{
    public int PawnId { get; set; }
    public byte Care { get; set; }
    public bool SelfTend { get; set; }
    public bool Downed { get; set; }
    public List<ReplicaHeldItem> Held { get; } = new();
    public List<ReplicaCondition> Conditions { get; } = new();
    public List<ReplicaOperation> Operations { get; } = new();
    public ReplicaCombatWeapon? CombatWeapon { get; set; }
    // Carried outside the fixed v6 row, only on the friendly stream.
    public byte[] Profile { get; set; } = [];
}

public sealed class ReplicaPawns
{
    public const int MaxProfileBytes = 12000;
    public const int ProfileBudget = 96 * 1024;
    public List<ReplicaPawnDetails> Rows { get; } = new();
    public ReplicaSuppression? Suppression { get; set; }

    public void AddProfileEvents(List<MapDeltaEvent> events)
    {
        int left = ProfileBudget;
        foreach (var row in Rows)
        {
            if (row.Profile.Length is 0 or > MaxProfileBytes || row.Profile.Length > left) continue;
            left -= row.Profile.Length;
            events.Add(new MapDeltaEvent { Kind = MapDeltaEventKind.PawnProfile, ThingId = row.PawnId,
                Label = Convert.ToBase64String(row.Profile) });
        }
    }

    public void AttachProfile(MapDeltaEvent ev)
    {
        if (ev.Kind != MapDeltaEventKind.PawnProfile || ev.Label.Length > MaxProfileBytes * 4 / 3) return;
        var row = Rows.Find(p => p.PawnId == ev.ThingId);
        if (row == null) return;
        try { row.Profile = Convert.FromBase64String(ev.Label); }
        catch (FormatException) { }
    }

    // Rows for unchanged visitors are deliberately omitted. Keep their last
    // changed gear and health if several updates are compacted while loading.
    internal static ReplicaPawns? Merge(ReplicaPawns? old, ReplicaPawns? current)
    {
        if (old == null || current == null) return current ?? old;
        var merged = new ReplicaPawns { Suppression = current.Suppression };
        merged.Rows.AddRange(current.Rows);
        var seen = current.Rows.Select(p => p.PawnId).ToHashSet();
        foreach (var row in old.Rows)
        {
            if (merged.Rows.Count >= 512) break;
            if (seen.Add(row.PawnId)) merged.Rows.Add(row);
        }
        return merged;
    }

    public static void Write(BinaryPackWriter w, ReplicaPawns? value)
    {
        w.WriteBool(value != null);
        if (value == null) return;
        w.WriteList(value.Rows, static (b, row) =>
        {
            b.WriteVarInt32(row.PawnId);
            b.WriteByte(row.Care);
            b.WriteBool(row.SelfTend);
            b.WriteBool(row.Downed);
            b.WriteList(row.Held, static (s, item) =>
            {
                s.WriteVarInt32(item.Id);
                s.WriteByte((byte)item.Slot);
                s.WriteString(item.DefName);
                s.WriteString(item.Stuff);
                s.WriteVarInt32(item.Count);
                s.WriteVarInt32(item.HitPoints);
                s.WriteByte(item.Quality);
                s.WriteBool(item.Locked);
            });
            b.WriteList(row.Conditions, static (s, h) =>
            {
                s.WriteVarInt32(h.Id);
                s.WriteString(h.DefName);
                s.WriteVarInt32(h.PartIndex);
                s.WriteSingle(h.Severity);
                s.WriteVarInt32(h.Age);
                s.WriteVarInt32(h.TendTicks);
                s.WriteSingle(h.TendQuality);
                s.WriteBool(h.Permanent);
                s.WriteBool(h.Visible);
                s.WriteString(h.Source);
            });
            b.WriteList(row.Operations, static (s, op) =>
            {
                s.WriteVarInt32(op.Id);
                s.WriteString(op.Recipe);
                s.WriteVarInt32(op.PartIndex);
                s.WriteBool(op.Suspended);
            });
            var weapon = row.CombatWeapon;
            if (weapon == null || !weapon.Matches(row.Held)) { b.WriteBool(false); return; }
            b.WriteBool(true);
            b.WriteVarInt32(weapon.WeaponId);
            b.WriteString(weapon.DefName);
            b.WriteVarInt32(weapon.Magazine);
            b.WriteString(weapon.LoadedAmmo);
            b.WriteString(weapon.SelectedAmmo);
            b.WriteString(weapon.FireMode);
            b.WriteString(weapon.AimMode);
            b.WriteString(weapon.TargetMode);
        });
        ReplicaSuppression.Write(w, value.Suppression);
    }

    public static ReplicaPawns? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        var result = new ReplicaPawns();
        int count = r.ReadListCount();
        if (count > 512) throw new InvalidDataException("Too many pawn detail rows.");
        for (int i = 0; i < count; i++)
        {
            var row = new ReplicaPawnDetails
            {
                PawnId = r.ReadVarInt32(), Care = r.ReadByte(), SelfTend = r.ReadBool(), Downed = r.ReadBool()
            };
            if (row.Care > 4 || row.PawnId <= 0) throw new InvalidDataException("Invalid pawn details.");
            int items = r.ReadListCount();
            if (items > 2048) throw new InvalidDataException("Too many held items.");
            for (int j = 0; j < items; j++)
            {
                var item = new ReplicaHeldItem(r.ReadVarInt32(), (ReplicaHeldSlot)r.ReadByte(),
                    r.ReadString(), r.ReadString(), r.ReadVarInt32(), r.ReadVarInt32(), r.ReadByte(), r.ReadBool());
                if (item.Id <= 0 || item.Slot > ReplicaHeldSlot.Inventory || item.Count <= 0)
                    throw new InvalidDataException("Invalid held item.");
                row.Held.Add(item);
            }
            int health = r.ReadListCount();
            if (health > 2048) throw new InvalidDataException("Too many conditions.");
            for (int j = 0; j < health; j++)
            {
                var h = new ReplicaCondition(r.ReadVarInt32(), r.ReadString(), r.ReadVarInt32(), r.ReadSingle(),
                    r.ReadVarInt32(), r.ReadVarInt32(), r.ReadSingle(), r.ReadBool(), r.ReadBool(), r.ReadString());
                if (!float.IsFinite(h.Severity) || !float.IsFinite(h.TendQuality) || h.PartIndex < -1)
                    throw new InvalidDataException("Invalid condition.");
                row.Conditions.Add(h);
            }
            int operations = r.ReadListCount();
            if (operations > 128) throw new InvalidDataException("Too many operations.");
            for (int j = 0; j < operations; j++)
                row.Operations.Add(new ReplicaOperation(r.ReadVarInt32(), r.ReadString(), r.ReadVarInt32(), r.ReadBool()));
            if (r.ReadBool())
            {
                var weapon = new ReplicaCombatWeapon(r.ReadVarInt32(), r.ReadString(), r.ReadVarInt32(),
                    r.ReadString(), r.ReadString(), r.ReadString(), r.ReadString(), r.ReadString());
                if (weapon.Matches(row.Held)) row.CombatWeapon = weapon;
            }
            result.Rows.Add(row);
        }
        result.Suppression = ReplicaSuppression.Read(ref r);
        return result;
    }
}
