using RimWorld;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    private static Building? opsCooler;
    private static int opsCoolerId, facilityStep;
    private static bool awaitingFacility;
    private static long facilityReport;

    // Expected degrees Celsius after each command. Alternate targets and keep
    // both pending at once so changing one device cannot silently reset the other.
    private static readonly (bool Heater, string Action, int Hot, int Cold, bool HotPending, bool ColdPending)[] FacilitySteps =
    [
        (true,  "RAISE",   31, 21, false, false),
        (false, "LOWER",   31, 11, false, false),
        (true,  "LOWER",   30, 11, false, false),
        (false, "RAISE",   30, 12, false, false),
        (true,  "PENDING", 30, 12, true,  false),
        (false, "PENDING", 30, 12, true,  true),
        (true,  "RESET",   21, 12, true,  true),
        (false, "RESET",   21, 21, true,  true),
        (true,  "CANCEL",  21, 21, false, true),
        (false, "CANCEL",  21, 21, false, false)
    ];

    private static void PrepareCooler(Map map, Func<ThingDef, IntVec3> spot)
    {
        opsCooler = (Building)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("Cooler"));
        opsCooler.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(opsCooler, spot(opsCooler.def), map, Rot4.North);
        opsHeater!.GetComp<CompTempControl>().TargetTemperature = 21f;
        opsCooler.GetComp<CompTempControl>().TargetTemperature = 21f;
        File.WriteAllText(OpsFile("cooler-id"), opsCooler.thingIDNumber.ToString());
    }

    private static void UseFacilityButton(Building device, bool heater, string action)
    {
        if (action is "PENDING" or "CANCEL")
        {
            var power = device.GetComp<CompFlickable>().CompGetGizmosExtra().OfType<Command_Toggle>()
                .Single(g => g.hotKey == KeyBindingDefOf.Command_TogglePower);
            if (!power.Visible || power.Disabled || power.isActive() != (action == "PENDING"))
                throw new InvalidDataException("unexpected power control on " + device.def.defName);
            power.toggleAction();
            return;
        }
        var key = action switch
        {
            "RAISE" => heater ? KeyBindingDefOf.Misc3 : KeyBindingDefOf.Misc2,
            "LOWER" => heater ? KeyBindingDefOf.Misc4 : KeyBindingDefOf.Misc5,
            "RESET" => KeyBindingDefOf.Misc1,
            _ => throw new InvalidDataException(action)
        };
        var temp = device.GetComp<CompTempControl>().CompGetGizmosExtra().OfType<Command_Action>()
            .Single(g => g.hotKey == key);
        if (!temp.Visible || temp.Disabled) throw new InvalidDataException("disabled temperature control " + action);
        temp.action();
    }

    private static bool CheckFacilities(Map map)
    {
        if (facilityStep == FacilitySteps.Length) return true;
        if (!owner && opsCoolerId == 0) opsCoolerId = int.Parse(File.ReadAllText(OpsFile("cooler-id")));
        var heater = owner ? opsHeater : OpsResolve(opsHeaterId) as Building;
        var cooler = owner ? opsCooler : OpsResolve(opsCoolerId) as Building;
        if (heater?.Map != map || cooler?.Map != map || heater.def.defName != "Heater" || cooler.def.defName != "Cooler")
            return false;
        bool Marked(Building b) => map.designationManager.DesignationOn(b, DesignationDefOf.Flick) != null;
        bool DeviceMatches(Building b, int target, bool pending)
        {
            var flick = b.GetComp<CompFlickable>();
            return b.Spawned && b.Faction == Faction.OfPlayer && flick.SwitchIsOn &&
                flick.WantsFlick() == pending && Marked(b) == pending &&
                MathF.Abs(b.GetComp<CompTempControl>().TargetTemperature - target) < .01f;
        }
        bool Matches(int index)
        {
            if (index < 0) return DeviceMatches(heater, 21, false) && DeviceMatches(cooler, 21, false);
            var expected = FacilitySteps[index];
            return DeviceMatches(heater, expected.Hot, expected.HotPending) &&
                DeviceMatches(cooler, expected.Cold, expected.ColdPending);
        }
        string Status(Building b) => $"{b.def.defName}={b.GetComp<CompTempControl>().TargetTemperature} " +
            $"on={b.GetComp<CompFlickable>().SwitchIsOn} wanted={b.GetComp<CompFlickable>().WantsFlick()} marked={Marked(b)}";

        var step = FacilitySteps[facilityStep];
        string action = (step.Heater ? "HEATER_" : "COOLER_") + step.Action;
        if (Now >= facilityReport)
        {
            Log($"OPS_FACILITY_WAIT {action} {Status(heater)} {Status(cooler)}");
            facilityReport = Now + 2000;
        }
        if (owner)
        {
            if (!OpsSeen("guest-" + action) || !Matches(facilityStep)) return false;
            OpsMark("host-" + action);
        }
        else if (!awaitingFacility)
        {
            if (!Matches(facilityStep - 1)) return false;
            UseFacilityButton(step.Heater ? heater : cooler, step.Heater, step.Action);
            if (!Matches(facilityStep - 1)) { Finish("local facility mutation " + action); return false; }
            OpsMark("guest-" + action);
            awaitingFacility = true;
            return false;
        }
        else
        {
            if (!OpsSeen("host-" + action) || !Matches(facilityStep)) return false;
            awaitingFacility = false;
        }
        Log($"OPS_ROUNDTRIP_{action} {Status(heater)} {Status(cooler)}");
        return ++facilityStep == FacilitySteps.Length;
    }
}
