using HarmonyLib;
using RimSphere.Client.Combat;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// The viewer's temporary planet can have no pirates, or entirely different faction
/// relations. Project the host's pawn-specific hostility without changing diplomacy.
/// </summary>
internal static class ReplicaHostility
{
    public static byte SpawnFlags(byte factionTag, Pawn pawn)
    {
        // Thing.SpawnSetup runs before all of Pawn.SpawnSetup. An incomplete mod pawn
        // must not interrupt the host spawn. Its first full delta supplies the final bit.
        bool hostile = factionTag == 3;
        if (pawn.mindState != null && pawn.kindDef != null)
        {
            try
            {
                hostile = pawn.HostileTo(Faction.OfPlayer);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 生成阶段读取人物敌对状态失败，暂用派系关系：{ex.Message}", 168647143);
            }
        }
        return ReplicaHostilityFlags.PackSpawn(factionTag, hostile);
    }

    private static bool IsAttackerView =>
        WarClientManager.ActiveBattle is { } battle &&
        string.Equals(battle.TargetSettlementKey, ReplicaClientManager.ActiveSettlementKey, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(battle.AttackerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);

    public static Faction? FactionFor(byte spawnFlags)
    {
        // Only the colony needs a local player faction. Don't enroll raiders into an
        // unrelated local faction that could later remain hostile after capture.
        return ReplicaHostilityFlags.FactionTag(spawnFlags) switch
        {
            1 => Faction.OfPlayer,
            3 when IsAttackerView => Find.FactionManager?.FirstFactionOfDef(FactionDefOf.Pirate),
            _ => null
        };
    }

    public static bool TryGet(Thing? thing, out bool hostile)
    {
        hostile = false;
        if (ReplicaClientManager.ActiveParent == null || thing is not Pawn pawn ||
            !ReplicaClientManager.TryGetPuppetState(pawn, out var state) || !pawn.Spawned ||
            !ReferenceEquals(pawn.Map?.Parent, ReplicaClientManager.ActiveParent) || IsAttackerView)
            return false;

        hostile = ReplicaHostilityFlags.IsHostile(state.Flags);
        return true;
    }
}

// 1.7 picks name colors from faction relations directly, bypassing Thing.HostileTo.
[HarmonyPatch(typeof(PawnNameColorUtility), nameof(PawnNameColorUtility.PawnNameColorOf))]
internal static class Patch_ReplicaPawnNameColor
{
    public static bool Prefix(Pawn __0, ref Color __result)
    {
        if (!ReplicaHostility.TryGet(__0, out bool hostile) || !hostile) return true;
        __result = PawnNameColorUtility.ColorBaseHostile;
        return false;
    }
}

// Both distant dots and silhouettes use this cache, which can remain stale while paused.
// Keep vanilla visibility/fog checks and opacity, overriding only the hostile color.
[HarmonyPatch(typeof(SilhouetteUtility), "GetColor", new[] { typeof(Thing) })]
internal static class Patch_ReplicaSilhouetteColor
{
    public static bool Prefix(Thing __0, ref Color __result)
    {
        if (!ReplicaHostility.TryGet(__0, out bool hostile) || !hostile) return true;
        __result = PawnNameColorUtility.ColorBaseHostile;
        return false;
    }
}

// "Highlight hostiles only" calls this before asking for the color. An explicit
// false matters here too, e.g. when a prisoner belongs to an enemy faction.
[HarmonyPatch(typeof(GenHostility), nameof(GenHostility.HostileTo), new[] { typeof(Thing), typeof(Faction) })]
internal static class Patch_ReplicaHostileToPlayer
{
    public static bool Prefix(Thing __0, Faction __1, ref bool __result)
    {
        if (ReplicaClientManager.ActiveParent == null || __1?.def?.isPlayer != true ||
            !ReplicaHostility.TryGet(__0, out bool hostile)) return true;
        __result = hostile;
        return false;
    }
}
