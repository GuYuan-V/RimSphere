using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimSphere.Client.Control;

/// <summary>
/// Intercepts pawn Gizmos on replica maps (to project remote draft + Mod abilities)
/// and adds host-side per-pawn co-op lock button on local player colonists.
/// </summary>
[HarmonyPatch(typeof(Pawn), nameof(Pawn.GetGizmos))]
public static class Patch_PawnGizmosCoop
{
    internal sealed class HostLock : Command_Toggle { }

    [HarmonyPriority(Priority.Last)]
    public static void Postfix(Pawn __instance, ref IEnumerable<Gizmo> __result)
    {
        if (__instance == null) return;

        if (ReplicaClientManager.IsReplicaMap(__instance.Map))
        {
            __result = ReplicaClientManager.TryGetPuppetState(__instance, out var puppetState)
                ? RemoteControlClient.BuildGizmosForReplicaPuppet(__instance, puppetState)
                : Array.Empty<Gizmo>();
            return;
        }

        if (RimSphereRuntime.IsConnected &&
            __instance.Faction == Faction.OfPlayer &&
            __instance.IsColonist &&
            !ReplicaClientManager.IsReplicaMap(__instance.Map))
        {
            __result = AppendHostLockGizmo(__instance, __result);
        }
    }

    private static IEnumerable<Gizmo> AppendHostLockGizmo(Pawn pawn, IEnumerable<Gizmo> existing)
    {
        foreach (var g in existing) yield return g;

        bool locked = RemoteControlHost.IsPawnLockedToHost(pawn.thingIDNumber);
        yield return new HostLock
        {
            defaultLabel = locked ? "共管：已锁定" : "共管：允许操控",
            defaultDesc = "控制共管成员是否可以在实时镜像中指挥这个小人。",
            icon = TexCommand.ForbidOff,
            isActive = () => !locked,
            toggleAction = () => RemoteControlHost.TogglePawnHostLock(pawn)
        };
    }
}

// Capture the order before positioning mods split the selection into one menu query
// per pawn and consume the click. Synthetic GetOptions calls remain read-only.
[HarmonyPatch(typeof(Selector), nameof(Selector.SelectorOnGUI))]
internal static class Patch_ReplicaRightClick
{
    [HarmonyPriority(Priority.First)]
    [HarmonyBefore("net.pardeike.rimworld.mods.achtung")]
    private static bool Prefix(Selector __instance)
    {
        if (Event.current is not { rawType: EventType.MouseDown, button: 1 } ev ||
            !ReplicaClientManager.IsReplicaMap(Find.CurrentMap)) return true;

        // The targeter, designator or a window may already have consumed this
        // click. Positioning mods read rawType even after Event.Use().
        if (ev.type != EventType.MouseDown || Find.Targeter.IsTargeting ||
            Find.DesignatorManager.SelectedDesignator != null) return false;

        var selected = __instance.SelectedObjectsListForReading.OfType<Pawn>().ToList();
        if (selected.Count == 0) return true;
        RemoteControlClient.SendFloatMenuQuery(selected, Verse.UI.MouseMapPosition(), rightClick: true);
        ev.Use();
        return false;
    }
}

// A local positioning tool may also try to issue a job directly. Mirror pawns
// must not plan a second path. Only the host's native move is allowed to run.
[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob))]
internal static class Patch_ReplicaGotoJob
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(Pawn ___pawn, Job __0, ref bool __2)
    {
        if (__0?.def != JobDefOf.Goto) return true;
        if (ReplicaClientManager.IsReplicaMap(___pawn.Map)) return false;
        if (ReferenceEquals(RemoteControlHost.QueueGotoFor, ___pawn)) __2 = true;
        return true;
    }
}

[HarmonyPatch(typeof(FloatMenuMakerMap), nameof(FloatMenuMakerMap.GetOptions))]
public static class Patch_ReplicaFloatMenu
{
    public static bool Prefix(List<Pawn> selectedPawns, Vector3 clickPos, ref List<FloatMenuOption> __result, out FloatMenuContext? context)
    {
        context = null;
        if (!ReplicaClientManager.IsReplicaMap(Find.CurrentMap))
            return true;

        __result = new List<FloatMenuOption>();
        return false;
    }
}

/// <summary>
/// Intercepts single-cell and multi-cell Designator orders (Build, Plan, Mine, Deconstruct, Cut, Roof...)
/// across ALL concrete Designator subclasses (including Designator_Build overrides)
/// on the replica map and forwards them to the host for authoritative execution.
/// </summary>
[HarmonyPatch]
public static class Patch_ReplicaDesignateSingle
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        DesignatorTargetHelper.FindDeclaredDesignatorMethods(nameof(Designator.DesignateSingleCell), typeof(IntVec3));

    // Overrides name the same argument c, loc, etc. Bind by position across all mods.
    public static bool Prefix(Designator __instance, IntVec3 __0)
    {
        if (!ReplicaClientManager.IsReplicaMap(Find.CurrentMap))
            return true;

        return !RemoteControlClient.TryForwardDesignator(__instance, new[] { __0 });
    }
}

[HarmonyPatch]
public static class Patch_ReplicaDesignateMulti
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        DesignatorTargetHelper.FindDeclaredDesignatorMethods(nameof(Designator.DesignateMultiCell), typeof(IEnumerable<IntVec3>), includeBaseDesignator: true);

    public static bool Prefix(Designator __instance, IEnumerable<IntVec3> __0)
    {
        if (!ReplicaClientManager.IsReplicaMap(Find.CurrentMap))
            return true;

        return !RemoteControlClient.TryForwardDesignator(__instance, __0);
    }
}

// The game's menu ordering and adjacent-cell hit test read the local mouse,
// even if a different click point was passed into GetOptions.
[HarmonyPatch(typeof(Verse.UI), nameof(Verse.UI.MouseMapPosition))]
internal static class Patch_HostRemoteClick
{
    public static bool Prefix(ref Vector3 __result)
    {
        if (RemoteControlHost.MenuPosition is not { } pos) return true;
        __result = pos;
        return false;
    }
}

internal static class DesignatorTargetHelper
{
    public static IEnumerable<MethodBase> FindDeclaredDesignatorMethods(string methodName, Type paramType, bool includeBaseDesignator = false)
    {
        var seen = new HashSet<MethodBase>();
        if (includeBaseDesignator)
        {
            MethodInfo? baseMethod = AccessTools.DeclaredMethod(typeof(Designator), methodName, new[] { paramType });
            if (baseMethod != null && !baseMethod.IsAbstract && seen.Add(baseMethod))
                yield return baseMethod;
        }

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type?[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types;
            }
            catch
            {
                continue;
            }

            foreach (Type? t in types)
            {
                if (t == null || t.IsGenericTypeDefinition || !typeof(Designator).IsAssignableFrom(t) || t == typeof(Designator))
                    continue;

                MethodInfo? method;
                try
                {
                    method = t.GetMethod(
                        methodName,
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                        null,
                        new[] { paramType },
                        null);
                }
                catch
                {
                    continue;
                }

                if (method != null && !method.IsAbstract && !method.ContainsGenericParameters &&
                    method.ReturnType == typeof(void) && method.GetParameters()[0].ParameterType == paramType && seen.Add(method))
                    yield return method;
            }
        }
    }
}
