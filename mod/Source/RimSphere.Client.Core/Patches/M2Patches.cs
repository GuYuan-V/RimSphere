using HarmonyLib;
using RimSphere.Client.Combat;
using RimSphere.Client.Transfer;
using RimWorld;
using Verse;

namespace RimSphere.Client.Patches;

[HarmonyPatch(typeof(IncidentWorker_Raid), "TryExecuteWorker")]
public static class Patch_DetectLocalRaid
{
    public static void Postfix(IncidentParms parms, bool __result)
    {
        if (!__result || parms?.target is not Map map) return;
        try
        {
            RaidAidManager.OnLocalRaidExecuted(map, parms);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimSphere.Raid] Raid hook warning: {ex.Message}");
        }
    }
}

/// <summary>
/// Adds a convenient "Send Guest Home" gizmo on hosted visiting/reinforcing pawns for the host player.
/// </summary>
[HarmonyPatch(typeof(Pawn), nameof(Pawn.GetGizmos))]
public static class Patch_HostedGuestGizmo
{
    public static void Postfix(Pawn __instance, ref IEnumerable<Gizmo> __result)
    {
        if (__instance == null || !RimSphereRuntime.IsConnected || Replica.ReplicaClientManager.IsReplicaMap(__instance.Map))
            return;

        if (PawnTransferService.TryGetGuestOwner(__instance.thingIDNumber, out var guest))
        {
            __result = AppendSendHome(__result, guest);
        }
    }

    private static IEnumerable<Gizmo> AppendSendHome(IEnumerable<Gizmo> existing, HostedGuestRecord guest)
    {
        foreach (var g in existing) yield return g;

        yield return new Command_Action
        {
            defaultLabel = $"送回 {guest.OwnerName}",
            defaultDesc = $"将 {guest.OwnerName} 派来的援军/客人打包送回原殖民地（保留当前伤势、经验、装备与背包战利品）。",
            icon = TexCommand.Install,
            action = () => PawnTransferService.SendGuestsBackToOwner(guest.OwnerPlayerId, new List<string> { guest.PawnUid })
        };
    }
}
