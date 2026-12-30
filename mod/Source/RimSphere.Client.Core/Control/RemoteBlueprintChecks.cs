using HarmonyLib;
using RimWorld;
using Verse;

namespace RimSphere.Client.Control;

public static partial class RemoteControlHost
{
    [ThreadStatic] private static int remotePlacementDepth;

    public static AcceptanceReport CheckRemoteBlueprint(BuildableDef buildable, IntVec3 cell, Rot4 rot,
        Map map, ThingDef? stuff)
    {
        remotePlacementDepth++;
        try
        {
            return GenConstruct.CanPlaceBlueprintAt(buildable, cell, rot, map, godMode: false,
                thingToIgnore: null, thing: null, stuffDef: stuff);
        }
        finally { remotePlacementDepth--; }
    }

    // Fortified draws during AllowsPlacing, including headless host checks.
    // The exact upper bound also overflows NumCellsInRadius on RimWorld 1.7.
    // Keep the place worker, range calculations and normal player previews.
    [HarmonyPatch(typeof(GenDraw), nameof(GenDraw.DrawRadiusRing), typeof(IntVec3), typeof(float))]
    private static class RemoteTurretPreview
    {
        private static bool Prepare() =>
            AccessTools.TypeByName("Fortified.Patch_PlaceWorker_ShowTurretRadius") != null;
        private static bool Prefix(float __1) =>
            remotePlacementDepth == 0 || __1 < GenRadial.MaxRadialPatternRadius;
    }
}
