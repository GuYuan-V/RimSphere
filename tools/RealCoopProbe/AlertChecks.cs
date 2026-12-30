using HarmonyLib;
using RimWorld;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    private static bool checkAlerts;
    private static Thing? alertItem;
    private static Pawn? alertPawn;
    private static readonly string[] alertTypes =
        [nameof(Alert_NeedColonistBeds), "Alert_Deterioration", nameof(Alert_MajorOrExtremeBreakRisk)];

    private static void PrepareAlerts(Map map)
    {
        // No injected reports or target packets. Let the game's own alerts evaluate
        // an unroofed, damaged item, a colonist without a bed, and one in distress.
        alertPawn = map.mapPawns.FreeColonistsSpawned.First(p => !p.Downed && p.needs?.mood != null);
        var at = GenRadial.RadialCellsAround(alertPawn.Position, 32, false)
            .First(c => c.InBounds(map) && c.Standable(map) && !c.Roofed(map) && !c.Fogged(map)
                && c.GetThingList(map).Count == 0);
        alertItem = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.WoodLog), at, map);
        alertItem.HitPoints = 1;
        alertItem.SetForbidden(false);
        alertPawn.needs.mood.CurLevel = 0;
        Log($"ALERT_SETUP rate={SteadyEnvironmentEffects.FinalDeteriorationRate(alertItem)} mood={alertPawn.needs.mood.CurLevel}");
    }

    private static void CheckAlerts(Map map, long elapsed)
    {
        if (elapsed > (owner ? 115000 : 45000))
        { Finish("alert timeout " + stage + " " + string.Join("|", Viewer.SyncedHostAlerts.Select(a => a.Label))); return; }
        if (Find.CurrentMap != map) return;
        if (owner)
        {
            // The vanilla readout deliberately stays empty for the first 600
            // ticks. Run the disposable colony past that delay, including any
            // pause from the intro dialog or a readout change after repair.
            Resume();
            if (stage == 0)
            {
                alertPawn!.needs.mood.CurLevel = 0;
                var active = (List<Alert>)AccessTools.Field(typeof(AlertsReadout), "activeAlerts").GetValue(Find.Alerts)!;
                var alerts = alertTypes.Select(name => active.FirstOrDefault(a => a.Active && a.GetType().Name == name)).ToArray();
                if (alerts.Any(a => a == null))
                {
                    if (elapsed % 3000 < 55) Log("ALERT_WAIT " + string.Join(",", active.Select(a => a.GetType().Name)));
                    return;
                }
                // Only expected labels and IDs cross this test barrier. The observed
                // panel and its targets must be populated by the production connection.
                var bedless = map.mapPawns.FreeColonistsSpawned.Where(p => p.ownership.OwnedBed == null);
                File.WriteAllLines(FileFor("alert-expected"), [alerts[0]!.Label, alerts[1]!.Label, alerts[2]!.Label,
                    string.Join(",", bedless.Select(p => p.thingIDNumber)), alertItem!.thingIDNumber.ToString(), alertPawn.thingIDNumber.ToString()]);
                Log("ALERT_HOST_ACTIVE " + string.Join(",", alerts.Select(a => a!.Label)));
                Advance("alerts-ready");
            }
            else if (stage == 1 && Seen("alerts-observed"))
            {
                alertItem!.HitPoints = alertItem.MaxHitPoints;
                Advance("alerts-repaired");
            }
            return;
        }

        if (!Seen("alerts-ready") || elapsed < 1200) return;
        var expected = File.ReadAllLines(FileFor("alert-expected"));
        if (stage >= 3)
        {
            if (Seen("alerts-repaired") && !Viewer.SyncedHostAlerts.Any(a => a.Label == expected[1]))
            { Log("ALERT_REPAIRED"); Finish("completed"); }
            return;
        }
        var alert = Viewer.SyncedHostAlerts.FirstOrDefault(a => a.Label == expected[stage]);
        if (alert == null) return;
        var selector = Find.Selector;
        selector.ClearSelection();
        AccessTools.Method(WorkType("ReplicaAlertNavigation"), "Jump").Invoke(null, [map, alert]);
        if (selector.SingleSelectedThing is not Thing selected) return;
        if (selected.Map != map || !expected[stage + 3].Split(',').Any(s => ReferenceEquals(selected, OpsResolve(int.Parse(s)))))
        { Finish("incorrect target " + alertTypes[stage]); return; }
        Log($"ALERT_JUMP {alertTypes[stage]} {selected.def.defName}");
        if (stage == 2) Advance("alerts-observed");
        else stage++;
    }
}
