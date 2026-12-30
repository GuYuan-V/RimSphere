using HarmonyLib;
using RimSphere.Client.Combat;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimSphereLab;

internal static partial class Trial
{
    private static IEnumerator<bool>? invaderRun;

    // An isolated quicktest, offline. Use the real host handler and job
    // tracker, following the pawns across ticks instead of forcing completion.
    private static IEnumerator<bool> SingleInvader(Map map)
    {
        const string attacker = "lab-attacker";
        var hosted = WarClientManager.GetHostedInvaders();
        var units = new List<Pawn>();
        var faction = Find.FactionManager.AllFactions.FirstOrDefault(f =>
            f.def.humanlikeFaction && !f.Hidden && f.HostileTo(Faction.OfPlayer)) ?? Faction.OfPirates;
        var resolve = AccessTools.Method(typeof(RemoteControlHost), "ResolveControllablePawns");
        var move = AccessTools.Method(typeof(RemoteControlHost), "ExecuteGotoCell");
        var recent = (System.Collections.IDictionary)AccessTools.Field(typeof(RemoteControlHost),
            "RecentCommanders").GetValue(null)!;
        RemoteCommandPacket Order(IntVec3 c, bool shift = false) => new()
        {
            Kind = RemoteCommandKind.GotoCell, SenderPlayerId = attacker, SenderName = attacker,
            PawnIds = units.Select(p => p.thingIDNumber).ToList(), BoolFlag = shift,
            ClickX = c.x + .5f, ClickZ = c.z + .5f
        };
        List<Pawn> Resolve(RemoteCommandPacket cmd) => (List<Pawn>)resolve.Invoke(null, [map, cmd, false])!;
        bool Empty(IntVec3 c) => c.InBounds(map) && !c.Fogged(map) && c.Standable(map) &&
            c.GetThingList(map).Count == 0;
        try
        {
            // Keep test combatants away from the friendly colony and weapons.
            var center = GenRadial.RadialCellsAround(singleOrigin, 48, false).Reverse()
                .First(c => Empty(c) && GenRadial.RadialCellsAround(c, 4, false).Count(Empty) >= 12);
            foreach (var cell in GenRadial.RadialCellsAround(center, 3, true).Where(Empty).Take(2).ToList())
            {
                var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Drifter, faction,
                    PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false));
                units.Add(p);
                hosted.Add(new ActiveInvaderRecord
                {
                    LocalThingId = p.thingIDNumber, AttackerPlayerId = attacker,
                    PawnUid = "lab_" + p.thingIDNumber, Drafted = true, FireAtWill = false
                });
                // SetGuestStatus drops equipment and inventory on capture.
                // Keep generated loot out of the later cargo checks.
                p.equipment?.DestroyAllEquipment();
                p.inventory?.innerContainer.ClearAndDestroyContents();
                GenSpawn.Spawn(p, cell, map);
                p.jobs.StopAll();
                if (units.Count == 1)
                {
                    // A forced job suppresses override checks. With no job
                    // RimWorld must evaluate SourceNode.TryGetPriority here.
                    p.jobs.CheckForJobOverride(float.MaxValue);
                    SingleAssert("INVADER_PRIORITY_FILTER", p.CurJob == null && p.jobs.jobQueue.Count == 0);
                }
                p.jobs.CheckForJobOverride(0f, ignoreQueue: false);
            }
            SingleAssert("INVADER_FINITE_WAIT", units.Count == 2 && units.All(p =>
                p.CurJobDef == JobDefOf.Wait && p.CurJob.expiryInterval > 0));
            var actor = units[0];
            bool fire = WarClientManager.SetInvaderFireAtWill(actor, true);
            var wait = actor.WorkTagIsDisabled(WorkTags.Violent) ? JobDefOf.Wait : JobDefOf.Wait_Combat;
            SingleAssert("INVADER_AUTO_FIRE", fire && actor.CurJobDef == wait && actor.CurJob.expiryInterval > 0);
            SingleAssert("INVADER_HOLD_FIRE", WarClientManager.SetInvaderFireAtWill(actor, false) &&
                actor.CurJobDef == JobDefOf.Wait && actor.CurJob.expiryInterval > 0);
            bool Reachable(IntVec3 c) => Empty(c) && units.All(p =>
                p.CanReach(c, PathEndMode.OnCell, Danger.Deadly));
            var goals = GenRadial.RadialCellsAround(center, 12, false).Where(Reachable);
            var first = goals.First(c => c.DistanceToSquared(center) >= 25);
            var second = goals.First(c => c.DistanceToSquared(first) >= 25 && c.DistanceToSquared(center) >= 16);
            var denied = Order(first);
            denied.SenderPlayerId = "lab-other";
            move.Invoke(null, [map, denied]);
            SingleAssert("INVADER_OTHER_DENIED", Resolve(denied).Count == 0 && units.All(p =>
                p.CurJobDef != JobDefOf.Goto && RemoteControlHost.GetRecentCommander(p.thingIDNumber) == null));
            move.Invoke(null, [map, Order(first)]);
            SingleAssert("INVADER_DISTINCT_DESTINATIONS", units.All(p => p.CurJobDef == JobDefOf.Goto &&
                p.CurJob.playerForced && RemoteControlHost.GetRecentCommander(p.thingIDNumber) == attacker) &&
                units.Select(p => p.CurJob.targetA.Cell).Distinct().Count() == 2);
            if (actor.CurJobDef != JobDefOf.Goto) yield break;
            IntVec3 prior = actor.CurJob.targetA.Cell;
            var queued = Order(second, true);
            queued.PawnIds = [actor.thingIDNumber];
            move.Invoke(null, [map, queued]);
            bool accepted = WarClientManager.SetInvaderDrafted(actor, true);
            actor.jobs.CheckForJobOverride(1f);
            SingleAssert("INVADER_DRAFT_RETRY_PRESERVES_QUEUE", accepted && actor.CurJobDef == JobDefOf.Goto &&
                actor.CurJob.targetA.Cell == prior && actor.jobs.jobQueue.Count == 1 &&
                actor.jobs.jobQueue[0].job.def == JobDefOf.Goto);
            if (actor.jobs.jobQueue.Count != 1) yield break;
            IntVec3 final = actor.jobs.jobQueue[0].job.targetA.Cell;
            long until = Now + 18000;
            bool firstReached = false;
            while (Now < until && actor.Spawned && actor.Position != final)
            {
                firstReached |= actor.Position == prior;
                Resume();
                yield return true;
            }
            SingleAssert("INVADER_WALK_BOTH", firstReached && actor.Position == final && actor.jobs.jobQueue.Count == 0);
            var before = WarClientManager.GetInvaderObservers(map, attacker);
            SingleAssert("INVADER_OBSERVERS", before.OwnedThingIds.Count == 2 && before.Observers.Count == 2);
            actor.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
            var after = WarClientManager.GetInvaderObservers(map, attacker);
            SingleAssert("INVADER_CAPTURE_DENY_CONTROL", actor.IsPrisoner && Resolve(queued).Count == 0 &&
                !WarClientManager.SetInvaderDrafted(actor, false) && !WarClientManager.SetInvaderFireAtWill(actor, true));
            SingleAssert("INVADER_CAPTURE_NO_VISION", !after.OwnedThingIds.Contains(actor.thingIDNumber) &&
                after.Observers.Count == 1 && WarClientManager.TryGetInvader(actor.thingIDNumber, out _));
        }
        finally
        {
            foreach (var p in units)
            {
                hosted.RemoveAll(r => r.LocalThingId == p.thingIDNumber && r.AttackerPlayerId == attacker);
                recent.Remove(p.thingIDNumber);
                if (p.IsPrisoner) p.guest.SetGuestStatus(null);
                if (p.Spawned) p.DeSpawn();
            }
        }
    }
}
