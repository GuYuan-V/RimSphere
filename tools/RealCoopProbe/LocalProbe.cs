using HarmonyLib;
using RimSphere.Client;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Client = RimSphere.Client.RimSphereRuntime;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

public sealed class LocalProbe : Mod
{
    public LocalProbe(ModContentPack content) : base(content)
    {
        bool owner = Environment.GetCommandLineArgs().Contains("-CoopLabOwner");
        bool friend = Environment.GetCommandLineArgs().Contains("-CoopLabFriend");
        if (owner == friend) return;
        var dir = new DirectoryInfo(GenFilePaths.SaveDataFolderPath);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RimSphere", "CoopLab");
        if (dir.Name != (owner ? "Owner" : "Friend") || dir.Parent?.Parent is not { } lab ||
            !string.Equals(lab.FullName, root, StringComparison.OrdinalIgnoreCase)) return;
        for (DirectoryInfo? p = dir; p != null; p = p.Parent)
            if ((p.Attributes & FileAttributes.ReparsePoint) != 0) return;
        Trial.Begin(dir, owner);
    }
}

internal static partial class Trial
{
    private static bool owner, connected, joined, approved, exiting;
    private static bool independent;
    private static bool checkExchange, checkPods;
    private static bool checkModMismatch, loggedManifest;
    private const string ContainerMod = "andromeda.packablecontainers", AmmoMod = "ferny.progressionammunition";
    private const string AmbrosiaMod = "frozensnowfox.growableambrosia";
    private static string GuestOnlyMod = ContainerMod;
    private static Map? originalHome;
    private static PlayMode GuestMode => independent ? PlayMode.Independent : PlayMode.PureCoop;
    private static bool checkSession, checkLetters, createdBody, sawBody, returning;
    private static long returnedAt;
    private static string folder = "", run = "", endpoint = "";
    private static long start, retry, nextPoll, nextReport, entered, lastWalk, phase, lastFrame, maxFrame;
    private static int steps, reports, frames;
    private static readonly Dictionary<Pawn, IntVec3> previous = new();
    private static long Now => Environment.TickCount64 - start;
    private static long runTimeout = 420000;

    internal static void Begin(DirectoryInfo dir, bool isOwner)
    {
        folder = dir.FullName;
        run = dir.Parent!.FullName;
        if (File.Exists(Path.Combine(run, "workshop.txt")))
            runTimeout = File.Exists(Path.Combine(run, "check-single.flag")) ? 1750000 : 950000;
        if (File.Exists(Path.Combine(run, "check-single.flag")))
        {
            if (!isOwner || !dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) ||
                !Environment.GetCommandLineArgs().Contains("-quicktest") ||
                Directory.EnumerateFiles(run, "check-*.flag").Count() != 1) return;
            checkSingle = true;
        }
        checkSession = dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(run, "check-session.flag"));
        owner = isOwner;
        checkBattle = dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(run, "check-battle.flag")) &&
            Directory.EnumerateFiles(run, "check-*.flag").Count() == 1 &&
            Environment.GetCommandLineArgs().Contains("-quicktest") == owner;
        checkAlerts = dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(run, "check-alerts.flag")) &&
            (!owner || Environment.GetCommandLineArgs().Contains("-quicktest"));
        checkModMismatch = dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(run, "check-mod-mismatch.flag"));
        if (checkModMismatch && File.Exists(Path.Combine(run, "check-ammo-mismatch.flag"))) GuestOnlyMod = AmmoMod;
        else if (checkModMismatch && File.Exists(Path.Combine(run, "check-ambrosia-mismatch.flag"))) GuestOnlyMod = AmbrosiaMod;
        checkCargo = dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(run, "check-cargo.flag")) &&
            (!owner || Environment.GetCommandLineArgs().Contains("-quicktest"));
        checkLetters = dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(run, "check-letters.flag")) &&
            (!owner || Environment.GetCommandLineArgs().Contains("-quicktest"));
        checkOrders = !checkSession && dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(run, "check-orders.flag")) &&
            (!owner || Environment.GetCommandLineArgs().Contains("-quicktest"));
        checkFullOps = !checkSession && dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(run, "check-fullops.flag")) &&
            (!owner || Environment.GetCommandLineArgs().Contains("-quicktest"));
        checkUiParity = !checkSession && dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(run, "check-uiparity.flag")) &&
            (!owner || Environment.GetCommandLineArgs().Contains("-quicktest"));
        if (!checkSingle)
        {
            string[] ports = File.ReadAllLines(Path.Combine(run, "ports.txt"));
            if (ports.Length != 2 || !ushort.TryParse(ports[owner ? 0 : 1], out var port) || port == 0)
                throw new InvalidDataException("Invalid isolated test endpoints");
            endpoint = "127.0.0.1:" + port;
        }
        checkCaravan = dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            Environment.GetCommandLineArgs().Contains("-quicktest") && File.Exists(Path.Combine(run, "check-caravan.flag"));
        checkExchange = dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            Environment.GetCommandLineArgs().Contains("-quicktest") && File.Exists(Path.Combine(run, "check-exchange.flag"));
        checkPods = dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            Environment.GetCommandLineArgs().Contains("-quicktest") && File.Exists(Path.Combine(run, "check-pods.flag"));
        independent = checkExchange || checkPods || checkCaravan || checkFullOps && Environment.GetCommandLineArgs().Contains("-quicktest") &&
            File.Exists(Path.Combine(run, "check-independent.flag"));
        start = Environment.TickCount64;
        Log("begin role=" + dir.Name);
        var patch = new Harmony("rimsphere.localprobe");
        if (checkBattle) { InstallBattleProbe(patch); MeasureTraffic(patch); }
        if (checkSingle)
            patch.Patch(AccessTools.Method(typeof(FleckManager), nameof(FleckManager.CreateFleck)),
                postfix: new HarmonyMethod(typeof(Trial), nameof(CountLightning)));
        if (checkFullOps) AttachFullOpsHooks(patch);
        if (dir.Parent.Name.StartsWith("Probe-", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(run, "check-forecast.flag")) &&
            (!owner || Environment.GetCommandLineArgs().Contains("-quicktest")))
            StartForecastCheck(patch);
        patch.Patch(AccessTools.Method(typeof(Root), nameof(Root.Update)),
            postfix: new HarmonyMethod(typeof(Trial), nameof(Tick)) { after = ["rimsphere.multiplayer"] });
        patch.Patch(AccessTools.Method(typeof(Client), nameof(Client.Connect)),
            prefix: new HarmonyMethod(typeof(Trial), nameof(AllowConnect)));
        if (owner && !checkSingle)
            patch.Patch(AccessTools.Method(typeof(Client), "HandleIncomingCoopRequest"),
                prefix: new HarmonyMethod(typeof(Trial), nameof(Approve)));
    }

    private static bool AllowConnect(string address, PlayMode mode) =>
        !checkSingle && address == endpoint && mode == (owner ? PlayMode.Independent : GuestMode);

    private static bool Approve(CoopJoinRequestPacket req)
    {
        // Only automate the first approval. Resume requests go through the real
        // owner's remembered visit and the server's membership check.
        if (checkFullOps && approved) return true;
        var home = Current.Game?.GetComponent<RimSphereGameComponent>();
        if (!approved && owner && Client.IsConnected && home?.CoopOpen == true &&
            req.TargetSettlementKey == home.SettlementKey && req.RequesterName == "Guest" &&
            Client.Players.Count(p => p.Online && p.DisplayName == "Guest") == 1 &&
            Client.Players.Any(p => p.Online && p.DisplayName == "Guest" &&
                p.PlayerId == req.RequesterPlayerId && p.Mode == GuestMode))
        {
            if (checkFullOps)
            {
                SeedArrivalGas(Find.CurrentMap);
                var access = typeof(Client).Assembly.GetType("RimSphere.Client.UI.CoopAccess", true)!;
                if (AccessTools.Method(access, "Request").Invoke(null, [req]) is not true) return false;
                var editor = AccessTools.Inner(access, "Editor");
                var popup = Find.WindowStack.Windows.Single(w => w.GetType() == editor);
                approved = AccessTools.Method(editor, "Decide").Invoke(popup, [true, null]) is true;
                AccessTools.Field(editor, "_answered").SetValue(popup, approved);
                popup.Close(false);
            }
            else approved = Client.Transport.Send(new CoopJoinDecisionPacket
            {
                TargetSettlementKey = req.TargetSettlementKey,
                RequesterPlayerId = req.RequesterPlayerId, Approved = true,
                HostWorld = RimSphere.Client.World.SharedWorldSync.Capture(Find.World.info),
                GrantedPermissions = ColonyPermissionFlags.DefaultCoopMember
            });
            Log("approval sent=" + approved);
        }
        else Log("request ignored");
        return false;
    }

    private static void Tick()
    {
        long now = Now;
        if (exiting) return;
        if (checkBattle && battleWindow != 0 && lastFrame != 0) battleFrameTimes.Add(now - lastFrame);
        if (lastFrame > 0) maxFrame = Math.Max(maxFrame, now - lastFrame);
        lastFrame = now;
        frames++;
        if (now < nextPoll) return;
        nextPoll = now + 50;
        try
        {
            if (now > runTimeout) { Finish("timeout"); return; }
            if (File.Exists(Path.Combine(run, "stop.flag")) || File.Exists(Path.Combine(folder, "stop.flag")))
            { Finish("stop"); return; }
            if (owner && !checkSingle && File.Exists(Path.Combine(run, "Friend", "finished.flag")))
            { Finish("friend finished"); return; }
            if (LongEventHandler.AnyEventNowOrWaiting)
            {
                if (now >= nextReport) { Log("loading"); nextReport = now + 3000; }
                return;
            }
            bool playing = Current.ProgramState == ProgramState.Playing && Current.Game != null;
            if (exchangeReload != null)
            {
                if (playing && Find.CurrentMap != null && Find.CurrentMap != exchangeReload) VerifyReceiptReload(Find.CurrentMap);
                return;
            }
            if (reloadingHome)
            {
                if (!playing || Find.CurrentMap == originalHome) return;
                var home = Find.CurrentMap;
                var secondary = Find.Maps.SingleOrDefault(m => m.Tile.tileId == expectedSecondTile && m.IsPlayerHome);
                if (Viewer.HasActiveReplica || Find.Maps.Count != 2 || home?.IsPlayerHome != true ||
                    secondary == null || secondary.listerThings.ThingsOfDef(ThingDefOf.Gold).Sum(t => t.stackCount) != secondGold ||
                    home.Tile.tileId != expectedHomeTile || Current.Game!.GetComponent<RimSphereGameComponent>().SaveGuid != expectedGuid ||
                    !home.mapPawns.FreeColonistsSpawned.Select(p => p.thingIDNumber).OrderBy(x => x).SequenceEqual(expectedPeople))
                { Finish("reloaded wrong home"); return; }
                VerifyMedicineReload(home);
                Log($"OPS_HOME_RELOADED maps={Find.Maps.Count} people={expectedPeople.Length} gold={secondGold}");
                Finish("completed");
                return;
            }
            if (!loggedManifest)
            {
                var live = LoadedModManager.RunningModsListForReading.Select(m => m.PackageId).ToArray();
                bool Active(string id) => live.Contains(id, StringComparer.OrdinalIgnoreCase);
                Log($"LIVE_MODS totalWithProbe={live.Length} ammo={Active(AmmoMod)} containers={Active(ContainerMod)} smartCombat={Active("lordfelix.smartcombat")}");
                loggedManifest = true;
                if (checkModMismatch) Log($"MISMATCH_PACKAGE id={GuestOnlyMod} active={Active(GuestOnlyMod)}");
                if (checkModMismatch && Active(GuestOnlyMod) == owner)
                { Finish("guest-only mod fixture unavailable"); return; }
                if (checkModMismatch && GuestOnlyMod == AmbrosiaMod)
                {
                    bool present = DefDatabase<ResearchProjectDef>.GetNamedSilentFail("FSFAmbrosiaResearch") != null;
                    Log("AMBROSIA_RESEARCH present=" + present);
                    if (present == owner) { Finish("ambrosia research fixture mismatch"); return; }
                }
                if (checkModMismatch && GuestOnlyMod == AmmoMod)
                {
                    var assign = DefDatabase<PawnTableDef>.GetNamed("Assign");
                    bool present = assign.columns.Any(c => c.defName == "PA_AmmoCarry" &&
                        c.workerClass?.FullName == "ProgressionAmmunition.PawnColumnWorker_CarryAmmo");
                    Log("AMMO_ASSIGN_COLUMN present=" + present);
                    if (present == owner) { Finish("ammo assignment column mismatch"); return; }
                }
            }
            if (checkSingle)
            {
                if (Client.IsConnected || Client.IsConnecting) { Finish("unexpected connection"); return; }
                if (playing && Find.CurrentMap is { IsPlayerHome: true } home)
                {
                    if (!WorkshopReloadReady(home)) return;
                    VerifyWorkshopContent(home);
                    TickSingle();
                }
                return;
            }
            if (returning)
            {
                if (Current.ProgramState == ProgramState.Entry && now >= returnedAt + 1500 &&
                    !Client.IsConnected && !Client.IsConnecting && !Client.Transport.IsConnected &&
                    Client.Players.Count == 0 && Client.Settlements.Count == 0 && !Viewer.HasActiveReplica)
                {
                    Log("MENU_DISCONNECTED");
                    Finish("completed");
                }
                else if (now > returnedAt + 15000) Finish("menu still connected");
                return;
            }
            Map? map = playing ? (owner || checkExchange || checkPods ? Find.CurrentMap : Viewer.ActiveMap) : null;
            if (checkFullOps && !owner && opsStage == 34)
            {
                CheckReconnect(map);
                return;
            }
            if (now >= nextReport)
            {
                nextReport = now + 1000;
                Report(map);
            }
            if (owner && map is not { IsPlayerHome: true }) return;
            if (owner) VerifyWorkshopContent(map!);
            if (owner && checkForecast && !forecastPrepared) PrepareForecast();
            if (owner && checkOrders && !PrepareOrders(map!)) return;
            if (owner && checkFullOps && !PrepareFullOps(map!)) return;
            if (owner && checkUiParity && !PrepareUiParity(map!)) return;
            if (owner && checkCargo && cargoBody == null) PrepareCargo(map!);
            if (owner && checkAlerts && alertItem == null) PrepareAlerts(map!);
            if (checkCaravan && owner && !caravanReady) PrepareCaravan(map!);
            if (checkPods && TickOfflineRecall(map, now)) return;
            if (!Client.IsConnected)
            {
                if (connected) { Finish("disconnected"); return; }
                if (Client.IsConnecting || now < retry) return;
                if (!owner && independent)
                {
                    if (!playing || Find.CurrentMap is not { IsPlayerHome: true } local) return;
                    originalHome = local;
                    if (checkCaravan && !caravanReady) PrepareCaravan(local);
                    Resume();
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                }
                else if (!owner && Current.ProgramState != ProgramState.Entry) return;
                retry = now + 3000;
                RimSphereMod.Settings.AutoReconnectOnLoad = false;
                if (owner) Current.Game!.GetComponent<RimSphereGameComponent>().CoopOpen = true;
                Log("connect " + endpoint);
                Client.Connect(endpoint, owner ? "Owner" : "Guest", "", owner ? PlayMode.Independent : GuestMode);
                return;
            }
            if (!connected)
            {
                connected = true;
                Log("connected");
                retry = now + 3000;
            }
            if (checkExchange || checkPods)
            {
                if (map == null || Client.Players.Count < 2 || Client.Settlements.Count(s => s.ColonistCount >= 0) < 2) return;
                if (entered == 0)
                {
                    Resume();
                    entered = now;
                    Log("LAB_READY");
                }
                if (checkExchange) CheckExchange(map, now - entered);
                else CheckPods(map, now - entered);
                return;
            }
            if (checkModMismatch && !owner && joined)
            {
                if (Viewer.HasActiveReplica || playing) { Finish("unexpected entry with mismatched gameplay mod"); return; }
                var popup = Find.WindowStack.Windows.OfType<RimSphere.Client.UI.Dialog_ModMismatch>().SingleOrDefault();
                if (popup == null)
                {
                    if (now > retry) Finish("missing mod mismatch dialog");
                    return;
                }
                var detail = AccessTools.Field(popup.GetType(), "_detail").GetValue(popup) as string;
                var report = AccessTools.Field(popup.GetType(), "_report").GetValue(popup) as ModCompatibilityReport;
                if (detail == null || report == null || !popup.IsOpen || !detail.Contains("多出 " + GuestOnlyMod) ||
                    report.ExtraCoreMods.Count != 1 ||
                    !GuestOnlyMod.Equals(report.ExtraCoreMods[0].PackageId, StringComparison.OrdinalIgnoreCase))
                { Finish("unexpected mismatch report " + detail); return; }
                Log("MOD_JOIN_DENIED_DIALOG " + GuestOnlyMod);
                Finish("completed");
                return;
            }
            if (owner)
            {
                if (checkSession && !createdBody && Environment.GetCommandLineArgs().Contains("-quicktest") &&
                    File.Exists(Path.Combine(run, "guest-ready.flag")) && map!.mapPawns.FreeColonistsCount > 1)
                {
                    // The test uses only the newly generated, disposable probe colony.
                    createdBody = true;
                    var pawn = map.mapPawns.FreeColonistsSpawned.Last();
                    pawn.Kill(null);
                    Log("spawned test corpse=" + (pawn.Corpse?.Spawned == true));
                }
                if (now >= retry && !Client.Settlements.Any(s => s.OwnerPlayerId == Client.LocalPlayerId && s.CoopOpen))
                {
                    Client.RegisterOrSyncLocalHomeSettlement();
                    retry = now + 5000;
                }
                if (!checkBattle && !checkOrders && !checkForecast && !checkLetters && !checkCargo && !checkFullOps && !checkUiParity && !checkAlerts && !checkCaravan && now >= lastWalk + 500)
                {
                    lastWalk = now;
                    KeepWalking(map!);
                }
            }
            else if (!joined)
            {
                var home = Client.Settlements.FirstOrDefault(s => s.CoopOpen && s.OwnerName == "Owner");
                if (home == null) return;
                Log("request join");
                joined = true;
                if (checkModMismatch) retry = now + 20000;
                Client.RequestCoopJoin(home.SettlementKey);
                return;
            }
            if (map == null || map.Disposed || ((!checkBattle || entered == 0) && !map.mapPawns.FreeColonistsSpawned.Any())) return;
            if (entered == 0)
            {
                entered = now;
                Log("entered colonists=" + map.mapPawns.FreeColonistsCount);
                if (!owner) Log("LAB_READY");
            }
            foreach (Pawn pawn in map.mapPawns.FreeColonistsSpawned)
            {
                if (previous.TryGetValue(pawn, out var pos) && pos != pawn.Position) steps++;
                previous[pawn] = pawn.Position;
            }
            if (checkBattle) { CheckBattle(map, now); return; }
            if (checkLetters) { CheckLetters(map, now - entered); return; }
            if (checkCaravan) { CheckCaravan(map, now - entered); return; }
            if (checkAlerts) { CheckAlerts(map, now - entered); return; }
            if (checkCargo) { CheckCargo(map, now - entered); return; }
            if (checkForecast) { CheckForecast(map, now - entered); return; }
            if (checkOrders) { CheckOrders(map, now - entered); return; }
            if (checkFullOps) { CheckFullOps(map, now - entered); return; }
            if (checkUiParity) { CheckUiParity(map, now - entered); return; }
            if (owner) return;
            long elapsed = now - entered;
            if (checkSession && elapsed > 3500 && !sawBody)
            {
                var signal = Path.Combine(run, "guest-ready.flag");
                if (!File.Exists(signal)) File.WriteAllText(signal, "1");
                var body = map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).OfType<Corpse>()
                    .FirstOrDefault(c => c.InnerPawn is { IsColonist: true, Dead: true });
                if (body != null && Viewer.TryGetRemoteId(body, out _) && Verse.UI.screenWidth > 400 &&
                    Find.ColonistBar.Entries.Any(e => e.pawn == body.InnerPawn && e.map == map))
                {
                    sawBody = true;
                    Log("CORPSE_AND_PORTRAIT");
                }
            }
            long target = elapsed < 10000 ? 1 : elapsed < 16000 ? 2 : 3;
            if (phase != target)
            {
                phase = target;
                var focus = phase == 2 ? new IntVec3(15, 0, 15) : map.mapPawns.FreeColonistsSpawned.First().Position;
                CameraJumper.TryJump(focus, map);
                Log("camera phase=" + phase);
            }
            if (elapsed >= 30000)
            {
                Report(map);
                if (steps == 0) Finish("no movement");
                else if (!checkSession) Finish("completed");
                else if (!sawBody) Finish("missing corpse or portrait");
                else
                {
                    returning = true;
                    returnedAt = now;
                    Log("return to menu");
                    GenScene.GoToMainMenu();
                }
            }
        }
        catch (Exception e)
        {
            Log("failure " + e.GetType().Name + " at " + e.TargetSite?.Name);
            Finish("error");
        }
    }

    private static void Resume()
    {
        // Only the isolated quick-start world is advanced. Close pausing intro dialogs.
        foreach (var window in Find.WindowStack.Windows.Where(w => w.forcePause).ToArray())
            Find.WindowStack.TryRemove(window, doCloseSound: false);
        if (Find.TickManager.CurTimeSpeed != TimeSpeed.Normal)
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
    }

    private static void KeepWalking(Map map)
    {
        Resume();
        foreach (var pawn in map.mapPawns.FreeColonistsSpawned.ToArray())
        {
            if (pawn.Downed || pawn.Dead || pawn.CurJobDef == JobDefOf.Goto || pawn.jobs == null) continue;
            int direction = pawn.Position.x > map.Center.x ? -1 : 1;
            var to = new IntVec3(map.Center.x + 18 * direction, 0, map.Center.z + pawn.thingIDNumber % 7);
            var dest = CellFinder.RandomClosewalkCellNear(to, map, 5);
            if (dest.InBounds(map) && pawn.CanReach(dest, PathEndMode.OnCell, Danger.Some))
                pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, dest), JobTag.Misc);
        }
    }

    private static object? Metric(Type source, string name) => AccessTools.Property(source, name)?.GetValue(null);

    private static void Report(Map? map)
    {
        if (!owner && map != null)
        {
            var reporter = AccessTools.Field(typeof(Viewer), "_viewport").GetValue(null);
            object? sent = reporter == null ? null : AccessTools.Field(reporter.GetType(), "_sent").GetValue(reporter);
            var camera = Find.CameraDriver;
            Log($"view reporter={reporter != null} current={ReferenceEquals(map,Find.CurrentMap)} world={WorldRendererUtility.WorldRendered} " +
                $"camera={camera?.CurrentViewRect} sent={sent}");
        }
        var transport = Client.Transport;
        string role = owner
            ? $"viewers={ReplicaHostSampler.TotalActiveViewers} coverage={Metric(typeof(ReplicaHostSampler), "HasCameraCoverage")} reduced={Metric(typeof(ReplicaHostSampler), "ReducedPositions")}"
            : $"replica={Viewer.HasActiveReplica} speed={Viewer.HostSpeed} preview={Metric(typeof(Viewer), "UsingPreview")} received={Metric(typeof(Viewer), "PreviewCount")} gapMs={Metric(typeof(Viewer), "LastPreviewGap")} routes={Metric(typeof(Viewer), "RouteCount")} coords={Metric(typeof(Viewer), "CoordinateCount")} hostMs={Viewer.Playback.HostIntervalMs:0} localMs={Viewer.Playback.LastIntervalMs:0} jitterMs={Viewer.Playback.JitterMs:0} bufferMs={Viewer.Playback.BufferMs:0}";
        Log($"state={Current.ProgramState} online={Client.IsConnected} players={Client.Players.Count(p => p.Online)} open={Client.Settlements.Count(s => s.CoopOpen)} pingMs={transport.PingMs} colonists={map?.mapPawns?.FreeColonistsCount ?? 0} moves={steps} ticks={Current.Game?.tickManager?.TicksGame ?? 0} frames={frames} peakFrameMs={maxFrame} {role}");
        frames = 0;
        maxFrame = 0;
        reports++;
    }

    private static void Finish(string reason)
    {
        exiting = true;
        try
        {
            Log($"exit reason={reason} moves={steps} reports={reports}");
            if (!owner || checkSingle)
            {
                Log(reason == "completed" ? "LAB_PASS" : "LAB_FAIL");
                File.WriteAllText(Path.Combine(folder, "finished.flag"), reason);
            }
        }
        finally { Application.Quit(); }
    }

    private static void Log(string text)
    {
        try { File.AppendAllText(Path.Combine(folder, "localprobe.log"), $"{DateTime.Now:HH:mm:ss.fff} +{Now} {text}\n"); }
        catch (IOException) { }
    }
}
