using HarmonyLib;
using RimSphere.Client.Compat;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

[HarmonyPatch(typeof(Building_Door), nameof(Building_Door.GetGizmos))]
internal static class ReplicaDoor
{
    internal const string Command = "Door.HoldOpen";
    // Quality codes 0..7 use bits 4..6. Bit 7 is meaningful only for doors.
    internal const byte Held = 0x80;
    private static readonly AccessTools.FieldRef<Building_Door, bool> Hold =
        AccessTools.FieldRefAccess<Building_Door, bool>("holdOpenInt");

    internal static byte State(Building_Door door) =>
        (byte)((door.Open ? 2 : 0) | (door.HoldOpen ? Held : 0));

    internal static void Apply(Building_Door door, byte flags) => Hold(door) = (flags & Held) != 0;

    private static bool Matches(Command_Toggle toggle) =>
        toggle.icon == TexCommand.HoldOpen && toggle.hotKey == KeyBindingDefOf.Misc3;

    internal static bool SetOnHost(Building_Door door, bool desired)
    {
        if (ReplicaClientManager.IsReplicaMap(door.Map)) return false;
        var toggle = door.GetGizmos().OfType<Command_Toggle>().FirstOrDefault(Matches);
        if (toggle == null || !toggle.Visible || toggle.Disabled) return false;
        if (door.HoldOpen != desired) toggle.toggleAction();
        return door.HoldOpen == desired;
    }

    private static void Postfix(Building_Door __instance, ref IEnumerable<Gizmo> __result)
    {
        if (__instance.Spawned && ReplicaClientManager.CurrentReplica(__instance.Map))
            __result = Forward(__instance, __result);
    }

    private static IEnumerable<Gizmo> Forward(Building_Door door, IEnumerable<Gizmo> commands)
    {
        foreach (var gizmo in commands)
        {
            if (gizmo is Command_Toggle toggle && Matches(toggle))
            {
                toggle.toggleAction = () => ComponentBridge.Send(door, Command, !door.HoldOpen, 0);
                if (!ReplicaClientManager.CurrentPermissions.CanManageTurretsAndComponents())
                    toggle.Disable(RimText.Get("房主未授权建筑与模组组件操作。"));
            }
            yield return gizmo;
        }
    }
}
