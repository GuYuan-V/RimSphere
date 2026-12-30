using System.Runtime.CompilerServices;
using RimSphere.Compat.Api;
using RimWorld;
using Verse;

namespace RimSphereLab;

// A separate game assembly discovered through the same public entry point as an
// add-on. Attach display-only test data without changing the vanilla door's Def.
public sealed class ExtensionProbe : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.localprobe.door";
    public string TargetModPackageId => "rimsphere.localprobe";
    internal static IBuildingSetting<CompForbiddable>? Setting;
    internal sealed class Status { public int Value, Writes, Updates; }
    internal static readonly ConditionalWeakTable<CompForbiddable, Status> States = new();

    public void Initialize(IRimSphereCompatHost host)
    {
        if (host is not IBuildingSettingsHost sdk) return;
        Setting = sdk.RegisterBuildingSetting<CompForbiddable>("display", 1, 0, 4,
            c => c.parent is Building_Door && States.TryGetValue(c, out var s) ? s.Value : -1,
            (c, value) =>
            {
                if (c.parent is not Building_Door || !States.TryGetValue(c, out var s)) return false;
                s.Writes++;
                s.Value = value;
                return true;
            },
            (c, value) =>
            {
                var state = States.GetOrCreateValue(c);
                state.Updates++;
                state.Value = value;
            });
    }
}

internal static partial class Trial
{
    private static int extensionStep;

    // Each checkpoint checks the actual component in that process. The marker
    // only orders checks, never transports a setting or invokes a remote setter.
    private static bool CheckExtension(Map map)
    {
        if (extensionStep == 2) return CheckHeaterExample(map) && CheckQuickSync(map);
        if (testDoor?.Map != map || testDoor.GetComp<CompForbiddable>() is not { } comp ||
            ExtensionProbe.Setting is not { } setting)
        {
            Finish("extension adapter or door component missing");
            return false;
        }
        var state = ExtensionProbe.States.GetOrCreateValue(comp);
        if (owner)
        {
            if (extensionStep == 0)
            {
                if (!setting.TryRequest(comp, 2) || state.Value != 2 || state.Writes != 1 || state.Updates != 0)
                    Finish("extension local authority failed");
                extensionStep++;
                return false;
            }
            if (!OpsSeen("extension-request") || state.Value != 3) return false;
            if (state.Writes != 2 || state.Updates != 0) { Finish("extension double execution"); return false; }
            OpsMark("extension-host-verified");
        }
        else if (extensionStep == 0)
        {
            if (state.Value != 2) return false;
            if (state.Updates != 1 || setting.TryRequest(comp, 5) || !setting.TryRequest(comp, 3) ||
                state.Value != 2 || state.Writes != 0) { Finish("extension optimistic or invalid edit"); return false; }
            extensionStep++;
            OpsMark("extension-request");
            return false;
        }
        else
        {
            if (!OpsSeen("extension-host-verified") || state.Value != 3) return false;
            if (state.Updates != 2 || state.Writes != 0) { Finish("extension replica side effect"); return false; }
            Log("OPS_EXTENSION_ROUNDTRIP");
        }
        extensionStep = 2;
        return CheckHeaterExample(map) && CheckQuickSync(map);
    }

    private static bool? heaterExampleRequested;
    private static bool heaterExampleClicked, heaterExampleDone;
    private static float heaterExampleTemperature;

    // Opt in through the requested package list. A missing assembly, XML patch
    // or adapter must fail the requested run instead of silently skipping it.
    private static bool CheckHeaterExample(Map map)
    {
        if (heaterExampleDone) return true;
        string list = Path.Combine(run, "workshop.txt");
        heaterExampleRequested ??= File.Exists(list) && File.ReadLines(list).Any(line =>
            line.Trim().Equals("rimsphere.example.buildingsetting", StringComparison.OrdinalIgnoreCase));
        if (!heaterExampleRequested.Value) return heaterExampleDone = true;

        var heater = owner ? opsHeater : OpsResolve(opsHeaterId) as Building;
        if (heater?.Map != map) return false;
        var marker = heater.AllComps.SingleOrDefault(c => c.GetType().FullName == "RimSphereExample.HeaterMarker");
        if (marker == null) { Finish("example not attached to heater"); return false; }
        const string initial = "检查标记　无标记", pending = "检查标记　待检查", done = "检查标记　已检查";
        string status = marker.CompInspectStringExtra();
        float temperature = heater.GetComp<CompTempControl>().TargetTemperature;
        if (!heaterExampleClicked)
        {
            if (!owner && (!OpsSeen("example-owner-pending") || status != pending)) return false;
            string expected = owner ? initial : pending;
            var button = heater.GetGizmos().OfType<Command_Action>().SingleOrDefault(g => g.defaultLabel == expected);
            if (status != expected || button == null || !button.Visible || button.Disabled)
            {
                Finish("example command unavailable " + status);
                return false;
            }
            heaterExampleTemperature = temperature;
            button.action();
            // The host changes immediately. The guest stays at pending until
            // the owner accepts and the result arrives in a component page.
            if (marker.CompInspectStringExtra() != pending)
            {
                Finish("heater example applied on wrong endpoint");
                return false;
            }
            heaterExampleClicked = true;
            OpsMark(owner ? "example-owner-pending" : "example-guest-request");
            return false;
        }
        if (!OpsSeen(owner ? "example-guest-request" : "example-owner-confirmed") || status != done) return false;
        if (Math.Abs(temperature - heaterExampleTemperature) > .01f ||
            !heater.GetGizmos().OfType<Command_Action>().Any(g => g.defaultLabel == done))
        {
            Finish("heater setting changed or example display stale");
            return false;
        }
        if (owner) OpsMark("example-owner-confirmed");
        Log("OPS_HEATER_EXAMPLE_ROUNDTRIP");
        heaterExampleDone = true;
        return true;
    }
}
