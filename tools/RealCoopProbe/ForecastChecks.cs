using System.Globalization;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

// This fixture runs only in the temporary -quicktest colony. Observe the actual
// mod drawer on both sides, not merely a received packet or an adapter field.
internal static partial class Trial
{
    private static bool checkForecast, forecastPrepared;
    private static long lastDraw, clearAt;
    private static long clickAt;
    private static bool clickForecast;
    private static string beforeClose = "";
    private static string drawnLabel = "", drawnTooltip = "", drawnColour = "";

    private static void StartForecastCheck(Harmony patch)
    {
        checkForecast = true;
        var drawer = AccessTools.TypeByName("Leoltron.ExplicitTimings.Utilities.RightSideUiLabelDrawer");
        if (drawer == null) { Log("Explicit Timings unavailable"); return; }
        patch.Patch(AccessTools.Method(drawer, "DoLabel"), postfix: new HarmonyMethod(typeof(Trial), nameof(ObserveLabel)));
    }

    private static void ObserveLabel(object __0, float __1, float __3)
    {
        if (Event.current?.type != EventType.Repaint || (owner && !forecastPrepared) ||
            (!owner && !Viewer.IsReplicaMap(Find.CurrentMap))) return;
        object? Property(string name) => __0.GetType().GetProperty(name)?.GetValue(__0);
        if (Property("MaxWidth") is not 190f || Property("Text") is not string text) return;
        lastDraw = Now;
        if (clickForecast)
        {
            clickForecast = false;
            var click = new Event { type = EventType.MouseDown, button = 1, mousePosition = new(__3 - 40, __1 - 8) };
            var adapter = typeof(Viewer).Assembly.GetType("RimSphere.Client.Compat.ExplicitTimingsForecast");
            AccessTools.Method(adapter, "HandleLabelClick").Invoke(null, [__0, __1, __3, click]);
            if (click.type == EventType.Used) { clickAt = Now; Log("FORECAST_RIGHT_CLICK"); }
        }
        if (drawnLabel == text) return;
        drawnLabel = text;
        drawnTooltip = (Property("TooltipProvider") as Func<string>)?.Invoke() ?? "";
        drawnColour = Property("BgColor") is Color c
            ? (c.b > c.r ? "safe" : c.g < c.r ? "unsafe" : "warning") : "none";
        Log($"DRAW_FORECAST {text} colour={drawnColour} tooltip={drawnTooltip.Length}");
    }

    private static void PrepareForecast()
    {
        Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
        Current.Game.storyteller = new Storyteller(StorytellerDefOf.Cassandra, DifficultyDefOf.Rough);
        Find.TickManager.DebugSetTicksGame(6000);
        forecastPrepared = true;
    }

    private static void CheckForecast(Map map, long elapsed)
    {
        if (elapsed > (owner ? 110000 : 32000)) { Finish("forecast timeout stage=" + stage); return; }
        if (owner)
        {
            if (stage is 0 or 2 && drawnLabel.Length > 0 && drawnTooltip.Length > 0 && Now - lastDraw < 750 &&
                (stage == 0 || drawnLabel != File.ReadLines(FileFor("forecast0")).First()))
            {
                File.WriteAllLines(FileFor("forecast" + stage), [drawnLabel, drawnColour,
                    map.mapTemperature.OutdoorTemp.ToString("R", CultureInfo.InvariantCulture), drawnTooltip]);
                Advance("forecast-ready" + stage);
            }
            else if (stage == 1 && Seen("forecast-initial"))
            {
                Find.TickManager.DebugSetTicksGame(120000);
                Advance("change-time");
            }
            else if (stage == 3 && Seen("forecast-updated"))
            {
                Find.Storyteller.difficulty.allowBigThreats = false;
                Advance("hide-forecast");
            }
            else if (stage == 4 && Seen("forecast-cleared"))
            {
                Find.Storyteller.difficulty.allowBigThreats = true;
                Find.TickManager.DebugSetTicksGame(126000);
                Advance("active-again");
            }
            else if (stage == 5 && Seen("both-see"))
            {
                clickForecast = true;
                Advance("host-closing");
            }
            else if (stage == 6 && clickAt > 0 && Now - lastDraw > 800)
            {
                Find.TickManager.DebugSetTicksGame(180000);
                Advance("host-hidden");
            }
            else if (stage == 7 && Seen("guest-still-sees") && Now - lastDraw > 1200)
            {
                Log("FORECAST_HOST_ONLY_CLOSED");
                Find.Storyteller.difficulty.allowBigThreats = false;
                Advance("clear-again");
            }
            else if (stage == 8 && Seen("clear-confirmed"))
            {
                Find.TickManager.DebugSetTicksGame(204000);
                Find.Storyteller.difficulty.allowBigThreats = true;
                Advance("guest-turn");
            }
            else if (stage == 9 && Seen("guest-hidden") && Now - lastDraw < 500)
            {
                Find.TickManager.DebugSetTicksGame(240000);
                Advance("host-time-updated");
            }
            else if (stage == 10 && Seen("guest-stays-hidden") && Now - lastDraw < 500)
                Advance("host-visible");
            return;
        }
        if (stage < 2 && Seen("forecast-ready" + stage * 2) && Now - lastDraw < 750 && drawnLabel.Length > 0)
        {
            var expected = File.ReadAllLines(FileFor("forecast" + stage * 2));
            if (drawnLabel != expected[0]) return;
            if (drawnColour != expected[1] || drawnTooltip.Replace("\r\n", "\n") != string.Join("\n", expected.Skip(3)))
            { Finish("forecast colour or tooltip mismatch"); return; }
            var temp = float.Parse(expected[2], CultureInfo.InvariantCulture);
            var outside = map.regionGrid.AllRooms.Where(r => !r.Dereferenced && r.UsesOutdoorTemperature).ToList();
            if (outside.Count == 0 || Math.Abs(temp - Viewer.SyncedHostOutdoorTemp) > 0.02f ||
                outside.Any(r => Math.Abs(r.Temperature - temp) > 0.02f)) return;
            Log($"FORECAST_MATCH temp={temp:F2} outsideRooms={outside.Count}");
            Advance(stage == 0 ? "forecast-initial" : "forecast-updated");
        }
        else if (stage == 2 && Seen("hide-forecast"))
        {
            if (clearAt == 0) clearAt = Now;
            if (Now - clearAt < 2200 || Now - lastDraw < 1200) return;
            Log("FORECAST_CLEARED");
            Advance("forecast-cleared");
        }
        else if (stage == 3 && Seen("active-again") && Now - lastDraw < 500)
        {
            beforeClose = drawnLabel;
            Advance("both-see");
        }
        else if (stage == 4 && Seen("host-hidden") && Now - lastDraw < 500 && drawnLabel != beforeClose)
        {
            Log("FORECAST_GUEST_VISIBLE");
            Advance("guest-still-sees");
        }
        else if (stage == 5 && Seen("clear-again") && Now - lastDraw > 1200) Advance("clear-confirmed");
        else if (stage == 6 && Seen("guest-turn") && Now - lastDraw < 500)
        {
            clickForecast = true;
            Advance("guest-closing");
        }
        else if (stage == 7 && clickAt > 0 && Now - lastDraw > 800) Advance("guest-hidden");
        else if (stage == 8 && Seen("host-time-updated") && Now - lastDraw > 3200) Advance("guest-stays-hidden");
        else if (stage == 9 && Seen("host-visible") && Now - lastDraw > 3200)
        {
            Log("FORECAST_GUEST_ONLY_CLOSED");
            Finish("completed");
        }
    }
}
