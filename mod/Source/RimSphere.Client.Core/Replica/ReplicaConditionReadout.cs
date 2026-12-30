using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimSphere.Client.Replica;

// ReplicaEnvironmentSync already flattens the host's world and map conditions
// into the mirror. Do not append this guest's world again when measuring or
// drawing the sidebar. Leave Parent untouched for simulation and other maps.
[HarmonyPatch]
internal static class Patch_ReplicaConditionReadout
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(GameConditionManager), nameof(GameConditionManager.TotalHeightAt));
        yield return AccessTools.Method(typeof(GameConditionManager), nameof(GameConditionManager.DoConditionsUI));
    }

    private static GameConditionManager? DisplayParent(GameConditionManager manager)
    {
        var map = manager.ownerMap;
        if (map != null && map == Find.CurrentMap && ReplicaClientManager.CurrentReplica(map) &&
            !WorldRendererUtility.WorldSelected)
            return null;
        return manager.Parent;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var parent = AccessTools.PropertyGetter(typeof(GameConditionManager), nameof(GameConditionManager.Parent));
        var read = AccessTools.Method(typeof(Patch_ReplicaConditionReadout), nameof(DisplayParent));
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(parent))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = read;
            }
            yield return instruction;
        }
    }
}
