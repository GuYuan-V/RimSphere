using HarmonyLib;
using RimSphere.Client.Control;
using RimWorld;
using Verse;
using static RimSphere.Protocol.ReplicaCargo;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaCargoSync
{
    private static readonly Dictionary<int, MinifiedThing> Packed = new();

    private static void SyncPacked(Map map)
    {
        if (!ReplicaClientManager.CurrentReplica(map)) return;
        foreach (var (id, thing) in Packed.ToArray())
        {
            if (thing.Map == map && Rows.TryGetValue(id, out var row) && row.Type == Kind.Packed &&
                row.DefName == thing.def.defName && row.IconDef == thing.InnerThing?.def.defName &&
                row.Native?.StuffDef == (thing.InnerThing?.Stuff?.defName ?? "") &&
                !new IntVec3(row.X, 0, row.Z).Fogged(map)) continue;
            Packed.Remove(id);
            ReplicaClientManager.UnbindPacked(id, thing);
            if (thing.Map == map) thing.DeSpawn();
        }
        foreach (var row in Rows.Values)
        {
            if (row.Type != Kind.Packed || row.Native == null) continue;
            var cell = new IntVec3(row.X, 0, row.Z);
            if (!cell.InBounds(map) || cell.Fogged(map)) continue;
            try
            {
                if (!Packed.TryGetValue(row.Id, out var item))
                {
                    if (ReplicaClientManager.TryResolveRemoteThing(row.Id, out _)) continue;
                    item = CreatePacked(map, cell, row);
                    if (item == null) continue;
                    Packed.Add(row.Id, item);
                    ReplicaClientManager.BindPacked(row.Id, item);
                }
                if (item.Position != cell) item.Position = cell;
                ApplyPacked(item, row);
                ReplicaForbidState.Apply(item, row.Forbidden);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 无法还原已打包物品，保留备用显示：{ex.Message}", 508108);
            }
        }
    }

    private static MinifiedThing? CreatePacked(Map map, IntVec3 cell, Row row)
    {
        var outer = DefDatabase<ThingDef>.GetNamedSilentFail(row.DefName);
        var inner = DefDatabase<ThingDef>.GetNamedSilentFail(row.IconDef);
        if (outer?.category != ThingCategory.Item || !typeof(MinifiedThing).IsAssignableFrom(outer.thingClass) ||
            inner?.category != ThingCategory.Building || inner.minifiedDef != outer ||
            !typeof(Building).IsAssignableFrom(inner.thingClass)) return null;
        var stuff = inner.MadeFromStuff ? DefDatabase<ThingDef>.GetNamedSilentFail(row.Native!.StuffDef) : null;
        if (inner.MadeFromStuff && (stuff?.IsStuff != true || !stuff.stuffProps.CanMake(inner))) return null;
        var packed = (MinifiedThing)ThingMaker.MakeThing(outer);
        // Never spawn the actual building, register a storage group, or put the
        // unwrapped item in the remote ID table. Only the outer stack is real.
        packed.InnerThing = ThingMaker.MakeThing(inner, stuff);
        if (packed.InnerThing?.def != inner) return null;
        ApplyPacked(packed, row);
        packed.Position = cell;
        try
        {
            packed.SpawnSetup(map, respawningAfterLoad: true);
            return packed.Map == map ? packed : null;
        }
        catch
        {
            if (packed.Map == map) packed.DeSpawn();
            throw;
        }
    }

    private static void ApplyPacked(MinifiedThing item, Row row)
    {
        var subject = item.InnerThing;
        item.stackCount = row.Count;
        if (row.HitPoints > 0 && subject.def.useHitPoints && subject.HitPoints != row.HitPoints)
            subject.HitPoints = row.HitPoints;
        if (row.Native is { Quality: <= 6 } data && subject.TryGetComp<CompQuality>() is { } quality &&
            (byte)quality.Quality != data.Quality)
            quality.SetQuality((QualityCategory)data.Quality, null);
    }

    // GetGizmos also contains uninstallation/installation actions, dev commands
    // and even actions belonging to the dead pawn. Keep only the normal forbid
    // toggle, whose callback is already routed by Patch_ReplicaForbidItem.
    [HarmonyPatch]
    private static class SafeCargoCommands
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(Corpse), nameof(Thing.GetGizmos));
            yield return AccessTools.DeclaredMethod(typeof(MinifiedThing), nameof(Thing.GetGizmos));
        }

        private static bool Prefix(Thing __instance, ref IEnumerable<Gizmo> __result)
        {
            if (!ReplicaClientManager.IsReplicaMap(__instance.Map)) return true;
            __result = __instance.TryGetComp<CompForbiddable>()?.CompGetGizmosExtra()
                .OfType<Command_Toggle>().Where(g => g.hotKey == KeyBindingDefOf.Command_ItemForbid)
                ?? Enumerable.Empty<Gizmo>();
            return false;
        }
    }

    // A reverse designation on a selected item goes directly to DesignateThing,
    // bypassing the normal map-cell patches. Do not mutate the isolated map.
    [HarmonyPatch]
    private static class ReverseCargoDesignation
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods() =>
            DesignatorTargetHelper.FindDeclaredDesignatorMethods(nameof(Designator.DesignateThing),
                typeof(Thing), includeBaseDesignator: true);

        private static bool Prefix(Designator __instance, Thing __0)
        {
            if (__0 is not (Corpse or MinifiedThing) || __0.Map is not { } map ||
                !ReplicaClientManager.IsReplicaMap(map)) return true;
            // These have exact-ID forwarding in ReplicaItemSync.ForbidTools.
            if (__instance is Designator_Forbid or Designator_Unforbid ||
                __instance.GetType().FullName is "AllowTool.Designator_Allow" or "AllowTool.Designator_Forbid")
                return true;
            if (map == Find.CurrentMap && ReplicaClientManager.CurrentReplica(map))
                RemoteControlClient.TryForwardDesignator(__instance, [__0.Position]);
            return false;
        }
    }
}

public static partial class ReplicaClientManager
{
    internal static void BindPacked(int id, MinifiedThing item) => RegisterReplicaThing(id, item);
    internal static void UnbindPacked(int id, MinifiedThing item)
    {
        if (ReferenceEquals(RemoteIdToLocal.GetValueOrDefault(id), item)) RemoteIdToLocal.Remove(id);
        LocalToRemoteId.Remove(item);
    }
}
