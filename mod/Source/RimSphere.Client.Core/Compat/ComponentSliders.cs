using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Compat;

internal static class ComponentSliders
{
    private const string Auto = "slider:auto-refuel";
    private const string Fuel = "slider:target-fuel";
    private const string FuelStep = "slider:fuel-step";
    private const string Power = "slider:fortified-power";
    private const int Increments = 20; // Verse.Gizmo_Slider, 5% per step

    private static readonly Lazy<Type?> Throttle = new(() =>
        AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Fortified")?
            .GetType("Fortified.CompPowerThrottle", false));

    internal static bool Handles(string key) => key is Auto or Fuel or FuelStep or Power;

    // The key names a setting, not a component index. Reject ambiguous modded
    // buildings instead of writing to the first of two matching components.
    private static ThingComp? OnlyComponent(Building b, Type type)
    {
        ThingComp? found = null;
        foreach (var comp in b.AllComps)
        {
            if (!type.IsInstanceOfType(comp)) continue;
            if (found != null || comp.parent != b) return null;
            found = comp;
        }
        return found;
    }

    internal static string? Execute(Building b, RemoteCommandPacket cmd)
    {
        if (!Handles(cmd.Label) || cmd.Kind != RemoteCommandKind.EditComponent ||
            cmd.PawnIds.Count != 0 || cmd.ClickedThingIds.Count != 1 || cmd.ClickedThingIds[0] != b.thingIDNumber ||
            b.def.defName != cmd.DefName || !b.Spawned || b.Map.Disposed || b.Faction != Faction.OfPlayer ||
            ReplicaClientManager.IsReplicaMap(b.Map)) return RimText.Get("目标建筑已变化。");
        if (cmd.Label == Power)
        {
            // The installed mod uses a percentage menu, including standby (0).
            // Set the public property on the host so it updates the power draw.
            if (Throttle.Value is not { } type || OnlyComponent(b, type) is not { } comp ||
                type.GetProperty("Steps")?.GetValue(comp) is not int max ||
                type.GetProperty("Step") is not { CanRead: true, CanWrite: true } step ||
                step.PropertyType != typeof(int) || max <= 0 || cmd.IntValue < 0 || cmd.IntValue > max)
                return RimText.Get("这座建筑没有该功率档位。");
            if (!Equals(step.GetValue(comp), cmd.IntValue)) step.SetValue(comp, cmd.IntValue);
            return Equals(step.GetValue(comp), cmd.IntValue) ? null : RimText.Get("建筑没有接受新的功率档位。");
        }

        if (OnlyComponent(b, typeof(CompRefuelable)) is not CompRefuelable refuel || refuel.Props is not { } props ||
            (props.fuelIsMortarBarrel && Find.Storyteller.difficulty.classicMortars))
            return RimText.Get("该建筑当前不允许调节燃料。");
        if (cmd.Label == Auto)
        {
            if (!props.showAllowAutoRefuelToggle || cmd.IntValue != 0) return RimText.Get("该建筑无法设置自动补充燃料。");
            refuel.allowAutoRefuel = cmd.BoolFlag;
            return null;
        }
        float capacity = props.fuelCapacity;
        // Single selection sends a native percentage step. The multi-selection
        // dialog sends an integer in fuel units, shared by all selected buildings.
        if (!props.targetFuelLevelConfigurable || !float.IsFinite(capacity) || capacity <= 0 ||
            cmd.IntValue < 0 || cmd.IntValue > (cmd.Label == FuelStep ? Increments : capacity))
            return RimText.Get("目标燃料量超出该建筑的可调范围。");
        refuel.TargetFuelLevel = cmd.Label == FuelStep ? (float)cmd.IntValue / Increments * capacity : cmd.IntValue;
        return null;
    }

    private static Building? Mirror(ThingComp comp) =>
        comp.parent is Building { Spawned: true } b && ReplicaClientManager.IsReplicaMap(b.Map) ? b : null;

    // The native dialog and menu call the setters synchronously on input.
    // Never turn spawn callbacks or a background refresh into player orders.
    private static bool FromInput => Event.current?.rawType is EventType.MouseUp or EventType.MouseDown
        or EventType.KeyDown or EventType.KeyUp;

    private sealed class Drag { internal float Fraction; }
    private static readonly ConditionalWeakTable<CompRefuelable, Drag> Pending = new();

    // The game may reconstruct the gizmo on every repaint. Carry the preview
    // across instances without writing a speculative value to the replica.
    [HarmonyPatch(typeof(Gizmo_SetFuelLevel), "Target", MethodType.Getter)]
    private static class Preview
    {
        private static void Postfix(CompRefuelable ___refuelable, bool ___draggingBar, ref float __result)
        {
            if (___draggingBar && Pending.TryGetValue(___refuelable, out var value)) __result = value.Fraction;
        }
    }

    [HarmonyPatch(typeof(Gizmo_SetFuelLevel), "Target", MethodType.Setter)]
    private static class Slide
    {
        private static bool Prefix(CompRefuelable ___refuelable, bool ___draggingBar, float __0)
        {
            if (Mirror(___refuelable) is not { } b) return true;
            // Target is assigned on every GUI pass, including layout and repaint.
            // Only publish a completed drag. Widgets.DraggableBar consumes the
            // original mouse event, so its rawType is the reliable release signal.
            if (___draggingBar)
            {
                if (Event.current is { rawType: EventType.MouseDown, button: 0 })
                    Pending.GetOrCreateValue(___refuelable);
                if (float.IsFinite(__0) && Pending.TryGetValue(___refuelable, out var pending))
                    pending.Fraction = Mathf.Clamp01(__0);
            }
            else if (Pending.TryGetValue(___refuelable, out var drag))
            {
                Pending.Remove(___refuelable);
                if (Event.current is { rawType: EventType.MouseUp, button: 0 })
                    ComponentBridge.Send(b, FuelStep, false, Mathf.RoundToInt(drag.Fraction * Increments));
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(Gizmo_SetFuelLevel), "ToggleAutoRefuel")]
    private static class AutoSingle
    {
        private static bool Prefix(CompRefuelable ___refuelable)
        {
            if (Mirror(___refuelable) is not { } b) return true;
            ComponentBridge.Send(b, Auto, !___refuelable.allowAutoRefuel, 0);
            return false;
        }
    }

    [HarmonyPatch(typeof(CompRefuelable), nameof(CompRefuelable.CompGetGizmosExtra))]
    private static class AutoGroup
    {
        private static void Postfix(CompRefuelable __instance, ref IEnumerable<Gizmo> __result)
        {
            if (Mirror(__instance) is { } b && __instance.Props.showAllowAutoRefuelToggle)
                __result = Project(__result, b, __instance);
        }

        private static IEnumerable<Gizmo> Project(IEnumerable<Gizmo> source, Building b, CompRefuelable comp)
        {
            foreach (var gizmo in source)
            {
                if (gizmo is Command_Toggle toggle && toggle.hotKey == KeyBindingDefOf.Command_ItemForbid)
                    toggle.toggleAction = () => ComponentBridge.Send(b, Auto, !comp.allowAutoRefuel, 0);
                yield return gizmo;
            }
        }
    }

    // Command_SetTargetFuelLevel's native dialog applies its chosen integer to
    // each refuelable. Readouts restore the backing field without using this API.
    [HarmonyPatch(typeof(CompRefuelable), nameof(CompRefuelable.TargetFuelLevel), MethodType.Setter)]
    private static class GroupTarget
    {
        private static bool Prefix(CompRefuelable __instance, float __0)
        {
            if (Mirror(__instance) is not { } b) return true;
            if (FromInput && float.IsFinite(__0) && __0 >= 0 && __0 <= __instance.Props.fuelCapacity && __0 == MathF.Truncate(__0))
                ComponentBridge.Send(b, Fuel, false, (int)__0);
            return false;
        }
    }

    [HarmonyPatch]
    private static class PowerLevel
    {
        private static MethodBase? TargetMethod() => Throttle.Value?.GetProperty("Step")?.SetMethod;
        private static bool Prepare() => Throttle.Value?.IsAssignableTo(typeof(ThingComp)) == true &&
            TargetMethod()?.GetParameters() is [{ ParameterType: var t }] && t == typeof(int);

        private static bool Prefix(ThingComp __instance, int __0)
        {
            if (Mirror(__instance) is not { } b) return true;
            if (FromInput) ComponentBridge.Send(b, Power, false, __0);
            return false;
        }
    }
}
