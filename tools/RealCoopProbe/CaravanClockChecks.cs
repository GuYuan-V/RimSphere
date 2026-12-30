using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    private static Map? clockProbeMap;
    private static long clockDrawAt, clockDrawAbs;
    private static int clockDrawNative, clockDrawHost, clockDrawHour, clockLabelIndex;
    private static float clockDrawLongitude;
    private static string clockDrawText = "", clockDrawDate = "";

    private static void InstallClockProbe()
    {
        new Harmony("rimsphere.localprobe.clock").Patch(
            AccessTools.Method(typeof(DateReadout), nameof(DateReadout.DateOnGUI)),
            transpiler: new HarmonyMethod(typeof(Trial), nameof(ObserveClockCalls)) { priority = Priority.Last });
    }

    // Observe only the real clock's draw calls. Neither the game clock nor
    // the production patch is substituted as a source of expected values.
    private static IEnumerable<CodeInstruction> ObserveClockCalls(IEnumerable<CodeInstruction> input)
    {
        var hour = AccessTools.Method(typeof(GenDate), nameof(GenDate.HourInteger), [typeof(long), typeof(float)]);
        var label = AccessTools.Method(typeof(Widgets), nameof(Widgets.Label), [typeof(Rect), typeof(string)]);
        foreach (var instruction in input)
        {
            if (instruction.Calls(hour)) instruction.operand = AccessTools.Method(typeof(Trial), nameof(ObserveHour));
            else if (instruction.Calls(label)) instruction.operand = AccessTools.Method(typeof(Trial), nameof(ObserveClockLabel));
            yield return instruction;
        }
    }

    private static int ObserveHour(long ticks, float longitude)
    {
        int hour = GenDate.HourInteger(ticks, longitude);
        if (Event.current?.type != EventType.Repaint || WorldRendererUtility.WorldSelected) return hour;
        clockProbeMap = Find.CurrentMap;
        clockDrawAt = Now;
        clockDrawAbs = ticks;
        clockDrawNative = Find.TickManager.TicksAbs;
        clockDrawHost = unchecked(Viewer.SyncedHostGameStartAbsTick + Viewer.SyncedHostTicksGame);
        clockDrawLongitude = longitude;
        clockDrawHour = hour;
        clockLabelIndex = 0;
        clockDrawText = clockDrawDate = "";
        return hour;
    }

    private static void ObserveClockLabel(Rect rect, string text)
    {
        Widgets.Label(rect, text);
        if (Event.current?.type != EventType.Repaint || WorldRendererUtility.WorldSelected) return;
        if (clockLabelIndex == 0) clockDrawText = text;
        if (clockLabelIndex == 1) clockDrawDate = text;
        clockLabelIndex++;
    }

    private static bool CheckClockProbe(bool home, out string detail)
    {
        detail = $"home={home} drawn={clockDrawAbs} local={clockDrawNative} host={clockDrawHost} " +
                 $"hour={clockDrawHour} label={clockDrawText} date={clockDrawDate} lon={clockDrawLongitude:F3}";
        if (clockProbeMap == null || Find.CurrentMap != clockProbeMap || clockProbeMap.Disposed ||
            Viewer.IsReplicaMap(clockProbeMap) == home || Now - clockDrawAt > 750 ||
            WorldRendererUtility.WorldSelected || clockLabelIndex < 2) return false;
        if (!home && (!Viewer.HasSyncedHostClock || !Viewer.HasSyncedHostLocation || Viewer.ActiveMap != clockProbeMap ||
            clockDrawHost != unchecked(Viewer.SyncedHostGameStartAbsTick + Viewer.SyncedHostTicksGame))) return false;
        int expected = home ? clockDrawNative : clockDrawHost;
        var location = home ? Find.WorldGrid.LongLatOf(clockProbeMap.Tile) : Viewer.SyncedHostLongLat;
        int hour = GenDate.HourInteger(expected, location.x);
        var labels = (List<string>)AccessTools.Field(typeof(DateReadout),
            Prefs.TwelveHourClockMode ? "fastHourStrings12h" : "fastHourStrings24h").GetValue(null)!;
        return expected == clockDrawAbs && Math.Abs(location.x - clockDrawLongitude) < .0001f &&
            hour == clockDrawHour && labels[hour] == clockDrawText &&
            GenDate.DateReadoutStringAt(expected, location) == clockDrawDate;
    }
}
