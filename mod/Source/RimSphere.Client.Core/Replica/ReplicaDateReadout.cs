using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimSphere.Client.Replica;

// An independent guest's TickManager still runs their own colony. Substitute
// only the clock inputs to the vanilla date widget (including its tooltip).
// Keep native formatting, localization, and the player's 12/24-hour preference.
[HarmonyPatch(typeof(DateReadout), nameof(DateReadout.DateOnGUI))]
internal static class Patch_ReplicaDateReadout
{
    private static bool ShowingHost =>
        ReplicaClientManager.HasSyncedHostClock && ReplicaClientManager.CurrentReplica(Find.CurrentMap) &&
        !WorldRendererUtility.WorldSelected;

    private static int HostAbsolute => unchecked(ReplicaClientManager.SyncedHostGameStartAbsTick +
                                                 ReplicaClientManager.SyncedHostTicksGame);

    internal static int ReadAbsolute(TickManager clock) => ShowingHost ? HostAbsolute : clock.TicksAbs;
    private static int ReadTooltipAbsolute() => ShowingHost ? HostAbsolute : GenTicks.TicksAbs;
    private static int ReadDaysPassed() => ShowingHost
        ? GenDate.DaysPassedAt(ReplicaClientManager.SyncedHostTicksGame)
        : GenDate.DaysPassed;

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var clock = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TicksAbs));
        var absolute = AccessTools.PropertyGetter(typeof(GenTicks), nameof(GenTicks.TicksAbs));
        var days = AccessTools.PropertyGetter(typeof(GenDate), nameof(GenDate.DaysPassed));
        foreach (var instruction in instructions)
        {
            var replacement = instruction.Calls(clock) ? nameof(ReadAbsolute)
                : instruction.Calls(absolute) ? nameof(ReadTooltipAbsolute)
                : instruction.Calls(days) ? nameof(ReadDaysPassed)
                : null;
            if (replacement != null)
            {
                // ReadAbsolute consumes the original instance getter's TickManager.
                // Retain any branch labels and exception blocks on the call site.
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(Patch_ReplicaDateReadout), replacement);
            }
            yield return instruction;
        }
    }
}
