using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

// PawnUIOverlay asks this question before drawing the native icon. A replica
// lacks the host's trader lord, caravan goods and creepjoiner entry state.
// Mirror only the answer. Local trade eligibility and jobs must remain untouched.
[HarmonyPatch(typeof(Pawn), nameof(Pawn.ShouldShowQuestionMark))]
internal static class ReplicaQuestionMark
{
    internal static bool Capture(Pawn pawn)
    {
        try
        {
            return pawn.Spawned && !pawn.Dead && pawn.ShouldShowQuestionMark() &&
                !pawn.Position.Fogged(pawn.Map) && !pawn.IsHiddenFromPlayer();
        }
        catch (Exception ex)
        {
            // A modded trader may be between initialization and joining a lord.
            // Never interrupt the map sample for a transient overlay failure.
            Log.WarningOnce($"[RimSphere] 暂无法读取商人或访客标记 {pawn.def.defName} {ex.GetType().Name}", 792144);
            return false;
        }
    }

    private static bool Prefix(Pawn __instance, ref bool __result)
    {
        if (!ReplicaClientManager.IsReplicaMap(__instance.Map)) return true;
        __result = ReplicaClientManager.CurrentReplica(__instance.Map) &&
            ReplicaClientManager.TryGetPuppetState(__instance, out var state) &&
            (state.Flags & CompactPawnDelta.QuestionMark) != 0 &&
            __instance.Spawned && !__instance.Dead && !__instance.Position.Fogged(__instance.Map) &&
            !__instance.IsHiddenFromPlayer();
        return false;
    }
}
