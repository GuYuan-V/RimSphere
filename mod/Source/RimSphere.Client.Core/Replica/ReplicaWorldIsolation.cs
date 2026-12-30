using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimSphere.Client.Replica;

// Snapshot swaps clear the puppet and faction dictionaries before RimWorld
// removes the old map. Track the original instances, never a reusable load ID.
internal static class ReplicaWorldIsolation
{
    private static readonly ConditionalWeakTable<Pawn, object> Projections = new();
    private static readonly ConditionalWeakTable<Faction, object> Shadows = new();
    private static readonly ConditionalWeakTable<Game, object> Visits = new();
    private static readonly object Marker = new();

    internal static void Mark(Pawn pawn)
    {
        Projections.TryAdd(pawn, Marker);
        if (Current.Game is { } game) Visits.TryAdd(game, Marker);
    }
    internal static bool HasVisited => Current.Game is { } game && Visits.TryGetValue(game, out _);
    internal static void Mark(Faction shadow) => Shadows.TryAdd(shadow, Marker);
    internal static bool Projected(Pawn pawn) => Projections.TryGetValue(pawn, out _);

    // MapPreTick and MapPostTick are not responsible for the game's global
    // tick lists. A running home must not execute jobs, drop apparel, or age
    // animals on the other player's map. SpawnSetup has already set Map here.
    [HarmonyPatch(typeof(TickList), nameof(TickList.RegisterThing))]
    private static class MirrorTicks
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(Thing __0) => __0?.Map?.Parent is not LiveReplicaMapParent;
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.SpawnSetup), typeof(Map), typeof(bool))]
    private static class Spawn
    {
        private static void Prefix(Pawn __instance, Map __0)
        {
            if (ReplicaClientManager.IsReplicaMap(__0)) Mark(__instance);
            else Projections.Remove(__instance);
        }
    }

    // Pawn.Destroy can pass an already despawned copy to the world separately
    // from map disposal (e.g. a casualty, or a later exact pawn replacement).
    [HarmonyPatch(typeof(WorldPawns), nameof(WorldPawns.PassToWorld))]
    private static class Pass
    {
        private static bool Prefix(Pawn __0) => __0 == null || !Projected(__0);
    }

    // Normal map removal tells the storyteller that colonists were lost, adds
    // memories to the real colony and moves everyone into WorldPawns. A mirror
    // is just closing a view. Keep native despawn bookkeeping, skip those events.
    [HarmonyPatch(typeof(MapDeiniter), "PassPawnsToWorld")]
    private static class Close
    {
        private static bool Prefix(Map __0)
        {
            if (!ReplicaClientManager.IsReplicaMap(__0)) return true;
            foreach (var pawn in __0.mapPawns.AllPawns.ToList())
            {
                try
                {
                    Mark(pawn);
                    pawn.DeSpawnOrDeselect();
                }
                catch (Exception ex)
                {
                    Log.WarningOnce($"[RimSphere] 镜像角色离图时发生异常：{ex}", 7704013);
                }
            }
            return false;
        }
    }

    // DeSpawn releases jobs across *all* maps. Even a read on a real map
    // creates an empty dictionary key which would later serialize a fake faction.
    [HarmonyPatch(typeof(PawnDestinationReservationManager), nameof(PawnDestinationReservationManager.GetPawnDestinationSetFor))]
    private static class Destination
    {
        private static bool Prefix(PawnDestinationReservationManager __instance, Faction __0,
            ref PawnDestinationReservationManager.PawnDestinationSet __result)
        {
            if (__0 == null || __0.loadID >= 0 || !Shadows.TryGetValue(__0, out _) ||
                ReferenceEquals(ReplicaClientManager.ActiveMap?.pawnDestinationReservationManager, __instance)) return true;
            __result = new PawnDestinationReservationManager.PawnDestinationSet();
            return false;
        }
    }
}
