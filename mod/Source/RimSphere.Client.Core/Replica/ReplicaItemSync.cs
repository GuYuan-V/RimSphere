using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static class ReplicaItemSync
{
    private sealed class Cursor { public int NextId = 1; }
    private static readonly ConditionalWeakTable<Map, Cursor> Cursors = new();
    private static long _revision;
    private static long _lastApplied;
    private static ReplicaItems? _initial;
    private static bool _built;
    private static readonly Dictionary<int, bool> PendingForbid = new();
    private static Map? _commandMap;
    private static string _commandSettlement = string.Empty;

    public static byte WithQuality(Thing thing, byte flags)
    {
        if ((thing.def.category == ThingCategory.Item || thing is Building { Faction: { IsPlayer: true } }) &&
            thing.TryGetComp<CompQuality>() is { } comp)
            return ReplicaItems.WithQuality(flags, (int)comp.Quality);
        return flags;
    }

    public static bool ApplyQuality(Thing thing, byte flags)
    {
        int quality = ReplicaItems.Quality(flags);
        if (quality is < 0 or > 6 || (thing.def.category != ThingCategory.Item && thing is not Building) ||
            thing.TryGetComp<CompQuality>() is not { } comp || (int)comp.Quality == quality) return false;
        comp.SetQuality((QualityCategory)quality, null);
        return true;
    }

    internal static bool Eligible(Thing thing) => thing.def.category == ThingCategory.Item &&
        thing.def.EverHaulable && thing is not (Corpse or MinifiedThing or UnfinishedThing or Skyfaller);

    // Special items have separate spawn rules, but the host has a real Thing for
    // every ground stack, including corpses, minified buildings and unfinished work.
    internal static bool CanForbid(Map map, Thing item) => item.Spawned && item.Map == map &&
        item.def.category == ThingCategory.Item && item.def.EverHaulable && item is not Skyfaller &&
        !item.Position.Fogged(map) && item.TryGetComp<CompForbiddable>() != null;

    public static bool TrySpawnExact(Map map, Thing thing, IntVec3 cell, byte rotation)
    {
        if (!ReplicaClientManager.IsReplicaMap(map) || !Eligible(thing) || thing.Spawned || thing.Destroyed ||
            thing.holdingOwner != null || thing.def.size.x != 1 || thing.def.size.z != 1 ||
            !cell.InBounds(map)) return false;
        // GenSpawn may relocate or merge the previous item when the shelf below it has
        // not been built yet. A frozen map must preserve all host stacks on this cell.
        thing.Rotation = new Rot4(rotation);
        thing.Position = cell;
        try { thing.SpawnSetup(map, respawningAfterLoad: true); }
        catch (Exception ex) when (thing.Spawned && thing.Map == map)
        {
            Log.WarningOnce($"[RimSphere] 镜像物品已生成，组件回调异常：{ex.Message}", 507750);
        }
        return true;
    }

    // Sample the game's haulable index, never the map-wide building/plant list.
    // Initial snapshots for a new viewer must not reset the other viewers' rotation.
    public static ReplicaItems Capture(Map map, bool initial)
    {
        var cursor = Cursors.GetValue(map, static _ => new Cursor());
        int first = initial ? 1 : cursor.NextId;
        var sorted = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver)
            .Where(t => t.thingIDNumber >= first && t.Spawned && t.Map == map && Eligible(t))
            .OrderBy(t => t.thingIDNumber);
        var page = ReplicaItems.Pack(Interlocked.Increment(ref _revision), first, sorted.Select(CaptureItem));
        if (!initial) cursor.NextId = page.NextId;
        return page;
    }

    private static ReplicaItems.Row CaptureItem(Thing thing)
    {
        byte flags = (byte)(ReplicaForbidState.Read(thing) ? 1 : 0);
        if (thing.Faction == Faction.OfPlayer) flags |= 8;
        return new(thing.thingIDNumber, thing.def.defName, thing.Stuff?.defName ?? string.Empty,
            (ushort)thing.Position.x, (ushort)thing.Position.z, thing.Rotation.AsByte, thing.stackCount,
            thing.def.useHitPoints ? thing.HitPoints : -1, WithQuality(thing, flags));
    }

    public static void Apply(Map map, ReplicaItems? value)
    {
        if (value == null || !ReplicaClientManager.IsReplicaMap(map)) return;
        if (ReplicaClientManager.QueueItemPage(map, value)) return;
        if (!_built) _initial = value;
        else Reconcile(map, value);
    }

    public static void OnBuilt(Map map)
    {
        _built = true;
        var initial = _initial;
        _initial = null;
        if (initial != null) Reconcile(map, initial);
    }

    internal static void Reconcile(Map map, ReplicaItems page)
    {
        if (map.Disposed || !ReplicaClientManager.IsReplicaMap(map) ||
            map != ReplicaClientManager.ActiveMap) return;
        // Never interpret a malformed or mismatched page as a set of deletions.
        if (!page.TryTake(_lastApplied, map.Size.x, map.Size.z, out var rows)) return;
        _lastApplied = page.Revision;
        ReplicaClientManager.ReconcileGroundItems(map, page, rows);
    }

    internal static bool CanEdit(Map map, string settlement) => RimSphereRuntime.IsConnected &&
        (ReplicaClientManager.CurrentPermissions & ColonyPermissionFlags.ManageLogistics) != 0 &&
        map == ReplicaClientManager.ActiveMap && map == Find.CurrentMap && !map.Disposed &&
        map.Parent is LiveReplicaMapParent parent && !string.IsNullOrEmpty(settlement) &&
        parent.SettlementKey == settlement && ReplicaClientManager.ActiveSettlementKey == settlement;

    internal static void QueueForbid(Map map, string settlement, Thing item, bool forbidden)
    {
        if (CanForbid(map, item) && ReplicaClientManager.TryGetRemoteId(item, out int id))
            QueueForbid(map, settlement, id, forbidden);
    }

    internal static void QueueForbid(Map map, string settlement, int remoteId, bool forbidden)
    {
        if (remoteId <= 0 || !CanEdit(map, settlement)) return;
        if (_commandMap != map || _commandSettlement != settlement) PendingForbid.Clear();
        _commandMap = map;
        _commandSettlement = settlement;
        PendingForbid[remoteId] = forbidden;
    }

    internal static bool TryForwardDesignator(Designator designator, IEnumerable<IntVec3> cells)
    {
        if (!ForbidTools.TryTarget(designator, out bool forbidden)) return false;
        var map = Find.CurrentMap;
        string key = ReplicaClientManager.ActiveSettlementKey;
        if (map == null || !CanEdit(map, key)) return true;
        foreach (var cell in cells)
        {
            if (!cell.InBounds(map) || cell.Fogged(map)) continue;
            foreach (var item in map.thingGrid.ThingsListAtFast(cell))
                if (item.def.category == ThingCategory.Item && designator.CanDesignateThing(item).Accepted)
                    QueueForbid(map, key, item, forbidden);
            ReplicaCargoSync.QueueCellForbid(map, cell, forbidden);
        }
        return true;
    }

    public static void FlushForbid()
    {
        if (PendingForbid.Count == 0) return;
        try
        {
            if (_commandMap == null || !CanEdit(_commandMap, _commandSettlement)) return;
            foreach (var group in PendingForbid.GroupBy(pair => pair.Value))
            {
                var ids = new List<int>();
                foreach (var (id, _) in group)
                    if (ReplicaClientManager.TryResolveRemoteThing(id, out var item)
                            ? CanForbid(_commandMap, item)
                            : ReplicaCargoSync.CanForbidLoose(_commandMap, id))
                        ids.Add(id);
                foreach (int[] chunk in ids.Chunk(ReplicaItems.MaxRows))
                    RimSphereRuntime.Transport.Send(new RemoteCommandPacket
                    {
                        RequestId = Guid.NewGuid().ToString("N")[..10],
                        SettlementKey = _commandSettlement, Kind = RemoteCommandKind.ToggleForbid,
                        ClickedThingIds = chunk.ToList(), BoolFlag = group.Key
                    });
            }
        }
        finally { ClearCommands(); }
    }

    private static void ClearCommands()
    {
        PendingForbid.Clear();
        _commandMap = null;
        _commandSettlement = string.Empty;
    }

    public static void Clear()
    {
        ClearCommands();
        _built = false;
        _initial = null;
        _lastApplied = 0;
    }

    // Right-click "allow all" and reverse-designation actions call DesignateThing
    // directly, bypassing the single- and multi-cell designator hooks.
    [HarmonyPatch]
    private static class ForbidTools
    {
        internal static readonly Assembly? AllowTool = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name == "AllowTool");
        private static readonly Type? Allow = AllowTool?.GetType("AllowTool.Designator_Allow");
        private static readonly Type? Forbid = AllowTool?.GetType("AllowTool.Designator_Forbid");

        internal static bool TryTarget(Designator tool, out bool forbidden)
        {
            forbidden = tool is Designator_Forbid || tool.GetType() == Forbid;
            return forbidden || tool is Designator_Unforbid || tool.GetType() == Allow;
        }

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in new[] { typeof(Designator_Forbid), typeof(Designator_Unforbid), Allow, Forbid })
            {
                if (type == null || !typeof(Designator).IsAssignableFrom(type)) continue;
                if (type.GetMethod(nameof(Designator.DesignateThing), BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.DeclaredOnly, null, [typeof(Thing)], null) is { IsAbstract: false } method)
                    yield return method;
            }
        }

        private static bool Prefix(Designator __instance, Thing __0)
        {
            if (__0?.Map is not { } map || !ReplicaClientManager.IsReplicaMap(map)) return true;
            if (TryTarget(__instance, out bool forbidden))
                QueueForbid(map, ReplicaClientManager.ActiveSettlementKey, __0, forbidden);
            return false;
        }
    }

    // Allow Tool's dedicated "allow all" writes CompForbiddable directly. Only
    // forward ground items, respecting fog and its Shift option for rotten bodies.
    [HarmonyPatch]
    private static class AllowToolAll
    {
        private static MethodBase? TargetMethod() => ForbidTools.AllowTool?.GetType("AllowTool.Designator_AllowAll")?
            .GetMethod("AllowAllTheThings", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null, Type.EmptyTypes, null);
        private static bool Prepare() => TargetMethod() is MethodInfo { IsAbstract: false } m &&
            m.ReturnType == typeof(void) && typeof(Designator).IsAssignableFrom(m.DeclaringType);

        private static bool Prefix()
        {
            if (Find.CurrentMap is not { } map || !ReplicaClientManager.IsReplicaMap(map)) return true;
            string key = ReplicaClientManager.ActiveSettlementKey;
            if (!CanEdit(map, key)) return false;
            bool includeRotten = Selector.ShiftIsHeld;
            foreach (var item in map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver))
            {
                if (item.TryGetComp<CompForbiddable>()?.Forbidden != true) continue;
                if (!includeRotten && item is Corpse body && body.GetRotStage() != RotStage.Fresh) continue;
                QueueForbid(map, key, item, false);
            }
            ReplicaCargoSync.QueueAllowAll(map, includeRotten);
            return false;
        }
    }
}

// The game picks the shared target for mixed selections using Command_Toggle.isActive
// and InheritInteractionsFrom. Keep that logic, icon and hotkey intact. Only replace the
// button action, never the Forbidden setter used by host updates or ordinary singleplayer.
[HarmonyPatch(typeof(CompForbiddable), nameof(CompForbiddable.CompGetGizmosExtra))]
internal static class Patch_ReplicaForbidItem
{
    private static void Postfix(CompForbiddable __instance, ref IEnumerable<Gizmo> __result)
    {
        if (__instance.parent?.Map is not { } map || !ReplicaClientManager.IsReplicaMap(map) ||
            __instance.parent.def.category != ThingCategory.Item) return;
        __result = Project(__result, __instance, map, ReplicaClientManager.ActiveSettlementKey);
    }

    private static IEnumerable<Gizmo> Project(IEnumerable<Gizmo> source, CompForbiddable comp, Map map, string settlement)
    {
        foreach (var gizmo in source)
        {
            if (gizmo is Command_Toggle toggle && toggle.hotKey == KeyBindingDefOf.Command_ItemForbid)
            {
                if (!ReplicaItemSync.CanEdit(map, settlement) || !ReplicaItemSync.CanForbid(map, comp.parent) ||
                    !ReplicaClientManager.TryGetRemoteId(comp.parent, out _))
                    toggle.Disable("当前没有更改该物品搬运许可的权限。");
                toggle.toggleAction = () => ReplicaItemSync.QueueForbid(map, settlement, comp.parent, !comp.Forbidden);
            }
            yield return gizmo;
        }
    }
}

public static partial class ReplicaClientManager
{
    // Queue after the spawn/despawn events from the same frame, including during catch-up.
    internal static bool QueueItemPage(Map map, ReplicaItems page)
    {
        if (!_buildingThings) return false;
        ProgressiveBuildQueue.Enqueue(() => ReplicaItemSync.Reconcile(map, page));
        return true;
    }

    internal static void ReconcileGroundItems(Map map, ReplicaItems page, ReplicaItems.Row[] rows)
    {
        var present = new HashSet<int>(rows.Length);
        foreach (var row in rows) present.Add(row.Id);
        List<(int Id, Thing Item)>? stale = null;
        foreach (var item in map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver))
        {
            if (!ReplicaItemSync.Eligible(item) || !item.Spawned || item.Map != map ||
                !TryGetRemoteId(item, out int id) || !page.Covers(id) || present.Contains(id) ||
                !RemoteIdToLocal.TryGetValue(id, out var mapped) || !ReferenceEquals(mapped, item)) continue;
            (stale ??= new()).Add((id, item));
        }
        if (stale != null)
        {
            foreach (var (id, item) in stale)
            {
                try
                {
                    if (item.Spawned && item.Map == map) item.Destroy(DestroyMode.Vanish);
                    RemoteIdToLocal.Remove(id);
                    LocalToRemoteId.Remove(item);
                }
                catch (Exception ex) { Log.WarningOnce($"[RimSphere] 移除过期物品失败：{ex.Message}", 507751); }
            }
        }
        foreach (var row in rows)
        {
            try { ReconcileItem(map, row); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 核对物品 {row.Def} 失败：{ex.Message}", 507752); }
        }
    }

    private static void ReconcileItem(Map map, ReplicaItems.Row row)
    {
        var cell = new IntVec3(row.X, 0, row.Z);
        RemoteIdToLocal.TryGetValue(row.Id, out var item);
        if (item != null && (!ReplicaItemSync.Eligible(item) || item.holdingOwner != null ||
            (item.Spawned && item.Map != map))) return;
        if (item == null || !item.Spawned || item.def.defName != row.Def ||
            (item.Stuff?.defName ?? string.Empty) != row.Stuff)
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail(row.Def);
            if (def == null || def.category != ThingCategory.Item || !def.EverHaulable ||
                IsUnsafeBareSpawnDef(def) || typeof(Skyfaller).IsAssignableFrom(def.thingClass)) return;
            if (def.MadeFromStuff && row.Stuff.Length > 0 &&
                DefDatabase<ThingDef>.GetNamedSilentFail(row.Stuff)?.IsStuff != true) return;
            SpawnReplicaThingInternal(map, row.Id, def, row.Stuff, cell, row.Rotation, row.Count,
                row.HitPoints, row.Flags, (byte)((row.Flags & 8) != 0 ? 1 : 0), string.Empty);
            if (!RemoteIdToLocal.TryGetValue(row.Id, out item) || !item.Spawned || item.Map != map) return;
        }
        if (item.Position != cell) item.Position = cell;
        if (item.Rotation.AsByte != row.Rotation) item.Rotation = new Rot4(row.Rotation);
        bool dirty = ReplicaItemSync.ApplyQuality(item, row.Flags);
        if (item.stackCount != row.Count)
        {
            item.stackCount = row.Count;
            dirty = true;
        }
        if (row.HitPoints >= 0 && item.def.useHitPoints && item.HitPoints != row.HitPoints)
        {
            item.HitPoints = row.HitPoints;
            dirty = true;
        }
        bool forbidden = (row.Flags & 1) != 0;
        ReplicaForbidState.Apply(item, forbidden);
        if (dirty) item.DirtyMapMesh(map);
    }
}
