namespace RimSphere.Protocol;

// Friendly replica display only. Never transfer a running Job or cross-world targets.
public enum ReplicaActivity : byte { None, Sleeping, Attacking, Fleeing, MentalStateNonAggro, MentalStateAggro, Idle, MedicalRest }

[Flags]
public enum ReplicaBadgeFlags : byte { None = 0, FormingCaravan = 1, Burning = 2, Inspired = 4, Slave = 8 }

public readonly record struct ReplicaBadges(ReplicaBadgeFlags Flags, string RoleDef, string IdeoIconDef,
    string FactionDef, int ColorRgb);

public readonly record struct ReplicaColonistStatus(
    int ThingId, byte Food, byte Rest, byte Joy, ReplicaActivity Activity, string JobReport, ReplicaBadges? Badges = null);

public sealed class ReplicaColonyStatus
{
    public Dictionary<string, int> Resources { get; } = new(StringComparer.Ordinal);
    public List<ReplicaColonistStatus> Colonists { get; } = new();
    public ReplicaWorkSchedule? WorkSchedule { get; set; }
    public ReplicaResearch? Research { get; set; }
    public ReplicaPlans? Plans { get; set; }
    public ReplicaZones? Zones { get; set; }
    public ReplicaSleep? Sleep { get; set; }
    public ReplicaItems? Items { get; set; }
    public ReplicaBills? Bills { get; set; }
    public ReplicaPawns? Pawns { get; set; }
    public ReplicaFields? Fields { get; set; }
    public ReplicaCargo? Cargo { get; set; }
    public ReplicaThreatForecast? Forecast { get; set; }
    public ReplicaEnvironment? Environment { get; set; }
    public ReplicaQuests? Quests { get; set; }
    public ReplicaColonyExtras? Extras { get; set; }
    // Full copy for joining. Subsequent turret changes use the faster combat stream.
    public ReplicaTurrets? Turrets { get; set; }
    // One bit per cell, only when exploration changes or a recovery refresh is due.
    // The join snapshot already contains the complete fog grid.
    public byte[] FogMask { get; set; } = Array.Empty<byte>();
    public const int MaxFogBytes = 262144 / 8;

    public bool IsFogOnly() =>
        FogMask.Length > 0 &&
        Resources.Count == 0 &&
        Colonists.Count == 0 &&
        WorkSchedule == null &&
        Research == null &&
        Plans == null &&
        Zones == null &&
        Sleep == null &&
        Items == null &&
        Bills == null &&
        Pawns == null &&
        Fields == null &&
        Cargo == null &&
        Forecast == null &&
        Environment == null &&
        Quests == null &&
        Extras == null &&
        Turrets == null;

    // Omitted sections mean unchanged. While the play scene loads, a newer
    // status must not erase any earlier update before the viewer has seen it.
    internal ReplicaColonyStatus WithPrevious(ReplicaColonyStatus prior, bool playback = false)
    {
        ReplicaColonyStatus copy;
        if (Resources.Count == 0 && Colonists.Count == 0 && (prior.Resources.Count > 0 || prior.Colonists.Count > 0))
        {
            copy = new ReplicaColonyStatus
            {
                WorkSchedule = WorkSchedule,
                Research = Research,
                Plans = Plans,
                Zones = Zones,
                Sleep = Sleep,
                Items = Items,
                Bills = Bills,
                Pawns = Pawns,
                Fields = Fields,
                Cargo = Cargo,
                Forecast = Forecast,
                Environment = Environment,
                Quests = Quests,
                Extras = Extras,
                Turrets = Turrets,
                FogMask = FogMask
            };
            foreach (var (k, v) in prior.Resources) copy.Resources[k] = v;
            copy.Colonists.AddRange(prior.Colonists);
        }
        else
        {
            copy = (ReplicaColonyStatus)MemberwiseClone();
        }
        if (copy.FogMask.Length == 0) copy.FogMask = prior.FogMask;
        copy.WorkSchedule ??= prior.WorkSchedule;
        copy.Research ??= prior.Research;
        copy.Plans ??= prior.Plans;
        copy.Zones ??= prior.Zones;
        copy.Sleep ??= prior.Sleep;
        copy.Items ??= prior.Items;
        if (copy.Bills == null || copy.Bills.Tables.Count == 0) copy.Bills = prior.Bills ?? copy.Bills;
        copy.Pawns = ReplicaPawns.Merge(prior.Pawns, copy.Pawns);
        copy.Fields = ReplicaReadoutFilter.CarryForward(prior.Fields, copy.Fields);
        copy.Cargo ??= prior.Cargo;
        copy.Forecast ??= prior.Forecast;
        copy.Environment = ReplicaEnvironment.Merge(prior.Environment, copy.Environment, playback);
        copy.Quests ??= prior.Quests;
        copy.Extras = ReplicaColonyExtras.Merge(prior.Extras, copy.Extras);
        copy.Turrets ??= prior.Turrets;
        return copy;
    }

    public static void Write(BinaryPackWriter w, ReplicaColonyStatus? status) => Write(w, status, int.MaxValue);

    // Snapshots are chunked, but a live batch must fit one frame. Defer periodic
    // readouts before sacrificing the one-shot spawn/despawn events in that frame.
    internal static void Write(BinaryPackWriter w, ReplicaColonyStatus? status, int limit)
    {
        int start = w.Length;
        w.WriteBool(status != null);
        if (status == null) return;
        w.WriteVarUInt32((uint)status.Resources.Count);
        foreach (var (name, count) in status.Resources)
        {
            w.WriteString(name);
            w.WriteVarInt32(count);
        }
        w.WriteList(status.Colonists, static (bw, p) =>
        {
            bw.WriteVarInt32(p.ThingId);
            bw.WriteByte(p.Food);
            bw.WriteByte(p.Rest);
            bw.WriteByte(p.Joy);
            bw.WriteByte((byte)p.Activity);
            bw.WriteString(p.JobReport);
            bw.WriteBool(p.Badges.HasValue);
            if (p.Badges is not { } icons) return;
            bw.WriteByte((byte)icons.Flags);
            bw.WriteString(icons.RoleDef);
            bw.WriteString(icons.IdeoIconDef);
            bw.WriteString(icons.FactionDef);
            bw.WriteInt32(icons.ColorRgb);
        });
        ReplicaWorkSchedule.Write(w, status.WorkSchedule);
        ReplicaResearch.Write(w, status.Research);
        ReplicaPlans.Write(w, status.Plans);
        ReplicaZones.Write(w, status.Zones);
        int beforeSleep = w.Length;
        ReplicaSleep.Write(w, status.Sleep);
        int beforeItems = w.Length;
        ReplicaItems.Write(w, status.Items);
        if (status.FogMask.Length > MaxFogBytes) throw new InvalidDataException("Oversized fog mask.");
        if (w.Length > limit - 6)
        {
            w.Rewind(beforeItems);
            ReplicaItems.Write(w, null);
        }
        if (w.Length > limit - 6)
        {
            w.Rewind(beforeSleep);
            ReplicaSleep.Write(w, null);
            ReplicaItems.Write(w, null);
        }
        if (w.Length > limit - 6)
        {
            w.Rewind(start);
            w.WriteBool(false);
            return;
        }
        int section = w.Length;
        ReplicaPawns.Write(w, status.Pawns);
        if (w.Length > limit - 5) { w.Rewind(section); ReplicaPawns.Write(w, null); }
        section = w.Length;
        ReplicaBills.Write(w, status.Bills);
        if (w.Length > limit - 4) { w.Rewind(section); ReplicaBills.Write(w, null); }
        section = w.Length;
        ReplicaFields.Write(w, status.Fields);
        if (w.Length > limit - 3) { w.Rewind(section); ReplicaFields.Write(w, null); }
        // Under pressure, defer the whole page. A corpse row without its appearance
        // would incorrectly remove an already visible colonist from the bar.
        int beforeCargo = w.Length;
        var cargo = status.Cargo;
        while (true)
        {
            ReplicaCargo.Write(w, cargo);
            if (w.Length > limit - 2) { w.Rewind(beforeCargo); ReplicaCargo.Write(w, cargo = null); }
            section = w.Length;
            ReplicaTurrets.Write(w, status.Turrets);
            if (w.Length > limit - 1) { w.Rewind(section); ReplicaTurrets.Write(w, null); }
            w.WriteBytes(w.Length <= limit - status.FogMask.Length - 3 ? status.FogMask : Array.Empty<byte>());
            if (cargo == null || cargo.TryWriteVisuals(w, limit)) break;
            w.Rewind(beforeCargo);
            cargo = null;
        }
        status.Forecast?.WriteTail(w, limit);
        status.Environment?.WriteTail(w, limit);
        status.Quests?.WriteTail(w, limit);
        status.Extras?.WriteTail(w, limit);
    }

    public static ReplicaColonyStatus? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        var status = new ReplicaColonyStatus();
        int resourceCount = r.ReadListCount();
        if (resourceCount > 4096) throw new InvalidDataException("Too many resource types.");
        for (int i = 0; i < resourceCount; i++)
        {
            string name = r.ReadString();
            status.Resources[name] = Math.Max(0, r.ReadVarInt32());
        }
        int colonists = r.ReadListCount();
        if (colonists > 512) throw new InvalidDataException("Too many colonist readouts.");
        for (int i = 0; i < colonists; i++)
        {
            var row = new ReplicaColonistStatus(r.ReadVarInt32(), r.ReadByte(), r.ReadByte(),
                r.ReadByte(), (ReplicaActivity)r.ReadByte(), r.ReadString());
            if (r.ReadBool())
                row = row with { Badges = new ReplicaBadges((ReplicaBadgeFlags)r.ReadByte(), r.ReadString(),
                    r.ReadString(), r.ReadString(), r.ReadInt32()) };
            status.Colonists.Add(row);
        }
        status.WorkSchedule = ReplicaWorkSchedule.Read(ref r);
        status.Research = ReplicaResearch.Read(ref r);
        status.Plans = ReplicaPlans.Read(ref r);
        status.Zones = ReplicaZones.Read(ref r);
        status.Sleep = ReplicaSleep.Read(ref r);
        status.Items = ReplicaItems.Read(ref r);
        status.Pawns = ReplicaPawns.Read(ref r);
        status.Bills = ReplicaBills.Read(ref r);
        status.Fields = ReplicaFields.Read(ref r);
        status.Cargo = ReplicaCargo.Read(ref r);
        status.Turrets = ReplicaTurrets.Read(ref r);
        status.FogMask = r.ReadBytes();
        if (status.FogMask.Length > MaxFogBytes) throw new InvalidDataException("Oversized fog mask.");
        status.Cargo?.ReadVisuals(ref r);
        status.Forecast = ReplicaThreatForecast.ReadTail(ref r);
        status.Environment = ReplicaEnvironment.ReadTail(ref r);
        status.Quests = ReplicaQuests.ReadTail(ref r);
        status.Extras = ReplicaColonyExtras.ReadTail(ref r);
        return status;
    }
}
