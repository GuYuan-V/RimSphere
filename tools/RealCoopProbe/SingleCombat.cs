using System.Collections;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    // Heavily forested quicktest maps may not contain a single naturally
    // empty lane or pad. Prepare terrain only in the disposable test world.
    private static bool CanPrepareGround(Map map, IntVec3 c) =>
        c.InBounds(map) && !c.Fogged(map) && !c.Roofed(map) &&
        c.GetThingList(map).All(t => t is Plant);

    private static void PrepareGround(Map map, IEnumerable<IntVec3> cells)
    {
        if (!checkSingle || map != singleHome || !Environment.GetCommandLineArgs().Contains("-quicktest"))
            throw new InvalidOperationException("Ground preparation requires the isolated quicktest.");
        var area = cells.ToArray();
        if (!area.All(c => CanPrepareGround(map, c))) throw new InvalidOperationException("Occupied test area.");
        foreach (var c in area)
        {
            foreach (var tree in c.GetThingList(map).OfType<Plant>().ToArray()) tree.Destroy(DestroyMode.Vanish);
            map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
        }
    }

    // Only the private -quicktest map. No raid, explosions, world ticks or orders
    // to real colonists. The only thing advanced manually is our own projectile.
    private static void CheckSingleCombat(Map map)
    {
        if (!checkSingle || !Environment.GetCommandLineArgs().Contains("-quicktest") ||
            map != singleHome || !map.IsPlayerHome || !ReplicaHostSampler.IsSamplingMap(map))
            throw new InvalidOperationException("Combat probe requires an isolated sampled home map.");

        var others = map.mapPawns.AllPawnsSpawned.ToDictionary(p => p, p => p.health.summaryHealth.SummaryHealthPercent);
        int tick = Find.TickManager.TicksGame;
        bool Empty(IntVec3 c) => c.InBounds(map) && !c.Fogged(map) && c.Standable(map) && !c.Roofed(map) &&
            c.GetThingList(map).Count == 0;
        IEnumerable<IntVec3> Lane(IntVec3 c) => Enumerable.Range(0, 8).Select(i => c + new IntVec3(i, 0, 0));
        var origin = map.AllCells.First(c => !c.CloseToEdge(map, 12) &&
            Lane(c).All(x => CanPrepareGround(map, x)) &&
            others.Keys.All(p => p.Position.DistanceToSquared(c) > 400));
        PrepareGround(map, Lane(origin));
        if (!Lane(origin).All(Empty)) throw new InvalidOperationException("Obstructed test lane.");
        Log($"COMBAT_LANE origin={origin} clear=8");
        var end = origin + new IntVec3(7, 0, 0);
        var shooter = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
        var dummy = PawnGenerator.GeneratePawn(DefDatabase<PawnKindDef>.GetNamed("Muffalo"));
        try
        {
            GenSpawn.Spawn(shooter, origin, map);
            GenSpawn.Spawn(dummy, end, map);
            var comp = shooter.AllComps.FirstOrDefault(c => c.GetType().FullName == "CombatExtended.CompSuppressable");
            if (comp != null) SingleStep("COMBAT_SUPPRESSION", () => CheckProbeSuppression(map, shooter, comp));
            else Log("SINGLE SKIP COMBAT_CE_SUPPRESSION no CompSuppressable on temporary pawn");
            SingleStep("COMBAT_TURRET", () => CheckProbeTurret(map, dummy));
            var rifle = DefDatabase<ThingDef>.GetNamed("Gun_AssaultRifle");
            if (rifle.Verbs.Any(v => v.defaultProjectile is { } round && typeof(Bullet).IsAssignableFrom(round.thingClass)
                && round.projectile.explosionRadius <= 0 && round.projectile.damageDef == DamageDefOf.Bullet))
                SingleStep("COMBAT_SHOT", () => CheckProbeShot(map, shooter, dummy));
            else Log("SINGLE SKIP COMBAT_VANILLA_SHOT rifle uses a different projectile system");
            if (!dummy.Dead) SingleStep("COMBAT_LETHAL", () => CheckProbeLethalHit(map, shooter, dummy));
        }
        finally
        {
            if (dummy.Corpse is { Spawned: true } corpse) corpse.Destroy(DestroyMode.Vanish);
            if (dummy.Spawned) dummy.DeSpawn();
            if (shooter.Spawned) shooter.DeSpawn();
            SingleAssert("COMBAT_FIXTURE_ISOLATED", Find.TickManager.TicksGame == tick &&
                others.All(pair => pair.Key.Spawned && pair.Key.Map == map &&
                    pair.Key.health.summaryHealth.SummaryHealthPercent == pair.Value));
        }
    }

    private static ReplicaDeltaBatchPacket ReadCombatFrame(Map map, int offset)
    {
        var sessions = (IDictionary)AccessTools.Field(typeof(ReplicaHostSampler), "SessionsByMap").GetValue(null)!;
        var session = sessions[map]!;
        var sampler = AccessTools.Field(session.GetType(), "Shots").GetValue(session)!;
        var frame = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "offline-media-probe", Sequence = (uint)offset, HostTimeSpeed = 1,
            HostTicksGame = Find.TickManager.TicksGame + offset, HostFrameMs = 1000 + offset * 17
        };
        AccessTools.Method(sampler.GetType(), "Flush").Invoke(sampler, [map, frame]);
        return (ReplicaDeltaBatchPacket)PacketRegistry.DeserializePayload(frame.Type, PacketRegistry.SerializePayload(frame));
    }

    // Also exercise this hook when a combat mod replaces the rifle's projectile.
    private static void CheckProbeLethalHit(Map map, Pawn shooter, Pawn dummy)
    {
        var cell = dummy.Position;
        int id = dummy.thingIDNumber;
        var result = dummy.TakeDamage(new DamageInfo(DamageDefOf.Cut, 1000f, 100f, -1f,
            shooter, dummy.RaceProps.body.corePart));
        bool Match(CombatVisualEvent e) => e.Kind == CombatVisualKind.DamagePulse && e.SourceThingId == id;
        var last = ReadCombatFrame(map, 20);
        SingleAssert("COMBAT_LETHAL_DAMAGE_PULSE", dummy.Dead && !dummy.Spawned &&
            last.CombatVisuals.Any(e => Match(e) && e.Value == result.totalDamageDealt &&
                (int)e.TargetX == cell.x && (int)e.TargetZ == cell.z));
        SingleAssert("COMBAT_NO_STALE_DAMAGE", !ReadCombatFrame(map, 21).CombatVisuals.Any(Match));
    }

    private static void CheckProbeShot(Map map, Pawn shooter, Pawn dummy)
    {
        var rifle = (ThingWithComps)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("Gun_AssaultRifle"));
        if (shooter.equipment.Primary is { } generated) shooter.equipment.Remove(generated);
        shooter.equipment.AddEquipment(rifle);
        var round = rifle.TryGetComp<CompEquippable>().PrimaryVerb.verbProps.defaultProjectile;
        if (round == null || !typeof(Bullet).IsAssignableFrom(round.thingClass) ||
            round.projectile.explosionRadius > 0 || round.projectile.damageDef != DamageDefOf.Bullet)
        {
            throw new InvalidOperationException("Unexpected projectile on equipped assault rifle.");
        }

        var shot = (Projectile)GenSpawn.Spawn(ThingMaker.MakeThing(round), shooter.Position, map);
        var before = dummy.health.hediffSet.hediffs.OfType<Hediff_Injury>().Sum(i => i.Severity);
        var target = dummy.Position;
        try
        {
            shot.Launch(shooter, dummy, dummy, ProjectileHitFlags.IntendedTarget, true, rifle);
            var advance = AccessTools.Method(typeof(Projectile), "TickInterval", [typeof(int)]);
            // Sample before the first movement, then require a real flight and
            // exactly one recoil even when the launch frame is stationary.
            var idle = ReadCombatFrame(map, 1);
            SingleAssert("COMBAT_LAUNCH_STILL", !idle.CombatVisuals.Any(e => e.Kind == CombatVisualKind.ProjectileFlight));
            advance.Invoke(shot, [2]);
            var flight = ReadCombatFrame(map, 2);
            Log($"RIFLE_SAMPLE spawned={shot.Spawned} shooter={shot.Launcher == shooter} " +
                $"from={shooter.Position} to={target} at={(shot.Spawned ? shot.ExactPosition.ToString() : "gone")} " +
                $"speed={round.projectile.speed} marks=" + string.Join(",", flight.CombatVisuals.Select(e =>
                    $"{e.Kind} {e.StartX:F2}/{e.TargetX:F2} dt={e.DurationTicks}")));
            SingleAssert("COMBAT_RIFLE_FLIGHT", shot.Spawned && shot.Launcher == shooter &&
                flight.CombatVisuals.Any(e => e.Kind == CombatVisualKind.ProjectileFlight &&
                    e.StartX >= shooter.Position.x && e.StartX < shooter.Position.x + 1 &&
                    e.TargetX > e.StartX && e.TargetX < target.x && e.DurationTicks == 2));
            for (int i = 0; i < 90 && shot.Spawned; i++) advance.Invoke(shot, [1]);
            var impact = ReadCombatFrame(map, 3);
            SingleAssert("COMBAT_RIFLE_IMPACT", !shot.Spawned && impact.CombatVisuals.Any(e =>
                e.Kind == CombatVisualKind.ProjectileImpact && (int)e.TargetX == target.x && (int)e.TargetZ == target.z));
            SingleAssert("COMBAT_TARGET_INJURED", dummy.Dead ||
                dummy.health.hediffSet.hediffs.OfType<Hediff_Injury>().Sum(i => i.Severity) > before);
            bool HitDummy(CombatVisualEvent e) => e.Kind == CombatVisualKind.DamagePulse &&
                e.SourceThingId == dummy.thingIDNumber && e.Value >= 0.5f &&
                (int)e.TargetX == target.x && (int)e.TargetZ == target.z;
            SingleAssert("COMBAT_RIFLE_DAMAGE_PULSE", impact.CombatVisuals.Any(HitDummy));
            var timeline = new ReplicaCombatTimeline();
            timeline.Receive(flight, flight.HostFrameMs);
            timeline.Receive(impact, impact.HostFrameMs);
            timeline.Advance(impact.HostFrameMs, 17);
            SingleAssert("COMBAT_REPLICA_CONTACT", timeline.Marks.Any(m => m.Fx.IsContact));
            var fx = AccessTools.Method(typeof(ReplicaHostSampler), "PresentationFor").Invoke(null, [map])!;
            var pending = (List<MapDeltaEvent>)AccessTools.Field(fx.GetType(), "pending").GetValue(fx)!;
            SingleAssert("COMBAT_RIFLE_RECOIL_EVENT", pending.Count(e => e.Kind == MapDeltaEventKind.PawnEffect &&
                e.Flags == (byte)ReplicaCue.Fire && e.ThingId == shooter.thingIDNumber) == 1);

            if (dummy.Dead)
            {
                SingleAssert("COMBAT_LETHAL_DAMAGE_PULSE", !dummy.Spawned && impact.CombatVisuals.Any(HitDummy));
                SingleAssert("COMBAT_NO_STALE_DAMAGE", !ReadCombatFrame(map, 4).CombatVisuals.Any(HitDummy));
            }
        }
        finally { if (shot.Spawned) shot.Destroy(DestroyMode.Vanish); }
    }

    private static void CheckProbeTurret(Map map, Pawn dummy)
    {
        var def = DefDatabase<ThingDef>.GetNamed("Turret_Mortar");
        var cell = map.AllCells.First(c => !c.CloseToEdge(map, 6) && c.DistanceToSquared(dummy.Position) is > 1600 and < 8100 &&
            GenAdj.OccupiedRect(c, Rot4.North, def.size).All(p => CanPrepareGround(map, p)));
        var footprint = GenAdj.OccupiedRect(cell, Rot4.North, def.size);
        PrepareGround(map, footprint);
        if (!footprint.All(p => p.Standable(map) && p.GetThingList(map).Count == 0))
            throw new InvalidOperationException("Obstructed test turret.");
        var mortar = (Building_Turret)ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.Steel : null);
        mortar.SetFactionDirect(Faction.OfPlayer);
        // The mortar remains unmanned and unloaded. Exercise target setting only.
        GenSpawn.Spawn(mortar, cell, map, Rot4.North);
        try
        {
            var type = typeof(ReplicaHostSampler).Assembly.GetType("RimSphere.Client.Compat.TurretSync", true)!;
            var execute = AccessTools.Method(type, "Execute");
            ReplicaTurrets.Row Row()
            {
                var data = (ReplicaTurrets)AccessTools.Method(type, "Capture").Invoke(null, [map, true])!;
                var frame = new ReplicaDeltaBatchPacket { Turrets = data };
                var wire = (ReplicaDeltaBatchPacket)PacketRegistry.DeserializePayload(frame.Type, PacketRegistry.SerializePayload(frame));
                return wire.Turrets!.Rows.Single(r => r.Id == mortar.thingIDNumber);
            }
            var request = new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.EditTurret, DefName = def.defName, Label = "target",
                ClickedThingIds = [mortar.thingIDNumber, dummy.thingIDNumber]
            };
            SingleAssert("COMBAT_TURRET_CAPTURE", Row().Flags.HasFlag(ReplicaTurrets.Status.CanForce));
            string? error = (string?)execute.Invoke(null, [map, request]);
            if (error != null) Log("TURRET_TARGET_REJECTED " + error);
            SingleAssert("COMBAT_TURRET_TARGET", error == null && mortar.ForcedTarget.Thing == dummy &&
                Row().Forced.ThingId == dummy.thingIDNumber);
            if (error != null) return;
            request.Label = "clear";
            request.ClickedThingIds = [mortar.thingIDNumber];
            request.IntValue = dummy.thingIDNumber;
            error = (string?)execute.Invoke(null, [map, request]);
            if (error != null) Log("TURRET_CLEAR_REJECTED " + error);
            SingleAssert("COMBAT_TURRET_CLEAR", error == null && !mortar.ForcedTarget.IsValid && Row().Forced.PackedCell == 0);
        }
        finally { if (mortar.Spawned) mortar.Destroy(DestroyMode.Vanish); }
    }

    private static void CheckProbeSuppression(Map map, Pawn shooter, ThingComp comp)
    {
        // Test exporting CE's actual component, not a simulated hit or job change.
        var amount = AccessTools.Field(comp.GetType(), "currentSuppression");
        var active = AccessTools.Field(comp.GetType(), "isSuppressed");
        object? oldAmount = amount.GetValue(comp), oldActive = active.GetValue(comp);
        try
        {
            amount.SetValue(comp, 1.5f);
            active.SetValue(comp, false);
            var type = typeof(ReplicaHostSampler).Assembly.GetType("RimSphere.Client.Compat.CombatExtendedSuppression", true)!;
            var result = (ReplicaSuppression?)AccessTools.Method(type, "Capture").Invoke(null, [map, true]);
            SingleAssert("COMBAT_CE_COMPONENT_READ", result?.Rows.Any(r => r.PawnId == shooter.thingIDNumber &&
                r.Amount10 == 15 && !r.Suppressed) == true);
        }
        finally { amount.SetValue(comp, oldAmount); active.SetValue(comp, oldActive); }
    }
}
