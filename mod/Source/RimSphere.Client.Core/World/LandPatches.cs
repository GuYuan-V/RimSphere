using System.Text;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.World;

// Do not change the terrain or the world-grid pathfinder. These checks are
// scoped to settlement actions, not caravans passing through the same tile.
[HarmonyPatch(typeof(TileFinder), nameof(TileFinder.IsValidTileForNewSettlement))]
internal static class PatchLandValidation
{
    private static void Postfix(PlanetTile tile, StringBuilder? reason, ref bool __result)
    {
        if (!LandClient.Independent || !tile.Valid) return;
        // Random world generation also calls this method to place NPC factions.
        if (reason == null && !WorldPointers.ChoosingSite) return;
        // PostOpen may request a random preview before the first directory arrives.
        // BeforeSettlement still requires a complete directory and a reservation.
        if (LandClient.Blocked(tile, preview: reason == null) is not { } why) return;
        // A remote map marker can already make vanilla reject this tile with
        // a generic message. Always show the owner when it is a claimed site.
        reason?.Clear().Append(why);
        __result = false;
    }
}

[HarmonyPatch(typeof(Page_SelectStartingSite), nameof(Page_SelectStartingSite.ExtraOnGUI))]
internal static class PatchLandBanner
{
    private static void Postfix()
    {
        if (LandClient.Blocked(Find.WorldInterface.SelectedTile) is not { } why) return;
        float width = Mathf.Min(620, Verse.UI.screenWidth - 32);
        var rect = new Rect((Verse.UI.screenWidth - width) / 2, 62, width, 52);
        Widgets.DrawWindowBackground(rect);
        var old = Text.Anchor;
        Text.Anchor = TextAnchor.MiddleCenter;
        Widgets.Label(rect.ContractedBy(5), why);
        Text.Anchor = old;
    }
}

[HarmonyPatch(typeof(Page_SelectStartingSite), "DoNext")]
internal static class PatchStartingSite
{
    private static bool Prefix(Page_SelectStartingSite __instance)
    {
        var tile = Find.WorldInterface.SelectedTile;
        return LandClient.BeforeSettlement(tile, () =>
        {
            if (!Find.WindowStack.Windows.Contains(__instance) || Find.WorldInterface.SelectedTile != tile) return false;
            AccessTools.Method(typeof(Page_SelectStartingSite), "DoNext").Invoke(__instance, null);
            return true;
        });
    }
}

[HarmonyPatch(typeof(Page_SelectStartingSite), nameof(Page_SelectStartingSite.PostOpen))]
internal static class PatchReturnToSiteSelection
{
    private static void Postfix()
    {
        if (LandClient.Independent) LandClient.Cancel();
        if (RimSphereRuntime.IsConnected && RimSphereRuntime.ActiveMode == PlayMode.Independent)
            SharedWorldSync.SyncRemoteSettlements(RimSphereRuntime.Settlements, RimSphereRuntime.LocalPlayerId);
    }
}

[HarmonyPatch(typeof(SettleInEmptyTileUtility), nameof(SettleInEmptyTileUtility.Settle))]
internal static class PatchCaravanSite
{
    private static bool Prefix(Caravan caravan)
    {
        var tile = caravan.Tile;
        return LandClient.BeforeSettlement(tile, () =>
        {
            if (!caravan.Spawned || caravan.Tile != tile || caravan.Faction != Faction.OfPlayer ||
                SettleUtility.PlayerSettlementsCountLimitReached || !TileFinder.IsValidTileForNewSettlement(tile)) return false;
            SettleInEmptyTileUtility.Settle(caravan);
            return true;
        });
    }
}

[HarmonyPatch(typeof(SettleInExistingMapUtility), nameof(SettleInExistingMapUtility.SettleCommand))]
internal static class PatchExistingSiteButton
{
    private static void Postfix(Map map, Command __result)
    {
        if (__result != null && LandClient.Blocked(map.Tile) is { } why) __result.Disable(why);
    }
}

[HarmonyPatch(typeof(SettleInExistingMapUtility), nameof(SettleInExistingMapUtility.Settle))]
internal static class PatchExistingSite
{
    private static bool Prefix(Map map)
    {
        var tile = map.Tile;
        return LandClient.BeforeSettlement(tile, () =>
        {
            if (map.Disposed || map.Tile != tile || map.Parent?.CanBeSettled.Accepted != true ||
                SettleUtility.PlayerSettlementsCountLimitReached) return false;
            SettleInExistingMapUtility.Settle(map);
            return true;
        });
    }
}

[HarmonyPatch(typeof(MapParent), nameof(MapParent.Abandon))]
internal static class PatchAbandonSite
{
    private static void Prefix(MapParent __instance, out HomeTile? __state)
    {
        __state = LandClient.Independent && __instance.Tile.Valid && __instance.Map?.IsPlayerHome == true &&
            !Replica.ReplicaClientManager.IsReplicaMap(__instance.Map) ? LandClient.Site(__instance.Tile) : null;
    }

    private static void Postfix(MapParent __instance, HomeTile? __state)
    {
        if (__state is { } site && __instance.Destroyed) LandClient.Abandoned(site);
    }
}
