using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using Verse;

namespace RimSphere.Client.Compat;

/// <summary>
/// Prevents "Pause other settlements simulation" from listing the live co-op replica map
/// a second time under the "Special" bucket when its LiveReplicaMapParent has no player faction.
/// Pure runtime reflection — zero hard dependency on PauseOtherSettlementsSimulation.
/// </summary>
[HarmonyPatch]
internal static class PauseSettlementsCompat
{
    private static MethodBase? TargetMethod() =>
        AccessTools.TypeByName("PauseOtherSettlementsSimulation.MapGroupingSystem")
            ?.GetMethod("GetGroupedMaps", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);

    private static bool Prepare() => TargetMethod() != null;

    private static void Postfix(ref Dictionary<int, List<Map>> __result)
    {
        if (__result == null || __result.Count == 0) return;
        List<int>? emptyKeys = null;
        foreach (var (key, list) in __result)
        {
            if (list == null) continue;
            list.RemoveAll(m => m != null && ReplicaClientManager.IsReplicaMap(m));
            if (list.Count == 0)
            {
                emptyKeys ??= [];
                emptyKeys.Add(key);
            }
        }
        if (emptyKeys == null) return;
        foreach (int k in emptyKeys)
            __result.Remove(k);
    }
}
