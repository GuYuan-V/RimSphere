using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Row = RimSphere.Protocol.ReplicaTurrets.Row;
using Flags = RimSphere.Protocol.ReplicaTurrets.Status;
using Target = RimSphere.Protocol.ReplicaTurrets.Target;

namespace RimSphere.Client.Compat;

internal static partial class TurretSync
{
    private const string CeTurret = "CombatExtended.Building_TurretGunCE";
    private sealed class Cache
    {
        internal long NextFull;
        internal int Buildings;
        internal readonly List<Building_Turret> Guns = [];
        internal readonly Dictionary<int, Row> Sent = [];
    }
    private static readonly ConditionalWeakTable<Map, Cache> Host = new();
    private static readonly Dictionary<int, Row> Latest = [];
    private static Map? _map;
    private static bool _built;

    private static Type? CeType(Type? type, string name)
    {
        for (; type != null; type = type.BaseType)
            if (type.FullName == name && type.Assembly.GetName().Name == "CombatExtended") return type;
        return null;
    }

    // CE is a sibling of Building_TurretGun, not a subclass. Bind only fields
    // declared by the game's or CE's own base, never names supplied by a packet.
    private static Type? Contract(Building_Turret t) =>
        t is Building_TurretGun ? typeof(Building_TurretGun) : CeType(t.GetType(), CeTurret);
    private static readonly Dictionary<(Type, string), MemberInfo?> Members = [];
    private static MemberInfo? Member(Type type, string name)
    {
        if (Members.TryGetValue((type, name), out var member)) return member;
        return Members[(type, name)] = AccessTools.Field(type, name) as MemberInfo ?? AccessTools.Property(type, name);
    }
    private static object? Read(object value, Type type, string name) => Member(type, name) switch
    {
        FieldInfo f => f.GetValue(value),
        PropertyInfo p => p.GetValue(value),
        _ => null
    };
    private static void Set(object value, Type type, string name, object? data)
    {
        if (Member(type, name) is FieldInfo field && !field.IsStatic &&
            (data == null || field.FieldType.IsInstanceOfType(data))) field.SetValue(value, data);
    }
    private static ushort Angle(float value) =>
        float.IsFinite(value) ? (ushort)((int)MathF.Round((value % 360f + 360f) * 10) % 3600) : (ushort)0;
    private static Target Encode(Map map, LocalTargetInfo target)
    {
        if (!target.IsValid || (target.HasThing && (!target.Thing.Spawned || target.Thing.Map != map)) ||
            !target.Cell.InBounds(map) || target.Cell.Fogged(map)) return default;
        return new(target.Thing?.thingIDNumber ?? 0, 1 + RemoteCommandPacket.PackCell(target.Cell.x, target.Cell.z));
    }
    private static LocalTargetInfo Decode(Map map, Target value)
    {
        if (value.PackedCell == 0) return LocalTargetInfo.Invalid;
        if (value.ThingId > 0 && ReplicaClientManager.TryResolveRemoteThing(value.ThingId, out var t) &&
            t.Spawned && t.Map == map) return new(t);
        RemoteCommandPacket.UnpackCell(value.PackedCell - 1, out int x, out int z);
        var cell = new IntVec3(x, 0, z);
        return cell.InBounds(map) ? new(cell) : LocalTargetInfo.Invalid;
    }

    private static Row? CaptureOne(Building_Turret t, Type type)
    {
        object? Get(string key) => Read(t, type, key);
        if (Get("top") is not TurretTop top || Get("holdFire") is not bool hold ||
            Get("burstCooldownTicksLeft") is not int cooldown || Get("burstWarmupTicksLeft") is not int warmup)
            return null;
        bool own = t.Faction == Faction.OfPlayer;
        bool ce = type != typeof(Building_TurretGun);
        Flags flags = hold ? Flags.Hold : 0;
        if (Get("Active") is true) flags |= Flags.Active;
        if (Get("mannableComp") is CompMannable { MannedNow: true }) flags |= Flags.Manned;
        if (own && Get("CanToggleHoldFire") is true) flags |= Flags.CanHold;
        if (own && Get("CanSetForcedTarget") is true && (ce || Get("HideForceTargetGizmo") is false))
            flags |= Flags.CanForce;
        if (ce) flags |= Flags.CombatExtended;
        var gun = Get(ce ? "gunInt" : "gun") as ThingWithComps;
        if (gun != null && t.AttackVerb?.state == VerbState.Bursting) flags |= Flags.Burst;
        var row = new Row(t.thingIDNumber, t.def.defName, Angle(top.CurRotation), 0,
            Math.Max(0, cooldown), Math.Max(0, warmup), Encode(t.Map, t.CurrentTarget), Encode(t.Map, t.ForcedTarget), flags);
        if (ce) return CaptureCe(t, type, gun, row, own);
        if (gun?.TryGetComp<CompChangeableProjectile>() is { LoadedShell: { } shell } change)
            row = row with { Loaded = shell.defName, Magazine = Math.Max(0, change.loadedCount),
                Flags = own && Get("CanExtractShell") is true ? flags | Flags.Extract : flags };
        return row;
    }

    internal static ReplicaTurrets? Capture(Map map, bool initial)
    {
        if (map.Disposed || ReplicaClientManager.IsReplicaMap(map)) return null;
        var cache = initial ? new Cache() : Host.GetOrCreateValue(map);
        var buildings = map.listerBuildings;
        int count = buildings.allBuildingsColonist.Count + buildings.allBuildingsNonColonist.Count;
        long now = Environment.TickCount64;
        bool full = now >= cache.NextFull;
        if (full || cache.Buildings != count)
        {
            cache.Buildings = count;
            cache.Guns.Clear();
            void Scan(List<Building> list)
            {
                foreach (var building in list)
                    if (building is Building_Turret t && Contract(t) != null) cache.Guns.Add(t);
            }
            Scan(buildings.allBuildingsColonist);
            Scan(buildings.allBuildingsNonColonist);
        }
        bool hadRows = cache.Sent.Count != 0;
        if (full) { cache.NextFull = now + 3000; cache.Sent.Clear(); }
        if (!hadRows && cache.Guns.Count == 0) return null;
        var result = new ReplicaTurrets { Full = full };
        int chars = ReplicaTurrets.MaxChars, rows = 0;
        foreach (var turret in cache.Guns)
        {
            if (!turret.Spawned || turret.Map != map || turret.Position.Fogged(map)) continue;
            try
            {
                var row = CaptureOne(turret, Contract(turret)!);
                if (row == null || !row.Valid) continue;
                if (++rows > ReplicaTurrets.MaxRows || (chars -= row.Chars) < 0) break;
                if (cache.Sent.TryGetValue(row.Id, out var previous) && previous == row) continue;
                cache.Sent[row.Id] = row;
                result.Rows.Add(row);
            }
            catch (Exception e) { Log.WarningOnce($"[RimSphere] 无法读取炮塔 {turret.def.defName}：{e.GetBaseException().Message}", 512640); }
        }
        return result.Rows.Count > 0 || (full && hadRows) ? result : null;
    }

    internal static void Clear()
    {
        Latest.Clear();
        _map = null;
        _built = false;
    }

    private static bool Bind(Map map)
    {
        if (!ReplicaClientManager.IsReplicaMap(map) || map.Disposed ||
            !ReferenceEquals(map.Parent, ReplicaClientManager.ActiveParent)) return false;
        if (_map != map) { Clear(); _map = map; }
        return true;
    }

    internal static void OnBuilt(Map map)
    {
        if (!Bind(map)) return;
        _built = true;
        foreach (var row in Latest.Values) Project(map, row);
    }

    internal static void Apply(Map map, ReplicaTurrets? state)
    {
        if (state == null || !Bind(map)) return;
        if (state.Full) Latest.Clear();
        foreach (var row in state.Rows)
        {
            if (!row.Valid || (!Latest.ContainsKey(row.Id) && Latest.Count >= ReplicaTurrets.MaxRows)) continue;
            Latest[row.Id] = row;
            if (_built) Project(map, row);
        }
    }

    // Update passive presentation fields only. Never run a replica verb, setter
    // which starts a new burst, reload routine or job.
    private static void Project(Map map, Row row)
    {
        if (!ReplicaClientManager.TryResolveRemoteThing(row.Id, out var thing) ||
            thing is not Building_Turret { Spawned: true } t || t.Map != map || t.def.defName != row.DefName ||
            Contract(t) is not { } type || (type != typeof(Building_TurretGun)) != row.Flags.HasFlag(Flags.CombatExtended)) return;
        try
        {
            if (Read(t, type, "top") is TurretTop top) top.CurRotation = row.Angle / 10f;
            Set(t, type, "holdFire", row.Flags.HasFlag(Flags.Hold));
            Set(t, type, "burstWarmupTicksLeft", row.Warmup);
            Set(t, type, "burstCooldownTicksLeft", row.Cooldown);
            Set(t, type, "currentTargetInt", Decode(map, row.Current));
            Set(t, typeof(Building_Turret), "forcedTarget", Decode(map, row.Forced));
            if (type != typeof(Building_TurretGun)) ApplyCe(t, type, row);
            else if (((Building_TurretGun)t).gun?.TryGetComp<CompChangeableProjectile>() is { } shell)
            {
                ThingDef? def = row.Loaded.Length == 0 ? null : DefDatabase<ThingDef>.GetNamedSilentFail(row.Loaded);
                if (row.Loaded.Length != 0 && def?.projectileWhenLoaded == null) return;
                Set(shell, typeof(CompChangeableProjectile), "loadedShell", def);
                shell.loadedCount = row.Magazine;
            }
        }
        catch (Exception e) { Log.WarningOnce($"[RimSphere] 炮塔显示更新失败：{e.GetBaseException().Message}", 512641); }
    }
}
