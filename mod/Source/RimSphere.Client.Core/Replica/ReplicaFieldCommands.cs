using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static class ReplicaFieldCommands
{
    // Restoration writes must not send another command to the host.
    private static bool Remote(Building b) => !ReplicaFieldSync.Restoring && b.Spawned &&
        ReplicaClientManager.IsReplicaMap(b.Map) && ReplicaClientManager.TryGetRemoteId(b, out _);

    [HarmonyPatch(typeof(Building_PlantGrower), nameof(Building_PlantGrower.SetPlantDefToGrow))]
    private static class PlantChoice
    {
        public static bool Prefix(Building_PlantGrower __instance, ThingDef __0)
        {
            if (!Remote(__instance)) return true;
            if (__0?.plant != null && __instance.GetPlantDefToGrow() != __0)
                ReplicaBuildingCommand.Send(__instance, "Crop", 0, __0.defName, __instance.GetPlantDefToGrow()?.defName ?? "");
            return false;
        }
    }

    [HarmonyPatch(typeof(CompTempControl), "InterfaceChangeTargetTemperature")]
    private static class AdjustTemperature
    {
        public static bool Prefix(CompTempControl __instance, float __0)
        {
            if (__instance.parent is not Building b || !Remote(b)) return true;
            int step = (int)MathF.Round(__0 * 1000f);
            if (step is >= -11000 and <= 11000 && step != 0)
                ReplicaBuildingCommand.Send(b, "Temperature", step);
            return false;
        }
    }

    [HarmonyPatch(typeof(CompTempControl), nameof(CompTempControl.CompGetGizmosExtra))]
    private static class ResetTemperature
    {
        public static void Postfix(CompTempControl __instance, ref IEnumerable<Gizmo> __result)
        {
            if (__instance.parent is Building b && Remote(b)) __result = Commands(__result, b, null);
        }
    }

    [HarmonyPatch(typeof(CompFlickable), nameof(CompFlickable.CompGetGizmosExtra))]
    private static class TogglePower
    {
        public static void Postfix(CompFlickable __instance, ref IEnumerable<Gizmo> __result)
        {
            if (__instance.parent is Building b && Remote(b)) __result = Commands(__result, b, __instance);
        }
    }

    // Keep the native command layout when forwarding building controls.
    private static IEnumerable<Gizmo> Commands(IEnumerable<Gizmo> source, Building b, CompFlickable? flick)
    {
        foreach (var item in source)
        {
            if (flick != null && item is Command_Toggle toggle && toggle.hotKey == KeyBindingDefOf.Command_TogglePower)
                toggle.toggleAction = () => ReplicaBuildingCommand.Send(b, "Flick", ReplicaFieldSync.Wanted(flick) ? 0 : 1);
            if (flick == null && item is Command_Action reset && reset.hotKey == KeyBindingDefOf.Misc1)
                reset.action = () => ReplicaBuildingCommand.Send(b, "Temperature", 0);
            yield return item;
        }
    }

    [HarmonyPatch]
    private static class SinglePlant
    {
        public static IEnumerable<System.Reflection.MethodBase> TargetMethods() =>
            new[] { typeof(Designator_Plants), typeof(Designator_PlantsHarvestWood), typeof(Designator_PlantsCut),
                    typeof(Designator_PlantsHarvest) }
                .Select(t => AccessTools.DeclaredMethod(t, nameof(Designator.DesignateThing), [typeof(Thing)]))
                .Where(m => m != null && !m.IsAbstract);

        public static bool Prefix(Designator_Plants __instance, Thing __0)
        {
            if (__0?.Map == null || !ReplicaClientManager.IsReplicaMap(__0.Map)) return true;
            if (__0 is Plant) RemoteControlClient.TryForwardDesignator(__instance, [__0.Position]);
            return false;
        }
    }
}
