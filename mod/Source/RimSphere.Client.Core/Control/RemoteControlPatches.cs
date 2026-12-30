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
            !ReplicaClientManager.IsReplicaMap(__instance.Map) &&
            !Transfer.PawnTransferService.TryGetGuestOwner(__instance.thingIDNumber, out _))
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
            defaultLabel = locked ? RimText.Get("共管：已锁定") : RimText.Get("共管：允许操控"),
            defaultDesc = RimText.Get("控制共管成员是否可以在实时镜像中指挥这个小人。"),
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
        if (__0?.def == null) return true;
        if (ReplicaClientManager.IsReplicaMap(___pawn.Map))
        {
            // Forward drag-and-drop Equip/Wear jobs (e.g. Dubs Mint Menus gear panel) to host.
            if ((__0.def == JobDefOf.Equip || __0.def == JobDefOf.Wear) &&
                __0.targetA.Thing is { } item &&
                ReplicaClientManager.TryGetRemoteId(___pawn, out int pawnId) &&
                ReplicaClientManager.TryGetRemoteId(item, out int itemId))
            {
                if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(___pawn.Map))
                    return false;
                RimSphereRuntime.Transport.Send(new Protocol.RemoteCommandPacket
                {
                    RequestId = Guid.NewGuid().ToString("N")[..10],
                    SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                    Kind = Protocol.RemoteCommandKind.FloatMenuInvoke,
                    DefName = __0.def == JobDefOf.Equip ? "DirectEquip" : "DirectWear",
                    PawnIds = [pawnId],
                    ClickedThingIds = [itemId],
                    ClickX = item.Position.x + 0.5f,
                    ClickZ = item.Position.z + 0.5f,
                    Label = item.LabelShortCap
                });
                return false;
            }
            if (__0.def == JobDefOf.Goto) return false;
            return true;
        }
        if (__0.def == JobDefOf.Goto && ReferenceEquals(RemoteControlHost.QueueGotoFor, ___pawn)) __2 = true;
        return true;
    }
}

[HarmonyPatch(typeof(FloatMenuMakerMap), nameof(FloatMenuMakerMap.GetOptions))]
public static class Patch_ReplicaFloatMenu
{
    [HarmonyPriority(Priority.Last)]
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

// A delayed order for a blueprint may only follow the exact frame the game
// created from it. Rebuilding the same wall in the same cell is a new project.
[HarmonyPatch(typeof(Blueprint), nameof(Blueprint.TryReplaceWithSolidThing))]
internal static class ConstructionTransition
{
    private sealed record Source(int Id);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Frame, Source> From = new();

    private static void Postfix(Blueprint __instance, Thing __1, bool __result)
    {
        if (__result && __1 is Frame frame && frame.Spawned && !ReplicaClientManager.IsReplicaMap(frame.Map))
            From.AddOrUpdate(frame, new(__instance.thingIDNumber));
    }

    internal static bool Matches(Frame frame, int id) =>
        From.TryGetValue(frame, out var blueprint) && blueprint.Id == id;
}

// A selected blueprint's Cancel gizmo calls DesignateThing directly. Never let
// the local reverse designator destroy a mirror without notifying the owner.
[HarmonyPatch(typeof(Designator_Cancel), nameof(Designator_Cancel.DesignateThing))]
internal static class ReplicaCancelSelection
{
    internal static bool Prefix(Thing __0)
    {
        if (__0?.Map is not { } map || !ReplicaClientManager.IsReplicaMap(map)) return true;
        if (__0 is Pawn animal && WildlifeOrders.Cancel(animal)) return false;
        if (!RimSphereRuntime.IsConnected || map != Find.CurrentMap || !ReplicaClientManager.CurrentReplica(map))
            return false;
        if (!ReplicaClientManager.TryGetRemoteId(__0, out int id))
        {
            Messages.Message(RimText.Get("目标尚未同步，请稍后重试。"), MessageTypeDefOf.RejectInput, false);
            return false;
        }
        RimSphereRuntime.Transport.Send(new Protocol.RemoteCommandPacket
        {
            RequestId = Guid.NewGuid().ToString("N")[..10],
            SettlementKey = ReplicaClientManager.ActiveSettlementKey,
            Kind = Protocol.RemoteCommandKind.DesignateOrder,
            DefName = "CancelThing", ClickedThingIds = [id],
            PackedCells = [Protocol.RemoteCommandPacket.PackCell(__0.Position.x, __0.Position.z)]
        });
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
                {
                    try { _ = method.GetMethodBody(); }
                    catch { continue; }
                    yield return method;
                }
            }
        }
    }
}
