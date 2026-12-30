using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Transport;
using RimWorld;
using Verse;
using Verse.AI;
using Client = RimSphere.Client.RimSphereRuntime;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

// Run Probe.ps1 -CheckBattle -Network clean -BothWindows with the same mod list
// for each build. Files are only timing barriers and independent test oracles.
// The guest never spawns, moves, damages or removes a pawn.
internal static partial class Trial
{
    private static bool checkBattle, battleVerified, battleResumed;
    private static int battleStage, battleHits, battleStartTick, battleMoves, battleMaxRaid, battleMaxAllies;
    private static long battleAt, battleWindow, battleLastMotion, battleLastUdp, battleLastSkip;
    private static long battleSilent, battleMaxHostGap, battleNextReason;
    private static readonly List<long> battleFrameTimes = [], battleIntervals = [], battlePings = [];
    private static readonly Dictionary<int, bool> battleSides = [];
    private static readonly Dictionary<int, IntVec3> battlePositions = [];
    private static readonly Dictionary<int, Pawn> battleActors = [];
    private static readonly Dictionary<int, (int x, int z, int health, bool down)> battleExpected = [];
    private static Faction? battleEnemy, battleAlly;
    private static IntVec3 battleAidCell;
    private const string BattleWorld = "rimsphere-battle-19";
    [ThreadStatic] private static bool preparingBattle;
    private static string BattleFile(string key) => Path.Combine(run, "battle-" + key);
    private static bool BattleSeen(string key) => File.Exists(BattleFile(key));
    private static void BattleSignal(string key) => File.WriteAllText(BattleFile(key), "1");

    private static void InstallBattleProbe(Harmony patch)
    {
        if (owner)
        {
            patch.Patch(AccessTools.Method(typeof(Root_Play), nameof(Root_Play.SetupForQuickTestPlay)),
                prefix: new HarmonyMethod(typeof(Trial), nameof(BeginBattleWorld)),
                finalizer: new HarmonyMethod(typeof(Trial), nameof(EndBattleWorld)));
            patch.Patch(AccessTools.Method(typeof(GenText), nameof(GenText.RandomSeedString)),
                prefix: new HarmonyMethod(typeof(Trial), nameof(BattleWorldSeed)));
            patch.Patch(AccessTools.Method(typeof(Pawn), nameof(Pawn.PostApplyDamage)),
                postfix: new HarmonyMethod(typeof(Trial), nameof(BattleDamage)));
        }
        else
            patch.Patch(AccessTools.Method(typeof(ReplicaPlaybackClock), nameof(ReplicaPlaybackClock.Receive)),
                postfix: new HarmonyMethod(typeof(Trial), nameof(BattleMotion)));
    }

    private static void BeginBattleWorld()
    {
        Rand.PushState(18930);
        preparingBattle = true;
    }

    private static void EndBattleWorld()
    {
        if (!preparingBattle) return;
        preparingBattle = false;
        Rand.PopState();
    }

    private static bool BattleWorldSeed(ref string __result)
    {
        if (!preparingBattle) return true;
        __result = BattleWorld;
        return false;
    }

    private static void BattleDamage(Pawn __instance, DamageInfo __0, float __1)
    {
        if (__1 > 0 && __0.Instigator is Pawn attacker &&
            battleSides.TryGetValue(attacker.thingIDNumber, out bool hostile) &&
            battleSides.TryGetValue(__instance.thingIDNumber, out bool targetHostile) && hostile != targetHostile)
            battleHits++;
    }

    // Record each accepted update, including several delivered during one render
    // frame. Exclude the intentional pause and the first update on resume.
    private static void BattleMotion(ReplicaPlaybackClock __instance, bool __2)
    {
        if (battleWindow == 0 || !ReferenceEquals(__instance, Viewer.Playback)) return;
        if (__2) { battleLastMotion = 0; return; }
        if (battleLastMotion != 0)
        {
            battleIntervals.Add((long)__instance.LastIntervalMs);
            battleMaxHostGap = Math.Max(battleMaxHostGap, (long)__instance.HostIntervalMs);
            battleSilent = Math.Max(battleSilent, Now - battleLastMotion);
        }
        battleLastMotion = Now;
    }

    private static long BattleUdp => owner ? 0 : (long)(Metric(typeof(Viewer), "PreviewCount") ?? 0L);
    private static void BattleReport(long now)
    {
        static long P95(List<long> values)
        {
            if (values.Count == 0) return -1;
            values.Sort();
            return values[(values.Count * 95 - 1) / 100];
        }
        long udp = BattleUdp;
        if (battleWindow != 0 && now > battleWindow)
        {
            string motion = owner ? $" hits={battleHits}" :
                $" samples={battleIntervals.Count} gapP95Ms={P95(battleIntervals)} gapMaxMs={battleIntervals.LastOrDefault()} " +
                $"gaps500={battleIntervals.Count(i => i >= 500)} hostMaxMs={battleMaxHostGap} silentMaxMs={battleSilent} " +
                $"udp={udp - battleLastUdp} skipped={Viewer.SkippedFrames - battleLastSkip}";
            Log($"BATTLE_WINDOW stage={battleStage} ms={now - battleWindow} enemies={battleMaxRaid} allies={battleMaxAllies} " +
                $"moves={battleMoves} fps={battleFrameTimes.Count * 1000L / (now - battleWindow)} " +
                $"frameP95Ms={P95(battleFrameTimes)} frameMaxMs={battleFrameTimes.LastOrDefault()} " +
                $"rttP95Ms={P95(battlePings)} rttMaxMs={battlePings.LastOrDefault()}{motion}");
        }
        battleWindow = now;
        battleLastUdp = udp;
        battleLastSkip = Viewer.SkippedFrames;
        battleSilent = battleMaxHostGap = 0;
        battleMoves = battleMaxRaid = battleMaxAllies = 0;
        battleFrameTimes.Clear();
        battleIntervals.Clear();
        battlePings.Clear();
    }

    private static void BattlePhase(int value)
    {
        long now = Now;
        BattleReport(now);
        battleStage = value;
        battleAt = now;
        Log($"BATTLE_STAGE {value} ticks={Find.TickManager.TicksGame}");
    }

    private static IntVec3 BattleLane(Map map)
    {
        var home = map.mapPawns.FreeColonistsSpawned.First();
        var factions = Find.FactionManager.AllFactionsListForReading;
        Faction Side(params string[] defs) => defs.Select(d => factions.FirstOrDefault(f =>
            f.def.defName == d && !f.defeated)).First(f => f != null)!;
        battleEnemy = Side("TribeSavage", "TribeRough", "Pirate");
        battleAlly = Side("OutlanderCivil", "TribeCivil", "OutlanderRough");
        static void Relate(Faction a, Faction b, FactionRelationKind kind)
        {
            if (a.RelationKindWith(b) == kind) return;
            if (a.HasGoodwill && b.HasGoodwill)
                a.TryAffectGoodwillWith(b, kind == FactionRelationKind.Ally ? 200 : -200, false, false);
            else a.SetRelationDirect(b, kind, false);
            if (a.RelationKindWith(b) != kind) throw new InvalidOperationException("Battle faction relation failed");
        }
        Relate(battleAlly, Faction.OfPlayer, FactionRelationKind.Ally);
        Relate(battleEnemy, Faction.OfPlayer, FactionRelationKind.Hostile);
        Relate(battleEnemy, battleAlly, FactionRelationKind.Hostile);
        bool Clear(IntVec3 pos) => pos.InBounds(map) && !pos.CloseToEdge(map, 10) && pos.Standable(map) &&
            !pos.Fogged(map) && home.CanReach(pos, PathEndMode.OnCell, Danger.Deadly);
        // Same approach to the colony, with reinforcement between the two.
        foreach (int distance in new[] { 90, 75, 60 })
        for (int i = 0; i < 32; i++)
        {
            var angle = Math.PI * i / 16;
            IntVec3 At(int r) => map.Center + new IntVec3((int)(Math.Cos(angle) * r), 0, (int)(Math.Sin(angle) * r));
            if (!Clear(At(distance)) || !Clear(At(distance - 42))) continue;
            battleAidCell = At(distance - 42);
            return At(distance);
        }
        throw new InvalidOperationException("No reachable raid and aid lane");
    }

    private static void BattleIncident(Map map, IntVec3 cell, bool hostile)
    {
        var faction = hostile ? battleEnemy : battleAlly;
        var before = map.mapPawns.AllPawnsSpawned.ToHashSet();
        var incident = DefDatabase<IncidentDef>.GetNamed(hostile ? "RaidEnemy" : "RaidFriendly");
        int seed = hostile ? 18931 : 18932;
        Rand.PushState(seed);
        try
        {
            var parms = StorytellerUtility.DefaultParmsNow(incident.category, map);
            parms.faction = faction;
            parms.points = 10000f;
            parms.forced = true;
            parms.raidArrivalMode = PawnsArrivalModeDefOf.EdgeWalkIn;
            parms.raidStrategy = hostile ? RaidStrategyDefOf.ImmediateAttack : RaidStrategyDefOf.ImmediateAttackFriendly;
            parms.spawnCenter = cell;
            if (!incident.Worker.TryExecute(parms)) throw new InvalidOperationException(incident.defName);
        }
        finally { Rand.PopState(); }
        var troops = map.mapPawns.AllPawnsSpawned.Where(p => !before.Contains(p) && p.Faction == faction).ToArray();
        if (troops.Length == 0 || troops.Any(p => p.HostileTo(Faction.OfPlayer) != hostile))
            throw new InvalidOperationException("Invalid faction or no arrivals");
        foreach (var p in troops)
        {
            battleSides.Add(p.thingIDNumber, hostile);
            battleActors.Add(p.thingIDNumber, p);
        }
        Log($"BATTLE_WAVE {incident.defName} points=10000 seed={seed} faction={faction!.def.defName} count={troops.Length} at={cell}");
    }

    private static void BattlePublish(bool raid)
    {
        string key = raid ? "raid" : "allies";
        var members = battleSides.Where(pair => pair.Value == raid).Select(pair => pair.Key).ToArray();
        File.WriteAllLines(BattleFile(key + ".txt"), members.Select(i => i.ToString()));
        Log($"BATTLE_{key.ToUpperInvariant()} count={members.Length}");
        BattleSignal(key);
    }

    // Drive the host through the battle scenario.
    private static void BattleHost(Map map, long now)
    {
        long elapsed = now - battleAt;
        if (battleStage == 0) Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
        else if (battleStage != 4) Resume();
        switch (battleStage)
        {
            case 0 when BattleSeen("ready") && elapsed >= 3000:
                if (!map.IsPlayerHome || !ReplicaHostSampler.IsSamplingMap(map) ||
                    !Environment.GetCommandLineArgs().Contains("-quicktest"))
                    throw new InvalidOperationException("Expected sampled quicktest colony");
                var cell = BattleLane(map);
                Log($"BATTLE_WORLD seed={Find.World.info.seedString} tile={map.Tile.tileId} size={map.Size.x} raid={cell} aid={battleAidCell}");
                if (Find.World.info.seedString != BattleWorld) throw new InvalidOperationException("Unexpected quicktest world");
                File.WriteAllLines(BattleFile("focus"), [battleAidCell.x.ToString(), battleAidCell.z.ToString()]);
                CameraJumper.TryJump(battleAidCell, map);
                BattlePhase(1);
                BattleSignal("start");
                Resume();
                BattleIncident(map, cell, true);
                if (battleSides.Count < 79) BattleIncident(map, cell, true);
                if (battleSides.Count < 79) throw new InvalidOperationException("Raid under 79 pawns");
                BattlePublish(true);
                battleStartTick = Find.TickManager.TicksGame;
                break;
            case 1 when Find.TickManager.TicksGame - battleStartTick >= 240:
                BattlePhase(2);
                BattleSignal("reinforce");
                BattleIncident(map, battleAidCell, false);
                BattlePublish(false);
                break;
            case 2 when battleHits > 0:
                Log($"BATTLE_COMBAT hits={battleHits}");
                BattlePhase(3);
                BattleSignal("combat");
                break;
            case 3 when elapsed >= 12000:
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                BattlePhase(4);
                break;
            case 4:
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                if (!BattleSeen("pause"))
                {
                    var live = battleActors.Values.Where(p => p.Spawned && p.Map == map).ToArray();
                    File.WriteAllLines(BattleFile("snapshot"), live.Select(p =>
                        $"{p.thingIDNumber} {p.Position.x} {p.Position.z} {(int)(p.health.summaryHealth.SummaryHealthPercent * 100f)} {(p.Downed ? 1 : 0)}"));
                    File.WriteAllText(BattleFile("tick"), Find.TickManager.TicksGame.ToString());
                    Log($"BATTLE_FREEZE live={live.Length} down={live.Count(p => p.Downed)} hits={battleHits}");
                    BattleSignal("pause");
                }
                if (elapsed >= 3000 && (BattleSeen("matched") || elapsed >= 30000))
                {
                    BattlePhase(5);
                    Resume();
                    BattleSignal("resume");
                }
                break;
            case 5 when elapsed >= 26000:
                BattlePhase(6);
                BattleSignal("withdraw");
                // Controlled end to a repeatable load window. No natural victory
                // is assumed. Exit only surviving incident pawns on this map.
                foreach (var p in battleActors.Values)
                    if (p.Spawned && p.Map == map) p.ExitMap(false, Rot4.North);
                Log($"BATTLE_WITHDRAW live={battleActors.Values.Count(p => p.Spawned)} hits={battleHits}");
                break;
            case 6:
                if (now >= lastWalk + 500) { lastWalk = now; KeepWalking(map); }
                if (elapsed >= 12000 && !BattleSeen("complete"))
                {
                    BattleReport(now);
                    if (battleActors.Values.Any(p => p.Spawned && p.Map == map))
                        throw new InvalidOperationException("Host actors still on map");
                    Log($"BATTLE_COMPLETE hits={battleHits} survivorsOnMap=0 matched={BattleSeen("matched")}");
                    BattleSignal("complete");
                }
                break;
        }
    }

    private static void BattleLoad(bool raid)
    {
        string key = raid ? "raid" : "allies";
        if (!BattleSeen(key) || battleSides.ContainsValue(raid)) return;
        foreach (string id in File.ReadLines(BattleFile(key + ".txt"))) battleSides.Add(int.Parse(id), raid);
    }

    private static void BattleCompare(Map map, long now)
    {
        if (battleStartTick == 0)
        {
            battleStartTick = int.Parse(File.ReadAllText(BattleFile("tick")));
            foreach (string line in File.ReadLines(BattleFile("snapshot")))
            {
                var r = line.Split(' ').Select(int.Parse).ToArray();
                battleExpected.Add(r[0], (r[1], r[2], r[3], r[4] == 1));
            }
        }
        int missing = battleExpected.Count, extra = 0, wrongSide = 0, down = 0, hp = 0, pos = 0;
        foreach (var p in map.mapPawns.AllPawnsSpawned)
        {
            if (!Viewer.TryGetRemoteId(p, out int id) || !battleSides.TryGetValue(id, out bool hostile)) continue;
            if (!battleExpected.TryGetValue(id, out var expected)) { extra++; continue; }
            if (!Viewer.TryGetPuppetState(p, out var state)) continue;
            missing--;
            if (((state.Flags & 16) != 0) != hostile || p.HostileTo(Faction.OfPlayer) != hostile) wrongSide++;
            if (expected.down != p.Downed || ((state.Flags & 2) != 0) != expected.down) down++;
            if (Math.Abs(state.HealthPercent - expected.health) > 1) hp++;
            // Position is floored from the host's interpolated draw point.
            if (Math.Abs(expected.x - p.Position.x) > 1 || Math.Abs(expected.z - p.Position.z) > 1) pos++;
        }
        bool clock = Viewer.HostSpeed == TimeSpeed.Paused && Viewer.SyncedHostTicksGame == battleStartTick;
        bool matched = clock && battleExpected.Count > 0 && missing == 0 && extra + wrongSide + down + hp + pos == 0;
        if (matched || now >= battleNextReason)
        {
            Log($"BATTLE_COMPARE ms={now - battleAt} clock={clock} ticks={Viewer.SyncedHostTicksGame}/{battleStartTick} " +
                $"expected={battleExpected.Count} missing={missing} extra={extra} side={wrongSide} down={down} hp={hp} pos={pos}");
            battleNextReason = now + 2000;
        }
        if (!matched) return;
        Log($"BATTLE_PAUSED tick={battleStartTick} count={battleExpected.Count} ms={now - battleAt}");
        battleVerified = true;
        BattleSignal("matched");
    }

    private static int battleSeenRaid, battleSeenAid, battleAfterSteps;
    private static bool battleMoving;
    private static void BattleGuest(Map map, long now)
    {
        if (battleStage == 0 && now - entered >= 3000 && !BattleSeen("ready"))
        {
            BattleSignal("ready");
            Log("BATTLE_JOINED");
        }
        if (battleStage < 1 && BattleSeen("start"))
        {
            var pos = File.ReadAllLines(BattleFile("focus")).Select(int.Parse).ToArray();
            CameraJumper.TryJump(new IntVec3(pos[0], 0, pos[1]), map);
            BattlePhase(1);
        }
        if (battleStage < 2 && BattleSeen("reinforce")) BattlePhase(2);
        if (battleStage < 3 && BattleSeen("combat")) BattlePhase(3);
        if (battleStage < 4 && BattleSeen("pause")) BattlePhase(4);
        if (battleStage == 4 && !battleVerified) BattleCompare(map, now);
        if (battleStage < 5 && BattleSeen("resume")) BattlePhase(5);
        if (battleStage == 5 && Viewer.HostSpeed == TimeSpeed.Normal && Viewer.SyncedHostTicksGame > battleStartTick &&
            battleMoves > 0) battleResumed = true;
        if (battleStage < 6 && BattleSeen("withdraw"))
        {
            BattlePhase(6);
            battleAfterSteps = steps;
        }
        if (battleStage != 6 || !BattleSeen("complete")) return;
        if (battleMaxRaid + battleMaxAllies != 0 && now - battleAt < 30000) return;
        BattleReport(now);
        int residual = map.mapPawns.AllPawnsSpawned.Count(p =>
            Viewer.TryGetRemoteId(p, out int id) && battleSides.ContainsKey(id));
        Log($"BATTLE_RESULT peakEnemies={battleSeenRaid} peakAllies={battleSeenAid} moved={battleMoving} " +
            $"paused={battleVerified} resumed={battleResumed} residual={residual} homeSteps={steps - battleAfterSteps}");
        if (battleSeenRaid < 79 || battleSeenAid == 0 || !battleVerified || !battleMoving || !battleResumed ||
            residual != 0 || steps <= battleAfterSteps)
        { Finish("battle convergence failed"); return; }
        Log("BATTLE_CONVERGED");
        Log("BATTLE_COMPLETE");
        Finish("completed");
    }

    private static void CheckBattle(Map map, long now)
    {
        if (battleWindow == 0) BattlePhase(0);
        if (!owner) { BattleLoad(true); BattleLoad(false); }
        int raid = 0, allies = 0;
        foreach (var p in map.mapPawns.AllPawnsSpawned)
        {
            int id = p.thingIDNumber;
            if (!owner && !Viewer.TryGetRemoteId(p, out id)) continue;
            if (!battleSides.TryGetValue(id, out bool hostile)) continue;
            if (hostile) raid++; else allies++;
            if (battlePositions.TryGetValue(id, out var pos) && p.Position != pos) battleMoves++;
            battlePositions[id] = p.Position;
        }
        battleMaxRaid = Math.Max(battleMaxRaid, raid);
        battleMaxAllies = Math.Max(battleMaxAllies, allies);
        battleSeenRaid = Math.Max(battleSeenRaid, raid);
        battleSeenAid = Math.Max(battleSeenAid, allies);
        if (battleStage is >= 1 and <= 3 && battleMoves > 0) battleMoving = true;
        battlePings.Add(Client.Transport.PingMs);
        if (!owner && battleLastMotion != 0 && Viewer.HostSpeed != TimeSpeed.Paused)
            battleSilent = Math.Max(battleSilent, now - battleLastMotion);
        if (now - battleWindow >= 5000) BattleReport(now);
        if (now - battleAt > 65000)
        { Finish($"battle timed out stage={battleStage} hits={battleHits}"); return; }
        if (owner) BattleHost(map, now);
        else BattleGuest(map, now);
    }
}
