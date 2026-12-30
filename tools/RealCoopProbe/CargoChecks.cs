using HarmonyLib;
using RimWorld;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    private static bool checkCargo;
    private static Corpse? cargoBody;
    private static MinifiedThing? cargoPacked;

    // Only run inside the disposable -quicktest colony, before the guest joins.
    private static void PrepareCargo(Map map)
    {
        Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
        var origin = map.mapPawns.FreeColonistsSpawned.First().Position;
        var cells = GenRadial.RadialCellsAround(origin, 30, false)
            .Where(c => c.InBounds(map) && !c.Fogged(map) && c.Standable(map) && c.GetThingList(map).Count == 0)
            .Take(2).ToArray();
        var def = DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d => d.category == ThingCategory.Building &&
            d.minifiedDef != null && d.defName.Contains("Ammo", StringComparison.OrdinalIgnoreCase) &&
            d.defName.Contains("Crate", StringComparison.OrdinalIgnoreCase)) ?? ThingDefOf.Bed;
        var inner = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
        if (def.useHitPoints) inner.HitPoints = Math.Max(1, inner.MaxHitPoints / 2);
        cargoPacked = (MinifiedThing)ThingMaker.MakeThing(def.minifiedDef);
        cargoPacked.InnerThing = inner;
        GenSpawn.Spawn(cargoPacked, cells[0], map);
        cargoPacked.SetForbidden(true);

        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, null,
            PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false,
            forceNoGear: true));
        var hand = pawn.RaceProps.body.AllParts.First(part => part.def.defName == "Hand");
        pawn.health.hediffSet.hediffs.Add(HediffMaker.MakeHediff(HediffDefOf.MissingBodyPart, pawn, hand));
        pawn.health.hediffSet.DirtyCache();
        pawn.health.SetDead();
        cargoBody = (Corpse)ThingMaker.MakeThing(pawn.RaceProps.corpseDef);
        cargoBody.InnerPawn = pawn;
        GenSpawn.Spawn(cargoBody, cells[1], map);
        cargoBody.TryGetComp<CompRottable>().RotProgress = 113f;
        cargoBody.SetForbidden(true);
        File.WriteAllLines(FileFor("cargo-fixture"), [cargoPacked.thingIDNumber.ToString(), cargoBody.thingIDNumber.ToString(),
            cells[1].x.ToString(), cells[1].z.ToString(), def.defName, inner.Stuff?.defName ?? "", inner.HitPoints.ToString()]);
        Log("CARGO_FIXTURE " + def.defName);
    }

    // Verify cargo changes on the receiving map.
    private static void CheckCargo(Map map, long elapsed)
    {
        if (elapsed > (owner ? 120000 : 55000)) { Finish("cargo timeout stage=" + stage); return; }
        if (map != Find.CurrentMap || elapsed < 1500) return;
        if (owner)
        {
            if (stage == 0 && Seen("cargo-sent") && Matches(cargoBody!, false) && Matches(cargoPacked!, false))
            {
                Log("CARGO_GUEST_CHANGED_HOST");
                Advance("cargo-ack");
            }
            if (stage == 1 && Seen("cargo-return"))
            {
                var rot = cargoBody!.TryGetComp<CompRottable>();
                rot.RotProgress = rot.PropsRot.TicksToRotStart + 51;
                cargoBody.SetForbidden(true);
                cargoPacked!.SetForbidden(true);
                Advance("cargo-changed");
            }
            return;
        }
        if (AccessTools.Field(typeof(Viewer), "_buildingThings").GetValue(null) is true) return;
        var selector = Find.Selector;
        switch (stage)
        {
            case 0:
                var data = File.ReadAllLines(FileFor("cargo-fixture"));
                int packedId = int.Parse(data[0]), bodyId = int.Parse(data[1]);
                var cell = new IntVec3(int.Parse(data[2]), 0, int.Parse(data[3]));
                var sync = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaCargoSync", true)!;
                AccessTools.Method(sync, "MaterializeAt").Invoke(null, [map, cell]);
                var items = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver);
                cargoPacked = items.OfType<MinifiedThing>().SingleOrDefault(t => Viewer.TryGetRemoteId(t, out int id) && id == packedId);
                cargoBody = items.OfType<Corpse>().SingleOrDefault(t => Viewer.TryGetRemoteId(t, out int id) && id == bodyId);
                if (cargoBody == null || cargoPacked == null) return;
                var inner = cargoPacked.InnerThing;
                if (inner.def.defName != data[4] || (inner.Stuff?.defName ?? "") != data[5] || inner.Spawned ||
                    (inner.def.useHitPoints && inner.HitPoints != int.Parse(data[6]))) { Finish("packed mismatch"); return; }
                selector.ClearSelection();
                selector.Select(cargoPacked);
                if (selector.SingleSelectedThing != cargoPacked || !Matches(cargoPacked, true)) { Finish("packed selection failed"); return; }
                Log("CARGO_PACKED " + inner.def.defName);
                Advance("cargo-selected");
                break;
            case 1:
                selector.ClearSelection();
                selector.Select(cargoBody);
                if (selector.SingleSelectedThing != cargoBody || !Matches(cargoBody!, true) ||
                    !cargoBody!.InnerPawn.Dead || cargoBody.InnerPawn.IsColonist ||
                    !cargoBody.GetInspectTabs().Any(tab => tab is ITab_Pawn_Health) ||
                    !cargoBody.InnerPawn.health.hediffSet.hediffs.Any(h => h is Hediff_MissingPart && h.Part?.def.defName == "Hand"))
                { Finish("corpse selection or health mismatch"); return; }
                Log("CARGO_BODY");
                foreach (Thing thing in new Thing[] { cargoBody, cargoPacked! })
                {
                    var button = thing.GetGizmos().OfType<Command_Toggle>().Single(g => g.hotKey == KeyBindingDefOf.Command_ItemForbid);
                    if (button.Disabled) { Finish("cargo disabled"); return; }
                    button.toggleAction();
                    if (!Matches(thing, true)) { Finish("local-only mutation"); return; }
                }
                Advance("cargo-sent");
                break;
            case 2 when Seen("cargo-ack") && Matches(cargoBody!, false) && Matches(cargoPacked!, false):
                if (selector.SingleSelectedThing != cargoBody) { Finish("lost selected corpse"); return; }
                selector.ClearSelection();
                Advance("cargo-return");
                break;
            case 3 when Seen("cargo-changed") && Matches(cargoBody!, true) && Matches(cargoPacked!, true):
                var rot = cargoBody!.TryGetComp<CompRottable>();
                if (rot.Stage != RotStage.Rotting || rot.RotProgress < rot.PropsRot.TicksToRotStart + 51) return;
                selector.Select(cargoBody);
                if (selector.SingleSelectedThing != cargoBody) { Finish("lost persistent corpse"); return; }
                Log("CARGO_PERSISTED CARGO_FORBID_ROUNDTRIP");
                Finish("completed");
                break;
        }
    }
}
