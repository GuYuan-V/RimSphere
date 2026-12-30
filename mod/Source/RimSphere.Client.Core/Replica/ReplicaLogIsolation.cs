using HarmonyLib;
using Verse;

namespace RimSphere.Client.Replica;

// Log entries outlive the viewed map. Saving one of its temporary pawns as a
// participant leaves an unresolved Thing reference when the owner reloads home.
// Test the participants, not the camera: the home simulation may still be running.
internal static class ReplicaLogIsolation
{
    private static bool Keep(LogEntry entry)
    {
        if (entry == null || ReplicaClientManager.ActiveParent == null && !ReplicaWorldIsolation.HasVisited) return true;
        try
        {
            foreach (var thing in entry.GetConcerns())
            {
                if (thing == null) continue;
                if (thing is Pawn copy && ReplicaWorldIsolation.Projected(copy) ||
                    ReplicaClientManager.IsReplicaMap(thing.MapHeld) ||
                    ReplicaClientManager.TryGetRemoteId(thing, out _) ||
                    thing is Pawn pawn && ReplicaClientManager.TryGetPuppetState(pawn, out _))
                    return false;
            }
        }
        catch (Exception ex)
        {
            // A third-party log type may not implement GetConcerns. Preserve it.
            Log.WarningOnce($"[RimSphere] 无法检查 {entry.GetType().Name} 日志来源，已保留。{ex.GetType().Name}", 7236631);
        }
        return true;
    }

    [HarmonyPatch(typeof(PlayLog), nameof(PlayLog.Add), new[] { typeof(LogEntry) })]
    private static class PlayEntry
    {
        private static bool Prefix(LogEntry __0) => Keep(__0);
    }

    [HarmonyPatch(typeof(BattleLog), nameof(BattleLog.Add), new[] { typeof(LogEntry) })]
    private static class BattleEntry
    {
        private static bool Prefix(LogEntry __0) => Keep(__0);
    }
}
