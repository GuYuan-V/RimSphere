using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimSphere.Transport;
using Verse;
using Verse.Sound;

namespace RimSphereLab;

internal static partial class Trial
{
    private static void CheckSingleMedia(Map map)
    {
        const string key = "offline-media-probe";
        bool registered = !ReplicaHostSampler.IsSamplingMap(map);
        try
        {
            if (registered)
                ReplicaHostSampler.OnStreamState(new ReplicaStreamStatePacket
                {
                    SettlementKey = key, ShouldStream = true, ViewerCount = 1, RequestSnapshot = false
                });
            var stream = AccessTools.Method(typeof(ReplicaHostSampler), "PresentationFor").Invoke(null, [map])!;
            var events = (List<MapDeltaEvent>)AccessTools.Field(stream.GetType(), "pending").GetValue(stream)!;
            var pawn = map.mapPawns.FreeColonistsSpawned.First(p => !p.Position.Fogged(map));
            int tick = Find.TickManager.TicksGame;
            var job = pawn.CurJob;
            int hitPoints = pawn.HitPoints;
            SingleStep("MEDIA_MAP_AUDIO", () =>
            {
                var shot = DefDatabase<SoundDef>.GetNamed("Shot_AssaultRifle");
                var info = SoundInfo.InMap(new TargetInfo(pawn.Position, map));
                int start = events.Count;
                shot.PlayOneShot(info);
                SingleAssert("MEDIA_SHOT_TRIGGER", events.Skip(start).Any(e =>
                    e.Kind == MapDeltaEventKind.SoundCue && e.DefName == shot.defName &&
                    e.CellX == pawn.Position.x && e.CellZ == pawn.Position.z));
                int count = events.Count;
                DefDatabase<SoundDef>.GetNamed("TinyBell").PlayOneShotOnCamera();
                SingleAssert("MEDIA_CAMERA_LOCAL_ONLY", events.Count == count);
                var allowed = AccessTools.Method(stream.GetType(), "Allowed");
                var fire = DefDatabase<SoundDef>.GetNamed("FireBurning");
                SingleAssert("MEDIA_LOOP_FILTER", allowed.Invoke(null, [fire, true]) is true &&
                    allowed.Invoke(null, [fire, false]) is false && allowed.Invoke(null, [shot, true]) is false);
            });
            SingleStep("MEDIA_ACTIONS", () =>
            {
                int start = events.Count;
                var target = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.Position != pawn.Position)
                    ?? map.mapPawns.AllPawnsSpawned.First(p => p.Position != pawn.Position);
                pawn.Drawer.Notify_MeleeAttackOn(target);
                SingleAssert("MEDIA_SWING_TRIGGER", events.Skip(start).Any(e =>
                    e.Kind == MapDeltaEventKind.PawnEffect && e.ThingId == pawn.thingIDNumber &&
                    e.Flags == (byte)ReplicaCue.Swing));
                var renderer = pawn.Drawer.renderer;
                var previous = renderer.CurAnimation;
                int previousStart = renderer.renderTree.animationStartTick;
                try
                {
                    // The base game has no AnimationDefs without DLC. Exercise the real
                    // renderer setter without registering or saving a new definition.
                    var def = new AnimationDef { defName = "ProbeSwing", durationTicks = 60 };
                    renderer.SetAnimation(def);
                    renderer.SetAnimation(null);
                    SingleAssert("MEDIA_ANIMATION_START_STOP", events.Skip(start).Any(e =>
                        e.Flags == (byte)ReplicaCue.Animation && e.DefName == def.defName) &&
                        events.Skip(start).Any(e => e.Flags == (byte)ReplicaCue.StopAnimation));
                }
                finally
                {
                    renderer.SetAnimation(previous);
                    renderer.renderTree.animationStartTick = previousStart;
                }
            });
            SingleStep("MEDIA_LOCAL_CLOCK", () =>
            {
                var clock = new ReplicaVisualClock();
                clock.Start(tick, 1, 1000);
                clock.Advance(50);
                double elapsed = clock.VisualTicks - tick;
                clock.Receive(tick, 0, 1050);
                clock.Advance(50);
                SingleAssert("MEDIA_ANIMATION_WITHOUT_SIMULATION", elapsed > 0 && clock.VisualDeltaTicks == 0 &&
                    Find.TickManager.TicksGame == tick && pawn.CurJob == job && pawn.HitPoints == hitPoints);
                var weapon = typeof(ReplicaClientManager).Assembly.GetType("RimSphere.Client.Replica.ReplicaWeaponVisuals", true)!;
                var kick = AccessTools.Method(weapon, "Kick");
                SingleAssert("MEDIA_WEAPON_RECOIL", kick.Invoke(null, [2f, 2f, 15f]) is float early && early > 0 &&
                    kick.Invoke(null, [30f, 2f, 15f]) is 0f);
            });
            SingleStep("MEDIA_LIMIT", () =>
            {
                var gate = new ReplicaCueBudget();
                var sample = new MapDeltaEvent { Kind = MapDeltaEventKind.SoundCue, DefName = "Shot_AssaultRifle", IntValue = tick };
                int accepted = 0;
                for (ushort i = 0; i < 80; i++)
                {
                    sample.CellX = i;
                    if (gate.Accept(sample, 1000, tick)) accepted++;
                    if (gate.Accept(sample, 1000, tick)) accepted++;
                }
                SingleAssert("MEDIA_RATE_LIMIT", accepted == ReplicaCueBudget.PerWindow &&
                    gate.Accept(sample, 1200, tick) && !gate.Accept(sample, 1201, tick));
            });
            SingleStep("COMBAT", () => CheckSingleCombat(map));
        }
        finally
        {
            if (registered) ReplicaHostSampler.OnStreamState(new ReplicaStreamStatePacket { SettlementKey = key });
        }
    }

}
