using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimSphereLab;

internal static partial class Trial
{
    private static IEnumerator<bool>? constructionRun;

    private static bool TickSingleConstruction(Map map)
    {
        try
        {
            constructionRun ??= SingleConstruction(map);
            if (constructionRun.MoveNext()) return true;
        }
        catch (Exception ex)
        {
            Log($"SINGLE_EXCEPTION CONSTRUCTION {ex.GetBaseException()}");
            SingleAssert("CONSTRUCTION", false);
        }
        constructionRun?.Dispose();
        constructionRun = null;
        return false;
    }

    // Isolated quicktest. Seed only the materials and job, then leave all
    // work, reservations and job cleanup to RimWorld's ordinary ticks.
    private static IEnumerator<bool> SingleConstruction(Map map)
    {
        if (!checkSingle || map != singleHome || !map.IsPlayerHome || Find.CurrentMap != map ||
            !Environment.GetCommandLineArgs().Contains("-quicktest"))
            throw new InvalidOperationException("Construction probe needs an isolated home map.");

        var cell = SingleCell(map, 2, requireWallSupport: true);
        var builder = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist,
            Faction.OfPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false,
            fixedBiologicalAge: 30f, validatorPostGear: p => !p.WorkTypeIsDisabled(WorkTypeDefOf.Construction)));
        var wall = DefDatabase<ThingDef>.GetNamed("Wall");
        Frame? frame = null;
        Blueprint? blueprint = null;
        try
        {
            GenSpawn.Spawn(builder, cell + IntVec3.East, map);
            builder.skills.GetSkill(SkillDefOf.Construction).Level = 20;
            builder.workSettings.SetPriority(WorkTypeDefOf.Construction, 1);
            blueprint = GenConstruct.PlaceBlueprintForBuild(wall, cell, map, Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog);
            // The guest clicked Cancel while the object still had its blueprint ID.
            var request = new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.DesignateOrder, DefName = "CancelThing",
                PackedCells = [RemoteCommandPacket.PackCell(cell.x, cell.z)],
                ClickedThingIds = [blueprint.thingIDNumber]
            };
            var payload = PacketRegistry.SerializePayload(request);
            if (!blueprint.TryReplaceWithSolidThing(builder, out var created, out _) || created is not Frame made)
                throw new InvalidOperationException("Blueprint did not transition to a frame.");
            frame = made;
            foreach (var cost in frame.TotalMaterialCost())
            {
                var supplies = ThingMaker.MakeThing(cost.thingDef);
                supplies.stackCount = cost.count;
                if (!frame.resourceContainer.TryAdd(supplies)) throw new InvalidOperationException("Frame rejected materials.");
            }
            var job = JobMaker.MakeJob(JobDefOf.FinishFrame, frame);
            bool started = builder.jobs.TryTakeOrderedJob(job);
            int startTick = Find.TickManager.TicksGame;
            long limit = Now + 12000;
            while (started && frame.Spawned && frame.workDone <= 0 && Now < limit)
            {
                Resume();
                yield return true;
            }
            int cancelTick = Find.TickManager.TicksGame;
            float work = frame.workDone;
            bool building = started && frame.Spawned && work > 0 && frame.WorkLeft > 0 && cancelTick > startTick &&
                builder.CurJobDef == JobDefOf.FinishFrame && builder.CurJob.targetA.Thing == frame;
            Log($"BUILD_FRAME active={building} job={builder.CurJobDef?.defName} ticks={cancelTick - startTick} work={work}/{frame.WorkToBuild}");
            SingleAssert("BUILD_FRAME_IN_PROGRESS", building);
            if (!building) yield break;

            var decoded = (RemoteCommandPacket)PacketRegistry.DeserializePayload(request.Type, payload);
            bool accepted = AccessTools.Method(typeof(RemoteControlHost), "ApplyWorkOrder")
                .Invoke(null, [map, cell, decoded, new Designator_Cancel()]) is true;
            SingleAssert("BUILD_FRAME_CANCEL_ORIGINAL_ID", accepted && frame.Destroyed && !frame.Spawned);
            // Do not end the job ourselves. A successful acceptance must also
            // stop the active builder without recreating the wall or frame.
            bool clear = true;
            limit = Now + 30000;
            while (Find.TickManager.TicksGame - cancelTick < 180 && Now < limit)
            {
                Resume();
                yield return true;
                clear &= frame.workDone <= work && !cell.GetThingList(map).Any(t =>
                    t is Frame or Blueprint || t.def == wall);
            }
            int elapsed = Find.TickManager.TicksGame - cancelTick;
            Log($"BUILD_FRAME after={elapsed} job={builder.CurJobDef?.defName} work={frame.workDone} clear={clear}");
            SingleAssert("BUILD_FRAME_STOPPED", elapsed >= 180 && builder.Spawned && !builder.Dead &&
                builder.CurJob?.targetA.Thing != frame &&
                !builder.jobs.jobQueue.Any(q => q.job.targetA.Thing == frame));
            SingleAssert("BUILD_FRAME_NOT_REBUILT", elapsed >= 180 && clear && frame.Destroyed);
        }
        finally
        {
            if (frame?.Spawned == true) frame.Destroy(DestroyMode.Cancel);
            if (blueprint?.Spawned == true) blueprint.Destroy(DestroyMode.Cancel);
            if (builder.Spawned) builder.DeSpawn();
        }
    }
}
