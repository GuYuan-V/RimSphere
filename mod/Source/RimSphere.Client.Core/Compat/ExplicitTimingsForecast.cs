using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Compat;

// Explicit Timings draws through LetterStack, outside the game's Alert list.
// Its provider checks IsPlayerHome and uses the storyteller's incident history.
// Only the actual colony can answer that query. Leave the replica's home flag,
// storyteller and other providers (including mental breaks) alone.
internal static class ExplicitTimingsForecast
{
    private const string Namespace = "Leoltron.ExplicitTimings.";
    private static readonly ReplicaThreatForecast Empty = new("", "", 0);
    private static Adapter? adapter;
    private static Map? displayMap;
    private static ReplicaThreatForecast? current;
    [ThreadStatic] private static bool sampling;
    [ThreadStatic] private static byte safety;
    private sealed class Visibility
    {
        internal byte Safety;
        internal bool Hidden;
        internal object? Row;
    }
    private static readonly ConditionalWeakTable<Map, Visibility> Displays = new();

    internal static void Install(Harmony harmony)
    {
        var assembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name == "Leoltron.ExplicitTimings");
        if (assembly == null) return;
        try
        {
            adapter = new Adapter(assembly, harmony);
            RimSphereLog.Info("COMPAT", "已接入 Explicit Timings 袭击预报。");
        }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] 无法接入 Explicit Timings 袭击预报：{e.GetBaseException().Message}", 515825);
        }
    }

    internal static ReplicaThreatForecast? Capture(Map map)
    {
        if (adapter == null || map != Find.CurrentMap || ReplicaClientManager.IsReplicaMap(map)) return null;
        try
        {
            // The optional mod itself decides whether a forecast exists. Capture
            // the severity before it becomes a time-varying background colour.
            sampling = true;
            safety = 0;
            return adapter.Sample();
        }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] 读取袭击预报失败：{e.GetBaseException().Message}", 515826);
            return Empty;
        }
        finally { sampling = false; }
    }

    internal static void Apply(Map map, ReplicaThreatForecast value)
    {
        displayMap = map;
        current = value.Label.Length == 0 ? null : value;
        if (current == null) Displays.Remove(map);
    }

    internal static void Clear()
    {
        if (displayMap != null) Displays.Remove(displayMap);
        displayMap = null;
        current = null;
    }

    private static void ObserveRating<T>(T __0) where T : struct, Enum
    {
        safety = Convert.ToByte(__0);
    }

    // The host sampler must see the original label even when its owner has
    // hidden it. Apply dismissal only to the result used by the local drawer.
    private static void FilterLocal<T>(object __instance, ref IEnumerable<T> __result)
    {
        if (sampling || adapter == null || Find.CurrentMap is not { } map) return;
        if (!RimSphereRuntime.IsConnected) { Displays.Remove(map); return; }
        if (!adapter.ActivePage(__instance)) return;
        if (__result is not T[] { Length: > 0 } rows) { Displays.Remove(map); return; }
        var display = Displays.GetOrCreateValue(map);
        if (display.Safety != safety) display.Hidden = false;
        display.Safety = safety;
        display.Row = rows[0];
        if (display.Hidden) __result = Array.Empty<T>();
    }

    // Only consume a click over this particular provider's row. Other alerts
    // keep their normal right-click actions, including cycling through pawns.
    private static void BeforeLabel(object __0, float __1, float __3)
        => HandleLabelClick(__0, __1, __3, Event.current);

    private static void HandleLabelClick(object row, float bottom, float right, Event ev)
    {
        if (ev is not { type: EventType.MouseDown, button: 1 } ||
            !RimSphereRuntime.IsConnected || Find.CurrentMap is not { } map ||
            !Displays.TryGetValue(map, out var display) || !Equals(display.Row, row)) return;
        float height = adapter!.Height(row);
        if (!new Rect(right - 190f, bottom - height, 190f, height).Contains(ev.mousePosition)) return;
        display.Hidden = true;
        ev.Use();
    }

    private static bool Provide<T>(object __instance, ref IEnumerable<T> __result)
    {
        var map = Find.CurrentMap;
        if (adapter == null || !ReplicaClientManager.IsReplicaMap(map)) return true;
        __result = Array.Empty<T>();
        if (displayMap != map || !ReplicaClientManager.CurrentReplica(map) || current == null) return false;
        try
        {
            if (adapter.ForDisplay(__instance, current) is T model) __result = new[] { model };
        }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] 显示袭击预报失败：{e.GetBaseException().Message}", 515827);
        }
        return false;
    }

    private sealed class Adapter
    {
        private readonly MethodInfo provide, color;
        private readonly MethodInfo? height;
        private readonly FieldInfo isHistory, historySetting, viewMode;
        private readonly PropertyInfo text, tooltip;
        private readonly ConstructorInfo create;
        private readonly object settings, hud, history;
        private readonly object[] ratings;

        internal Adapter(Assembly assembly, Harmony harmony)
        {
            Type Required(string name) => assembly.GetType(Namespace + name, throwOnError: true)!;
            var provider = Required("OnOffCycleLabelProvider");
            var model = Required("Utilities.LabelModel");
            var draw = Required("Utilities.RightSideUiLabelDrawer").GetMethod("DoLabel",
                [model, typeof(float), typeof(int), typeof(float)]);
            height = model.GetMethod("CalcHeight", [typeof(float)]);
            var rating = Required("SafetyRating");
            var config = Required("Settings");
            provide = provider.GetMethod("Provide", Type.EmptyTypes)!;
            color = AccessTools.Method(provider, "GetGuiColor", [rating]);
            create = model.GetConstructor([typeof(float), typeof(Color?), typeof(string), typeof(Func<string>)])!;
            text = model.GetProperty("Text")!;
            tooltip = model.GetProperty("TooltipProvider")!;
            isHistory = provider.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .Single(f => f.FieldType == typeof(bool));
            settings = config.GetMethod("Get")!.Invoke(null, null)!;
            historySetting = config.GetField("MoveOnOffCycleToHistoryTab")!;
            viewMode = config.GetField("OnOffCycleViewMode")!;
            hud = Activator.CreateInstance(provider, [false])!;
            history = Activator.CreateInstance(provider, [true])!;
            ratings = Enum.GetValues(rating).Cast<object>().ToArray();
            if (provide?.ReturnType != typeof(IEnumerable<>).MakeGenericType(model) || color?.ReturnType != typeof(Color?) ||
                create == null || text == null || tooltip == null || historySetting == null || viewMode == null ||
                !ratings.Select(r => r.ToString()).SequenceEqual(["Safe", "WillBeUnsafeSoon", "Unsafe"]))
                throw new InvalidOperationException("预报接口与当前版本不匹配");

            HarmonyMethod Prefix(string name, Type type) =>
                new(AccessTools.Method(typeof(ExplicitTimingsForecast), name).MakeGenericMethod(type));
            harmony.Patch(color, prefix: Prefix(nameof(ObserveRating), rating));
            harmony.Patch(provide, prefix: Prefix(nameof(Provide), model),
                postfix: Prefix(nameof(FilterLocal), model));
            if (draw != null && height != null)
                harmony.Patch(draw, prefix: new HarmonyMethod(typeof(ExplicitTimingsForecast), nameof(BeforeLabel)));
        }

        private bool History => historySetting.GetValue(settings) is true;
        internal bool ActivePage(object instance) => (isHistory.GetValue(instance) is true) == History;
        internal float Height(object model) => height?.Invoke(model, [-6f]) is float result ? result : 0f;

        internal ReplicaThreatForecast Sample()
        {
            if (provide.Invoke(History ? history : hud, null) is not IEnumerable rows) return Empty;
            foreach (object row in rows)
            {
                if (text.GetValue(row) is not string { Length: > 0 and <= ReplicaThreatForecast.MaxLabelLength } label)
                    continue;
                string tip = "";
                try { tip = (tooltip.GetValue(row) as Func<string>)?.Invoke() ?? ""; }
                catch (Exception e) { Log.WarningOnce($"[RimSphere] 读取预报说明失败：{e.Message}", 515828); }
                if (tip.Length > ReplicaThreatForecast.MaxTooltipLength) tip = "";
                return new(label, tip, safety);
            }
            return Empty;
        }

        internal object? ForDisplay(object instance, ReplicaThreatForecast forecast)
        {
            if (!ActivePage(instance) || viewMode.GetValue(settings)?.ToString() == "Off")
                return null;
            // Let the viewer's mod animate the colour and handle layout/hover.
            var bg = color.Invoke(null, [ratings[forecast.Safety]]);
            Func<string>? tip = forecast.Tooltip.Length == 0 ? null : () => forecast.Tooltip;
            return create.Invoke([190f, bg, forecast.Label, tip]);
        }
    }
}
