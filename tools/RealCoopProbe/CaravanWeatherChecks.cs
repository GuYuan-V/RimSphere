using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    private static readonly List<string> conditionLabels = [];
    private static Map? weatherMap;
    private static long weatherAt;
    private static WeatherDef? weatherShown;

    private static void PrepareWeather(Map map)
    {
        // Put the guest-only condition at world level, so that vanilla's
        // recursive Parent draw would leak it even on another map.
        var manager = owner ? map.gameConditionManager : Find.World.gameConditionManager;
        var condition = GameConditionMaker.MakeCondition(owner ? GameConditionDefOf.HeatWave : GameConditionDefOf.ColdSnap, 60000);
        condition.gameConditionManager = manager;
        condition.startTick = Find.TickManager.TicksGame;
        manager.ActiveConditions.Add(condition);
        var weather = map.weatherManager;
        weather.lastWeather = owner ? DefDatabase<WeatherDef>.GetNamed("Rain") : WeatherDefOf.Clear;
        weather.curWeather = WeatherDefOf.Clear;
        weather.curWeatherAge = owner ? 1 : 4000;
        if (owner) return;
        var probe = new Harmony("rimsphere.localprobe.weather");
        probe.Patch(AccessTools.Method(typeof(WeatherManager), nameof(WeatherManager.DoWeatherGUI)),
            postfix: new HarmonyMethod(typeof(Trial), nameof(WeatherDrawn)));
        probe.Patch(AccessTools.Method(typeof(GameConditionManager), nameof(GameConditionManager.DoConditionsUI)),
            transpiler: new HarmonyMethod(typeof(Trial), nameof(ObserveConditionDraw)) { priority = Priority.Last });
    }

    private static void AdvanceWeather(Map map) => map.weatherManager.curWeatherAge = 4000;

    private static void WeatherDrawn(WeatherManager __instance, bool __runOriginal)
    {
        if (!__runOriginal || Event.current?.type != EventType.Repaint || __instance != Find.CurrentMap?.weatherManager) return;
        weatherAt = Now;
        weatherMap = Find.CurrentMap;
        weatherShown = __instance.CurWeatherPerceived;
        // GlobalControls draws weather immediately before map/world conditions.
        conditionLabels.Clear();
    }

    private static IEnumerable<CodeInstruction> ObserveConditionDraw(IEnumerable<CodeInstruction> input)
    {
        var label = AccessTools.Method(typeof(Widgets), nameof(Widgets.Label), [typeof(Rect), typeof(string)]);
        foreach (var instruction in input)
        {
            if (instruction.Calls(label)) instruction.operand = AccessTools.Method(typeof(Trial), nameof(ObserveConditionLabel));
            yield return instruction;
        }
    }

    private static void ObserveConditionLabel(Rect rect, string text)
    {
        Widgets.Label(rect, text);
        if (Event.current?.type == EventType.Repaint) conditionLabels.Add(text);
    }

    private static bool CheckWeather(Map map, bool home, out string detail)
    {
        var expectedWeather = home || Seen("off") ? WeatherDefOf.Clear : DefDatabase<WeatherDef>.GetNamed("Rain");
        var expected = home ? GameConditionDefOf.ColdSnap : GameConditionDefOf.HeatWave;
        var unwanted = home ? GameConditionDefOf.HeatWave : GameConditionDefOf.ColdSnap;
        detail = $"weather={weatherShown?.defName}/{expectedWeather.defName} conditions=[{string.Join(",", conditionLabels)}] expected={expected.defName}";
        return weatherMap == map && Find.CurrentMap == map && Viewer.IsReplicaMap(map) != home &&
            Now - weatherAt < 750 && weatherShown == expectedWeather &&
            conditionLabels.Count(s => s == expected.LabelCap.ToString()) == 1 &&
            !conditionLabels.Contains(unwanted.LabelCap.ToString()) &&
            Find.World.gameConditionManager.ActiveConditions.Any(c => c.def == GameConditionDefOf.ColdSnap);
    }
}
