using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using RimSphere.Protocol;
using RimSphere.Transport;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimSphere.Client.Replica;

public sealed class LiveReplicaMapParent : MapParent
{
    public string SettlementKey = string.Empty;
    public string OwnerPlayerId = string.Empty;
    public string SettlementLabel = string.Empty;

    public override string Label => string.IsNullOrEmpty(SettlementLabel) ? RimText.Get("实时镜像") : string.Format(RimText.Get("{0}（实时共管）"), SettlementLabel);
    public override Texture2D ExpandingIcon => Faction.OfPlayer.def.FactionIcon;
    public override Color ExpandingIconColor => Faction.OfPlayer.Color;
    public override Material Material => MaterialPool.MatFrom(Faction.OfPlayer.def.settlementTexturePath,
        ShaderDatabase.WorldOverlayTransparentLit, Faction.OfPlayer.Color, 3550);

    public override bool ShouldRemoveMapNow(out bool alsoRemoveWorldObject)
    {
        alsoRemoveWorldObject = false;
        return false;
    }

    public override string GetInspectString()
    {
        string baseStr = base.GetInspectString();
        if (!Transfer.PawnTransferService.HasAwayPawnsAt(SettlementKey))
            return baseStr;

        int awayCount = Transfer.PawnTransferService.GetAwayPawns()
            .Count(a => string.Equals(a.TargetSettlementKey, SettlementKey, StringComparison.OrdinalIgnoreCase));
        bool hostCanCtrl = Transfer.PawnTransferService.GetAwayHostCanControl(SettlementKey);
        string line = string.Format(RimText.Get("我方支援小人驻留中：{0} 人（{1}）"), awayCount, (hostCanCtrl ? RimText.Get("共控：已开") : RimText.Get("仅我方操控")));
        return string.IsNullOrEmpty(baseStr) ? line : $"{baseStr}\n{line}";
    }

    public override IEnumerable<Gizmo> GetGizmos()
    {
        string nativeShowMapLabel = "CommandShowMap".Translate().ToString();
        foreach (var g in base.GetGizmos())
        {
            if (g is Command_Action ca && string.Equals(ca.defaultLabel, nativeShowMapLabel, StringComparison.Ordinal))
                continue;
            yield return g;
        }

        if (!HasMap) yield break;

        bool hasAway = Transfer.PawnTransferService.HasAwayPawnsAt(SettlementKey);
        yield return new Command_Action
        {
            defaultLabel = hasAway ? RimText.Get("进入支援基地") : RimText.Get("切到共管基地"),
            defaultDesc = string.Format(RimText.Get("切换到该殖民地的实时画面。共管时自家{0}。"), HomeClock.Description),
            icon = ContentFinder<Texture2D>.Get("UI/Commands/ShowMap"),
            hotKey = KeyBindingDefOf.Misc1,
            action = () => ReplicaClientManager.SwitchToReplicaMap()
        };

        if (hasAway)
        {
            bool hostCanCtrl = Transfer.PawnTransferService.GetAwayHostCanControl(SettlementKey);
            yield return new Command_Action
            {
                defaultLabel = hostCanCtrl ? RimText.Get("共控：已开") : RimText.Get("共控：已关"),
                defaultDesc = RimText.Get("切换是否允许对方共同操控你派出的支援小人（你仍可同时操控）。"),
                icon = hostCanCtrl ? TexCommand.Install : TexCommand.ForbidOff,
                action = () => Transfer.PawnTransferService.SetAwayHostCanControl(SettlementKey, !hostCanCtrl)
            };
            yield return new Command_Action
            {
                defaultLabel = RimText.Get("召回支援小人"),
                defaultDesc = RimText.Get("向宿主机发起归队请求，打包带回最新伤势、经验与战利品。"),
                icon = TexCommand.Install,
                action = () => Transfer.PawnTransferService.RequestRecallAwayPawns(SettlementKey, emergencyOffline: false)
            };
        }
    }

    public override IEnumerable<FloatMenuOption> GetTransportersFloatMenuOptions(
        IEnumerable<IThingHolder> pods,
        Action<PlanetTile, TransportersArrivalAction> launchAction)
    {
        foreach (var opt in base.GetTransportersFloatMenuOptions(pods, launchAction))
            yield return opt;
        foreach (var opt in World.TransportersArrivalAction_RimSphereSupport.BuildFloatMenuOptions(
                     SettlementKey, OwnerPlayerId, SettlementLabel, Tile, pods, launchAction, isShuttle: false))
            yield return opt;
    }

    public override IEnumerable<FloatMenuOption> GetShuttleFloatMenuOptions(
        IEnumerable<IThingHolder> pods,
        Action<PlanetTile, TransportersArrivalAction> launchAction)
    {
        foreach (var opt in base.GetShuttleFloatMenuOptions(pods, launchAction))
            yield return opt;
        foreach (var opt in World.TransportersArrivalAction_RimSphereSupport.BuildFloatMenuOptions(
                     SettlementKey, OwnerPlayerId, SettlementLabel, Tile, pods, launchAction, isShuttle: true))
            yield return opt;
    }
}

public sealed class GenStep_ReplicaBlank : GenStep
{
    public override int SeedPart => 91827364;

    public override void Generate(Map map, GenStepParams parms)
    {
        // Intentionally blank: ReplicaClientManager populates the frozen replica directly from snapshot chunks.
    }
}

/// <summary>
/// Manages the client's frozen, non-saved Live Replica map:
/// - Reassembles snapshot chunks
/// - Progressive spawning with a per-frame time budget
/// - Plays host-timestamped positions with a short jitter buffer
/// - Renders lightweight combat visuals (tracers &amp; explosions) and multiplayer plan labels
/// </summary>
public static partial class ReplicaClientManager
{
    private sealed class SnapshotAssembly
    {
        public uint SnapshotId;
        public ushort TotalChunks;
        public bool SupportsViewport;
        public List<RemoteLetterDto>? PendingMail;
        public byte[]?[] Chunks = Array.Empty<byte[]?>();
        public int ReceivedCount;
        public int ReceivedBytes;
        public float StartedAtRealtime;
        public bool IsMapSwitch;
    }

    public readonly record struct SnapshotSyncProgress(
        string SettlementKey,
        int ReceivedChunks,
        int TotalChunks,
        int ReceivedBytes,
        bool IsMapSwitch,
        float ElapsedSeconds);

    public static bool TryGetSnapshotProgress(out SnapshotSyncProgress progress)
    {
        SnapshotAssembly? selected = null;
        string selectedKey = string.Empty;
        if (!string.IsNullOrEmpty(ActiveSettlementKey) &&
            PendingAssemblies.TryGetValue(ActiveSettlementKey, out var activeAsm) &&
            activeAsm.ReceivedCount > 0 && activeAsm.ReceivedCount < activeAsm.TotalChunks)
        {
            selected = activeAsm;
            selectedKey = ActiveSettlementKey;
        }
        else
        {
            foreach (var kv in PendingAssemblies)
            {
                if (kv.Value.ReceivedCount > 0 && kv.Value.ReceivedCount < kv.Value.TotalChunks)
                {
                    selected = kv.Value;
                    selectedKey = kv.Key;
                    break;
                }
            }
        }
        if (selected == null)
        {
            progress = default;
            return false;
        }
        progress = new SnapshotSyncProgress(
            selectedKey,
            selected.ReceivedCount,
            selected.TotalChunks,
            selected.ReceivedBytes,
            selected.IsMapSwitch,
            Math.Max(0f, Time.realtimeSinceStartup - selected.StartedAtRealtime));
        return true;
    }

    public sealed class PuppetVisualState
    {
        public int RemoteThingId;
        public required Pawn LocalPawn;
        public Vector3 CurrentDrawPos;
        internal Vector3 ActionOffset;
        public Vector3 TargetDrawPos;
        internal readonly ReplicaWalkPlayback Walk = new();
        internal readonly ReplicaSelectionPath SelectionPath = new();
        public readonly ReplicaMotionTrack Track;
        public PuppetVisualState() => Track = Walk.Track;
        internal int LastDrawFrame = -1;
        internal Vector3 LastDraw;
        public byte HealthPercent = 100;
        public byte Flags;
        public bool LockedToHost;
        public string DisplayName = string.Empty;
    }

    private const double BuildBudgetMsPerFrame = 5.0;
    private static readonly HashSet<int> ReceivedLetterIds = new();
    private static readonly HashSet<Letter> ReplicaLetters = new();
    private static LetterStack? inboxStack;
    private static LetterStack? localInbox;
    private static string inboxSettlement = "";

    private static readonly Dictionary<string, SnapshotAssembly> PendingAssemblies = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<Action> ProgressiveBuildQueue = new();
    // Creating a whole raid inside one network callback can stall rendering, even on a fast LAN.
    private sealed class Arrival(MapDeltaEvent spawn)
    {
        public readonly MapDeltaEvent Spawn = spawn;
        public CompactPawnDelta? Latest;
        public double FrameMs;
    }
    private static readonly Queue<Arrival> Arrivals = new();
    private static readonly Dictionary<int, Arrival> PendingPawns = new();
    private static readonly Queue<ReplicaDeltaBatchPacket> LoadingDeltas = new();
    public static ReplicaPlaybackClock Playback { get; private set; } = new();
    private static double _playbackHostMs;
    private static long _previewReceivedMs;
    private static long _peakPreviewGap, _lastPreviewStamp, _pauseStamp;
    private static int _routed, _draws, _still, _extending, _waiting;
    private static int _coordinateDraws, _coordinateStill, _coordinateEmpty, _recoveries;
    internal static int RouteCount { get; private set; }
    internal static int CoordinateCount { get; private set; }
    internal static long LastPreviewGap { get; private set; }
    internal static long PreviewCount { get; private set; }
    internal static bool UsingPreview => _previewReceivedMs > 0 &&
        Environment.TickCount64 - _previewReceivedMs < 2000 && RimSphereRuntime.Transport.MotionAvailable;
    private static ReplicaVisualClock Animation = new();
    private static double _fleckTickAccum;
    public static int SyncedHostTicksGame { get; private set; }
    public static int SyncedHostGameStartAbsTick { get; private set; }
    public static bool HasSyncedHostClock { get; private set; }
    internal static double VisualTicks => Animation.VisualTicks;
    internal static double VisualDeltaTicks => Animation.VisualDeltaTicks;
    internal static ReplicaInbox Inbox { get; private set; } = new();
    public static long SkippedFrames => Inbox.SequenceGaps;
    private static float _nextReport;
    private static int _framesSinceReport;
    private static double _peakHostGapMs, _peakViewerFrameMs, _lastViewerFrameMs, _peakRunningGapMs;
    private static int _pausedFrames;

    internal static void MeasureViewerFrame()
    {
        if (!HasActiveReplica) return;
        double now = Time.realtimeSinceStartupAsDouble * 1000;
        if (_lastViewerFrameMs > 0)
            _peakViewerFrameMs = Math.Max(_peakViewerFrameMs, now - _lastViewerFrameMs);
        _lastViewerFrameMs = now;
    }
    private static bool _spawningPawns;
    private static bool _buildingThings;
    private static readonly AccessTools.FieldRef<Building_Door, bool> DoorOpen =
        AccessTools.FieldRefAccess<Building_Door, bool>("openInt");
    private static readonly AccessTools.FieldRef<Building_Door, int> DoorTicks =
        AccessTools.FieldRefAccess<Building_Door, int>("ticksSinceOpen");
    private static Game? _shellGame;
    private static bool _loggedMovement;
    private static MapSnapshotData? _pendingEntrySnapshot;
    private static string _pendingEntrySettlementKey = string.Empty;
    private static bool _bootstrappingPureCoopPlay;
    private static bool _exitShellRequested;
    private static string _lastOpenedSettlementKey = string.Empty;
    private static uint _lastOpenedSnapshotId;
    private static ReplicaViewportReporter? _viewport;
    internal static string ViewportStatus => _viewport?.Status ?? RimText.Get("未启用，使用全图更新");
    private static readonly Dictionary<int, Thing> RemoteIdToLocal = new();
    private static readonly Dictionary<Thing, int> LocalToRemoteId = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<int> PendingSnapshotDespawns = new();
    private static readonly Dictionary<int, PuppetVisualState> PuppetsByRemoteId = new();
    private static readonly Dictionary<Pawn, PuppetVisualState> PuppetsByLocalPawn = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<int, (int Total, byte[]?[] Parts)> PendingPawnHydrates = new();
    internal static ReplicaCombatTimeline CombatTimeline { get; private set; } = new();

    public static LiveReplicaMapParent? ActiveParent { get; private set; }
    public static Map? ActiveMap
    {
        get
        {
            if (Current.ProgramState != ProgramState.Playing || Current.Game == null || ActiveParent == null)
                return null;
            return ActiveParent.Map;
        }
    }
    public static string ActiveSettlementKey { get; private set; } = string.Empty;
    public static ColonyPermissionFlags CurrentPermissions { get; set; } = ColonyPermissionFlags.View;
    public static bool IsSilentInspecting { get; private set; }
    public static bool HasActiveReplica => ActiveMap != null && !ActiveMap.Disposed;
    private static Map? _lastHomeMap;

    public static Map? GetLocalHomeMap()
    {
        if (Current.Game?.Maps == null) return null;
        if (_lastHomeMap is { Disposed: false, IsPlayerHome: true } cached && !IsReplicaMap(cached) && Current.Game.Maps.Contains(cached))
            return cached;
        var found = Current.Game.Maps.FirstOrDefault(m => m != null && !m.Disposed && m.IsPlayerHome && !IsReplicaMap(m));
        if (found != null) _lastHomeMap = found;
        return found;
    }

    public static bool CanSwitchBetweenHomeAndReplica =>
        HasActiveReplica && !ShouldIsolatePureCoopReplica && GetLocalHomeMap() != null;

    public static bool IsViewingReplicaMap =>
        HasActiveReplica && IsReplicaMap(Find.CurrentMap);

    private static void CloseBlockingTabsForMapSwitch()
    {
        CameraJumper.TryHideWorld();
        if (Find.MainTabsRoot?.OpenTab is { } openTab &&
            (openTab == MainButtonDefOf.World || openTab.TabWindow is UI.RimSphereMainTabWindow))
        {
            Find.MainTabsRoot.EscapeCurrentTab(playSound: false);
        }
        if (Find.World?.renderer != null && Find.World.renderer.wantedMode != RimWorld.Planet.WorldRenderMode.None)
            Find.World.renderer.wantedMode = RimWorld.Planet.WorldRenderMode.None;
    }

    public static bool SwitchToHomeMap()
    {
        Map? home = GetLocalHomeMap();
        if (home == null || Current.Game == null) return false;
        CloseBlockingTabsForMapSwitch();
        ReplicaVisualEffects.Clear();
        Current.Game.CurrentMap = home;
        DateReadout.Reset();
        RimSphereRuntime.SendColonyHeartbeatIfReady();
        ReplicaTradeClient.Clear();
        Find.Selector?.ClearSelection();
        if (Find.UIRoot is UIRoot_Play play && play.mapUI != null)
        {
            play.mapUI.colonistBar?.MarkColonistsDirty();
            MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged();
        }
        UI.CoopAccess.UpdateTools();
        SoundDefOf.MapSelected.PlayOneShotOnCamera();
        return true;
    }

    public static bool SwitchToReplicaMap()
    {
        Map? replica = ActiveMap;
        if (replica == null || replica.Disposed || Current.Game == null) return false;
        if (Find.CurrentMap is { Disposed: false, IsPlayerHome: true } cur && !IsReplicaMap(cur))
            _lastHomeMap = cur;
        CloseBlockingTabsForMapSwitch();
        Current.Game.CurrentMap = replica;
        DateReadout.Reset();
        RimSphereRuntime.SendColonyHeartbeatIfReady();
        Find.Selector?.ClearSelection();
        if (Find.UIRoot is UIRoot_Play play && play.mapUI != null)
        {
            play.mapUI.colonistBar?.MarkColonistsDirty();
            MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged();
        }
        UI.CoopAccess.UpdateTools();
        SoundDefOf.MapSelected.PlayOneShotOnCamera();
        return true;
    }

    public static bool SwitchToOrSubscribe(string settlementKey, bool requestControl = true)
    {
        if (string.IsNullOrWhiteSpace(settlementKey)) return false;
        if (HasActiveReplica && string.Equals(ActiveSettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase))
            return SwitchToReplicaMap();
        CloseBlockingTabsForMapSwitch();
        SubscribeToColony(settlementKey, requestControl);
        return true;
    }

    // Never freeze or clean up a real colony based on the connection mode or a matching seed.
    public static bool ShouldIsolatePureCoopReplica =>
        _shellGame != null && ReferenceEquals(Current.Game, _shellGame);
    public static TimeSpeed? HostSpeed { get; private set; }
    public static float LastHostFrameRealtime { get; private set; }
    public static bool HasSyncedHostLocation { get; private set; }
    public static Vector2 SyncedHostLongLat { get; private set; }
    public static bool HasSyncedHostTemp { get; private set; }
    public static float SyncedHostOutdoorTemp { get; private set; } = 21f;
    public static bool HasSyncedHostAlerts { get; private set; }
    public static List<RemoteAlertDto> SyncedHostAlerts { get; private set; } = new();

    public static bool IsReplicaMap(Map? map) => map != null && map.Parent is LiveReplicaMapParent;

    // SubscribeToColony changes the key before a replacement map is ready.
    // Never re-interpret an object on the old map in the new colony.
    internal static bool CurrentReplica(Map? map) => map is { Disposed: false } &&
        ActiveParent is { } parent && parent.SettlementKey.Length != 0 &&
        ReferenceEquals(map.Parent, parent) && map == ActiveMap &&
        string.Equals(parent.SettlementKey, ActiveSettlementKey, StringComparison.OrdinalIgnoreCase);

    internal static bool TryResolveRemoteThing(int remoteId, out Thing thing) =>
        RemoteIdToLocal.TryGetValue(remoteId, out thing!) || ReplicaFallenColonists.Resolve(remoteId, out thing);

    public static bool TryGetRemoteId(Thing? localThing, out int remoteId)
    {
        if (localThing != null && LocalToRemoteId.TryGetValue(localThing, out remoteId))
            return true;
        if (localThing is Corpse corpse) return ReplicaFallenColonists.TryGetId(corpse, out remoteId);
        remoteId = 0;
        return false;
    }

    public static bool TryGetPuppetState(Pawn? localPawn, out PuppetVisualState state)
    {
        if (localPawn != null && PuppetsByLocalPawn.TryGetValue(localPawn, out state!))
            return true;
        state = null!;
        return false;
    }

    internal static int FindEligiblePlayerPilotRemoteId()
    {
        if (Find.Selector != null)
        {
            foreach (var obj in Find.Selector.SelectedObjectsListForReading)
            {
                if (obj is Pawn p && p.Spawned && !p.Dead && !p.Downed && p.Faction == Faction.OfPlayer &&
                    p.RaceProps.Humanlike && TryGetPuppetState(p, out var selState) && !selState.LockedToHost &&
                    p.skills?.GetSkill(SkillDefOf.Intellectual)?.TotallyDisabled != true)
                    return selState.RemoteThingId;
            }
        }
        foreach (var state in PuppetsByRemoteId.Values)
        {
            var p = state.LocalPawn;
            if (p != null && p.Spawned && !p.Dead && !p.Downed && p.Faction == Faction.OfPlayer &&
                p.RaceProps.Humanlike && !state.LockedToHost &&
                p.skills?.GetSkill(SkillDefOf.Intellectual)?.TotallyDisabled != true)
                return state.RemoteThingId;
        }
        return 0;
    }

    public static void OnHostColonyClosed(string reason, bool reopenJoinMenu = false)
    {
        if (!HasActiveReplica && string.IsNullOrEmpty(ActiveSettlementKey) &&
            !_bootstrappingPureCoopPlay && _pendingEntrySnapshot == null &&
            string.IsNullOrEmpty(_pendingEntrySettlementKey))
            return;

        string msg = string.IsNullOrWhiteSpace(reason) ? RimText.Get("房主已离开当前殖民地，实时镜像已关闭。") : reason;
        UI.CoopAccess.Left();
        if (ShouldIsolatePureCoopReplica || _bootstrappingPureCoopPlay)
        {
            RimSphereRuntime.SetPendingMenuStatus(msg, reopenJoinMenu);
            CloseReplica(notifyServer: false);
        }
        else
        {
            CloseReplica(notifyServer: false);
            Messages.Message(msg, MessageTypeDefOf.NeutralEvent, false);
        }
    }

    public static void OnPlayerListUpdated(List<PlayerInfoDto> players)
    {
        if (CoopRecovery.Waiting) return;
        if (!ShouldIsolatePureCoopReplica || !HasActiveReplica || _bootstrappingPureCoopPlay ||
            _pendingEntrySnapshot != null || !string.IsNullOrEmpty(_pendingEntrySettlementKey) ||
            PendingAssemblies.ContainsKey(ActiveSettlementKey))
            return;

        var self = players.FirstOrDefault(p =>
            string.Equals(p.PlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase));
        if (self != null && !string.Equals(self.ActiveColonyKey, ActiveSettlementKey, StringComparison.OrdinalIgnoreCase))
            OnHostColonyClosed(RimText.Get("已结束当前共管，正在返回主菜单..."));
    }

    public static void SubscribeToColony(string settlementKey, bool requestControl = true, bool silentSpectate = false)
    {
        if (!RimSphereRuntime.IsConnected || string.IsNullOrWhiteSpace(settlementKey)) return;
        ActiveSettlementKey = settlementKey;
        IsSilentInspecting = silentSpectate;
        RimSphereRuntime.Transport.Send(new ReplicaSubscribePacket
        {
            TargetSettlementKey = settlementKey,
            RequestControl = requestControl,
            SilentSpectate = silentSpectate
        });
        Messages.Message(
            silentSpectate
                ? RimText.Get("正在以管理员隐身模式进入目标殖民地实时画面...")
                : string.Format(RimText.Get("正在连接「{0}」实时镜像地图..."), settlementKey),
            MessageTypeDefOf.NeutralEvent, false);
    }

    public static void BeginPureCoopEntryIfNeeded(string settlementKey)
    {
        if (!string.IsNullOrEmpty(settlementKey))
            _pendingEntrySettlementKey = settlementKey;

        bool worldMismatch = ShouldIsolatePureCoopReplica &&
            Current.ProgramState == ProgramState.Playing &&
            World.SharedWorldSync.HostWorld != null &&
            !World.SharedWorldSync.MatchesCurrentWorld(World.SharedWorldSync.HostWorld);

        if ((Current.ProgramState == ProgramState.Playing && !worldMismatch) || _bootstrappingPureCoopPlay || LongEventHandler.AnyEventNowOrWaiting)
            return;

        if (worldMismatch)
        {
            RimSphereLog.Info("REPLICA", "检测到房主世界参数与当前共管外壳世界不一致，正在重新生成匹配的世界...");
            ResetActiveReplica(notifyServer: false, releaseWithShell: true);
        }

        _bootstrappingPureCoopPlay = true;
        var world = World.SharedWorldSync.HostWorld ?? RimSphereRuntime.ServerWorldParams ?? new WorldParamsDto();
        Find.WindowStack?.TryRemove(typeof(UI.Dialog_JoinRimSphere), doCloseSound: false);
        RimSphereLog.Info("REPLICA", $"共管已批准，正在快速进入实时镜像场景（{settlementKey}）...");

        LongEventHandler.QueueLongEvent(() =>
        {
            Current.ProgramState = ProgramState.Entry;
            Game.ClearCaches();
            _shellGame = new Game();
            Current.Game = _shellGame;
            Current.Game.InitData = new GameInitData();
            Current.Game.Scenario = ScenarioDefOf.Crashlanded.scenario;
            Find.Scenario.PreConfigure();
            Current.Game.storyteller = new Storyteller(StorytellerDefOf.Cassandra, DifficultyDefOf.Rough);
            Current.Game.World = World.SharedWorldSync.Generate(world);
            Find.GameInitData.ChooseRandomStartingTile();
            Find.GameInitData.mapSize = 50;
            // Scenario callbacks can already record tales while generating
            // starting pawns. Use the same origin as Game.InitNewGame until
            // ApplyHostClock replaces it with the actual colony's clock.
            _shellGame.tickManager.gameStartAbsTick = GenTicks.ConfiguredTicksAbsAtGameStart;
            Find.Scenario.PostIdeoChosen();
            Find.GameInitData.PrepForMapGen();
            Find.Scenario.PreMapGenerate();
        }, "Play", "GeneratingMap", doAsynchronously: true, GameAndMapInitExceptionHandlers.ErrorWhileGeneratingMap);
    }

    public static bool TryConsumePendingEntryReplica()
    {
        if (Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting)
            return false;

        _bootstrappingPureCoopPlay = false;

        if (_pendingEntrySnapshot != null)
        {
            MapSnapshotData snap = _pendingEntrySnapshot;
            _pendingEntrySnapshot = null;
            _pendingEntrySettlementKey = string.Empty;
            OpenReplicaFromSnapshot(snap);
            return true;
        }

        if (!string.IsNullOrEmpty(_pendingEntrySettlementKey) && RimSphereRuntime.IsConnected)
        {
            string key = _pendingEntrySettlementKey;
            _pendingEntrySettlementKey = string.Empty;
            if (!HasActiveReplica &&
                !PendingAssemblies.ContainsKey(key) &&
                !string.Equals(ActiveSettlementKey, key, StringComparison.OrdinalIgnoreCase))
            {
                SubscribeToColony(key, requestControl: true);
            }
            return true;
        }

        return false;
    }

    internal static void FreezeForReconnect()
    {
        PendingAssemblies.Clear();
        LoadingDeltas.Clear();
        _pendingEntrySnapshot = null;
        _pendingEntrySettlementKey = _lastOpenedSettlementKey = "";
        _viewport = null;
        Inbox = new();
        HostSpeed = TimeSpeed.Paused;
        ReplicaTradeClient.Clear();
        ReplicaItemSync.Clear();
    }

    public static void CloseReplica(bool notifyServer = true, bool sceneUnloaded = false)
    {
        CoopRecovery.Reset();
        UI.CoopAccess.Left();
        if (notifyServer && ShouldIsolatePureCoopReplica)
        {
            RimSphereRuntime.Disconnect(RimText.Get("退出共管"));
            return;
        }
        ReplicaBackground.Update(false);
        // A disconnected guest has no home map to return to. Wait out any scene transition
        // before leaving the temporary world. Replacing a snapshot never enters this path.
        _exitShellRequested = ShouldIsolatePureCoopReplica || _bootstrappingPureCoopPlay;
        PendingAssemblies.Clear();
        LoadingDeltas.Clear();
        ResetLetterInbox();
        ResetActiveReplica(notifyServer, releaseWithShell: sceneUnloaded || _exitShellRequested || (_shellGame != null && Current.Game == null));
        UI.CoopAccess.UpdateTools();
        if (sceneUnloaded)
        {
            _shellGame = null;
            _exitShellRequested = false;
        }
    }

    // Release map-specific references before switching colonies.
    private static void ResetActiveReplica(bool notifyServer, bool releaseWithShell = false, bool preserveCurrentMapForSwap = false)
    {
        World.TravelSync.CloseView(releaseWithShell);
        if (!notifyServer)
        {
            _bootstrappingPureCoopPlay = false;
            _pendingEntrySnapshot = null;
            _pendingEntrySettlementKey = string.Empty;
        }
        if (!preserveCurrentMapForSwap)
            IsSilentInspecting = false;

        string prevKey = ActiveSettlementKey;
        _spawningPawns = false;
        _buildingThings = false;
        _loggedMovement = false;
        Playback = new();
        _playbackHostMs = _previewReceivedMs = PreviewCount = 0;
        _peakPreviewGap = LastPreviewGap = _lastPreviewStamp = _pauseStamp = 0;
        _routed = _draws = _still = _extending = _waiting = 0;
        _coordinateDraws = _coordinateStill = _coordinateEmpty = _recoveries = RouteCount = CoordinateCount = 0;
        Animation = new();
        _fleckTickAccum = 0d;
        SyncedHostTicksGame = 0;
        SyncedHostGameStartAbsTick = 0;
        HasSyncedHostClock = false;
        Inbox = new();
        _framesSinceReport = 0;
        _peakHostGapMs = _peakViewerFrameMs = _lastViewerFrameMs = _peakRunningGapMs = 0;
        _pausedFrames = 0;
        _nextReport = Time.realtimeSinceStartup + 15f;
        ReplicaWorkProgress.Clear();
        ReplicaTradeClient.Clear();
        ReplicaReadouts.Clear();
        ReplicaHostility.Clear();
        ReplicaEnvironmentSync.Clear();
        HostSpeed = null;
        LastHostFrameRealtime = 0f;
        ProgressiveBuildQueue.Clear();
        Arrivals.Clear();
        PendingPawns.Clear();
        RemoteIdToLocal.Clear();
        LocalToRemoteId.Clear();
        PendingSnapshotDespawns.Clear();
        PuppetsByRemoteId.Clear();
        PuppetsByLocalPawn.Clear();
        PendingPawnHydrates.Clear();
        CombatTimeline = new();
        ReplicaWeaponVisuals.Clear();
        ReplicaLocalEffects.Clear();
        ReplicaDamageNumbers.Clear();
        Control.RemoteControlClient.ClearSelectionCache();

        // Removing the only map forces the temporary planet renderer on while it is being disposed.
        // Let the scene change dispose that map together with its world instead.
        if (!preserveCurrentMapForSwap)
        {
            if (ActiveParent != null && !releaseWithShell)
            {
                try
                {
                    Map? map = ActiveParent.Map;
                    if (map != null && Find.CurrentMap == map)
                    {
                        Map? home = Find.Maps?.FirstOrDefault(m => !IsReplicaMap(m));
                        if (home != null) Current.Game.CurrentMap = home;
                    }
                    if (map != null && !map.Disposed)
                        Current.Game?.DeinitAndRemoveMap(map, notifyPlayer: false);
                    if (Find.WorldObjects != null && Find.WorldObjects.Contains(ActiveParent))
                        Find.WorldObjects.Remove(ActiveParent);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimSphere.Replica] Clean close warning: {ex.Message}");
                }
            }
            ActiveParent = null;
        }

        ActiveSettlementKey = string.Empty;
        HasSyncedHostLocation = false;
        HasSyncedHostTemp = false;
        HasSyncedHostAlerts = false;
        ReplicaAlertNavigation.Reset();
        ReplicaWorkState.ClearViewer();
        SyncedHostAlerts.Clear();
        _lastOpenedSettlementKey = string.Empty;
        _lastOpenedSnapshotId = 0;
        _viewport = null;
        if (notifyServer && !string.IsNullOrEmpty(prevKey) && RimSphereRuntime.IsConnected)
        {
            RimSphereRuntime.Transport.Send(new ReplicaUnsubscribePacket { TargetSettlementKey = prevKey });
        }
    }

    // Assemble fragments for the current settlement.
    public static void OnSnapshotChunk(ReplicaSnapshotChunkPacket chunk)
    {
        if (CoopRecovery.Waiting && (!CoopRecovery.Approved || chunk.IsHostileFoggedViewer ||
            chunk.SettlementKey != ActiveSettlementKey)) return;
        if (!PendingAssemblies.TryGetValue(chunk.SettlementKey, out var asm) || asm.SnapshotId != chunk.SnapshotId)
        {
            var mail = chunk.IsHostileFoggedViewer ? null : ReplicaCatchUp.PendingMail(
                chunk.SettlementKey, _pendingEntrySnapshot, asm?.PendingMail, LoadingDeltas);
            LoadingDeltas.Clear();
            asm = new SnapshotAssembly
            {
                SnapshotId = chunk.SnapshotId,
                PendingMail = mail,
                TotalChunks = Math.Max((ushort)1, chunk.TotalChunks),
                Chunks = new byte[Math.Max((ushort)1, chunk.TotalChunks)][],
                StartedAtRealtime = Time.realtimeSinceStartup,
                IsMapSwitch = HasActiveReplica && string.Equals(ActiveSettlementKey, chunk.SettlementKey, StringComparison.OrdinalIgnoreCase)
            };
            PendingAssemblies[chunk.SettlementKey] = asm;
        }

        if (chunk.ChunkIndex < asm.Chunks.Length && asm.Chunks[chunk.ChunkIndex] == null)
        {
            if (chunk.ChunkIndex + 1 == asm.TotalChunks)
                asm.SupportsViewport = chunk.SupportsViewport && !chunk.IsHostileFoggedViewer;
            asm.Chunks[chunk.ChunkIndex] = chunk.ChunkBytes;
            asm.ReceivedBytes += chunk.ChunkBytes?.Length ?? 0;
            asm.ReceivedCount++;
            if (asm.ReceivedCount == 1 && asm.TotalChunks > 1)
            {
                string msg = CoopRecovery.Waiting ? string.Format(RimText.Get("共管重连，正在同步快照 (1/{0})..."), asm.TotalChunks) : asm.IsMapSwitch
                    ? string.Format(RimText.Get("房主已切换地图，正在同步快照 (1/{0})..."), asm.TotalChunks)
                    : string.Format(RimText.Get("正在接收基地快照 (1/{0})..."), asm.TotalChunks);
                Messages.Message(msg, MessageTypeDefOf.NeutralEvent, false);
            }
        }

        if (asm.ReceivedCount < asm.TotalChunks) return;

        PendingAssemblies.Remove(chunk.SettlementKey);
        int totalLen = asm.Chunks.Sum(c => c?.Length ?? 0);
        byte[] full = new byte[totalLen];
        int offset = 0;
        foreach (byte[]? part in asm.Chunks)
        {
            if (part == null || part.Length == 0) continue;
            Buffer.BlockCopy(part, 0, full, offset, part.Length);
            offset += part.Length;
        }

        try
        {
            if (string.Equals(_lastOpenedSettlementKey, chunk.SettlementKey, StringComparison.OrdinalIgnoreCase) &&
                _lastOpenedSnapshotId == chunk.SnapshotId &&
                HasActiveReplica)
            {
                return;
            }
            MapSnapshotData snap = MapSnapshotData.Decode(full);
            if (!StringComparer.OrdinalIgnoreCase.Equals(snap.SettlementKey, chunk.SettlementKey)) return;
            if (CoopRecovery.Waiting && snap.SettlementKey != ActiveSettlementKey) return;
            if (!chunk.IsHostileFoggedViewer && asm.PendingMail is { Count: > 0 } mailToKeep)
                snap.HostLetters = mailToKeep.Concat(snap.HostLetters).DistinctBy(l => l.Id).ToList();
            _lastOpenedSettlementKey = chunk.SettlementKey;
            _lastOpenedSnapshotId = chunk.SnapshotId;
            _viewport = asm.SupportsViewport ? new(chunk.SettlementKey, chunk.SnapshotId) : null;
            OpenReplicaFromSnapshot(snap);
        }
        catch (Exception ex)
        {
            Log.Error($"[RimSphere.Replica] Failed to decode map snapshot: {ex}");
        }
    }

    // FinalizeInit hooks (e.g. ReGrowth rain splashes) require every terrain cell to exist.
    // Normal content generation is disabled for mirrors. Use the host grids before these hooks.
    private static void PopulateReplicaTerrain(Map map, MapSnapshotData snap)
    {
        int totalCells = Math.Min(map.cellIndices.NumGridCells, snap.TerrainGrid.Length);
        TerrainDef? spaceTerr = snap.HostRenderWorld ? DefDatabase<TerrainDef>.GetNamedSilentFail("Space") : null;
        TerrainDef fallbackTerr = spaceTerr ?? TerrainDefOf.Soil;
        var terrainCache = snap.DefTable.Select(n => string.IsNullOrEmpty(n) ? fallbackTerr : (DefDatabase<TerrainDef>.GetNamedSilentFail(n) ?? fallbackTerr)).ToArray();
        var roofCache = snap.DefTable.Select(n => string.IsNullOrEmpty(n) ? null : DefDatabase<RoofDef>.GetNamedSilentFail(n)).ToArray();

        for (int i = 0; i < totalCells; i++)
        {
            IntVec3 c = map.cellIndices.IndexToCell(i);
            if (spaceTerr != null)
                map.terrainGrid.SetTerrain(c, spaceTerr);
            if (snap.FoundationGrid.Length > i && snap.FoundationGrid[i] != 0)
            {
                TerrainDef fd = terrainCache[Math.Min(snap.FoundationGrid[i], (ushort)(terrainCache.Length - 1))];
                if (fd.isFoundation)
                    map.terrainGrid.SetFoundation(c, fd);
            }
            TerrainDef td = terrainCache[Math.Min(snap.TerrainGrid[i], (ushort)(terrainCache.Length - 1))];
            if (td.isFoundation)
            {
                if (map.terrainGrid.FoundationAt(i) != td)
                    map.terrainGrid.SetFoundation(c, td);
            }
            else if (td != spaceTerr)
            {
                map.terrainGrid.SetTerrain(c, td);
            }
            RoofDef? rf = roofCache[Math.Min(snap.RoofGrid[i], (ushort)(roofCache.Length - 1))];
            if (map.roofGrid.RoofAt(c) != rf) map.roofGrid.SetRoof(c, rf);
        }
    }

    // Establish the mirror map before populating its objects.
    private static void OpenReplicaFromSnapshot(MapSnapshotData snap)
    {
        bool worldMismatch = ShouldIsolatePureCoopReplica &&
            World.SharedWorldSync.HostWorld != null &&
            !World.SharedWorldSync.MatchesCurrentWorld(World.SharedWorldSync.HostWorld);
        if (Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting || Current.Game?.World?.worldObjects == null || worldMismatch)
        {
            _pendingEntrySnapshot = snap;
            _pendingEntrySettlementKey = snap.SettlementKey;
            RimSphereLog.Info("REPLICA", worldMismatch
                ? string.Format(RimText.Get("已收到新世界基地快照（{0}，{1} 物体），正在重建匹配的世界..."), snap.SettlementName, snap.Things.Count)
                : string.Format(RimText.Get("已收到基地快照（{0}，{1} 物体），正在自动进入实时镜像场景..."), snap.SettlementName, snap.Things.Count));
            BeginPureCoopEntryIfNeeded(snap.SettlementKey);
            return;
        }

        _bootstrappingPureCoopPlay = false;
        _pendingEntrySnapshot = null;
        _pendingEntrySettlementKey = string.Empty;

        string savedOpenedKey = _lastOpenedSettlementKey;
        uint savedOpenedId = _lastOpenedSnapshotId;
        var savedViewport = _viewport;
        LiveReplicaMapParent? oldParent = ActiveParent;
        Map? oldMap = oldParent?.Map;
        Map? stayHome = oldMap != null && !ShouldIsolatePureCoopReplica &&
            string.Equals(oldParent?.SettlementKey, snap.SettlementKey, StringComparison.OrdinalIgnoreCase) &&
            Find.CurrentMap is { Disposed: false } current && !IsReplicaMap(current) ? current : null;
        foreach (var letter in ReplicaLetters.OfType<ReplicaMirrorLetter>()) letter.Target = null;
        IntVec3 previousFocus = CoopRecovery.Waiting && oldMap == Find.CurrentMap && Find.CameraDriver != null
            ? Find.CameraDriver.CurrentViewRect.CenterCell : IntVec3.Invalid;
        bool wasSilent = IsSilentInspecting && !UI.CoopAccess.IsManagingColony(snap.SettlementKey) &&
            string.Equals(ActiveSettlementKey, snap.SettlementKey, StringComparison.OrdinalIgnoreCase);

        RimSphereLog.Info("REPLICA", $"正在打开「{snap.SettlementName}」实时镜像地图（{snap.SizeX}x{snap.SizeZ}，{snap.Things.Count} 物体，{snap.Pawns.Count} 小人）");
        ResetActiveReplica(notifyServer: false, preserveCurrentMapForSwap: oldParent != null);
        _lastOpenedSettlementKey = savedOpenedKey;
        _lastOpenedSnapshotId = savedOpenedId;
        _viewport = savedViewport;
        IsSilentInspecting = wasSilent;
        ActiveSettlementKey = snap.SettlementKey;

        if (Find.CurrentMap is { Disposed: false, IsPlayerHome: true } prevHome && !IsReplicaMap(prevHome))
            _lastHomeMap = prevHome;

        var parent = (LiveReplicaMapParent)WorldObjectMaker.MakeWorldObject(RimSphereDefOf.RimSphere_LiveReplicaParent);
        parent.SettlementKey = snap.SettlementKey;
        parent.OwnerPlayerId = RimSphereRuntime.Settlements.FirstOrDefault(s =>
            string.Equals(s.SettlementKey, snap.SettlementKey, StringComparison.OrdinalIgnoreCase))?.OwnerPlayerId ?? string.Empty;
        parent.SettlementLabel = snap.SettlementName;
        parent.Tile = World.SharedWorldSync.ResolveHome(snap);
        Find.WorldObjects.Add(parent);

        MapGeneratorDef genDef = snap.HostRenderWorld
            ? RimSphereDefOf.RimSphere_LiveReplicaSpaceMap
            : RimSphereDefOf.RimSphere_LiveReplicaMap;
        Map map = MapGenerator.GenerateMap(
            new IntVec3(snap.SizeX, 1, snap.SizeZ),
            parent,
            genDef, extraInitBeforeContentGen: generated =>
            {
                PopulateReplicaTerrain(generated, snap);
                ReplicaBandSync.ApplyBeforeFinalizeInit(generated, snap);
            });

        // Defense-in-depth: wipe any stray things/pawns spawned by third-party MapComponent.MapGenerated
        // or Harmony postfixes so the replica matches the host map identically.
        var strayThings = map.listerThings?.AllThings?.ToList();
        if (strayThings is { Count: > 0 })
        {
            for (int i = 0; i < strayThings.Count; i++)
            {
                Thing stray = strayThings[i];
                if (stray != null && !stray.Destroyed)
                {
                    try { stray.Destroy(DestroyMode.Vanish); }
                    catch { }
                }
            }
            RimSphereLog.Diagnostic("REPLICA", $"已清理镜像地图初始化残留物体 {strayThings.Count} 个，确保与房主画面完全一致。");
        }
        map.fogGrid?.ClearAllFog();

        // Re-assert authoritative NPC settlements & static world sites idempotently after InitNewGame/FinalizeInit
        // so late third-party redistribution steps (e.g. Boots_SensibleFactions) never leave mismatched sites.
        if (ShouldIsolatePureCoopReplica && World.SharedWorldSync.HostWorld != null)
            World.SharedWorldSync.ApplyAuthoritativeWorldLayout(Current.Game?.World, World.SharedWorldSync.HostWorld);

        ActiveParent = parent;
        if (Current.Game != null)
            Current.Game.CurrentMap = stayHome ?? map;
        UI.CoopAccess.UpdateTools();
        if (stayHome == null)
        {
            if (Find.World?.renderer != null && Find.World.renderer.wantedMode != RimWorld.Planet.WorldRenderMode.None)
                Find.World.renderer.wantedMode = RimWorld.Planet.WorldRenderMode.None;
            IntVec3 focusCell = previousFocus.IsValid && previousFocus.InBounds(map) &&
                oldMap?.Size == map.Size ? previousFocus : ComputeHostColonistsFocusCell(map, snap);
            ReplicaBandSync.SyncCameraBand(map, focusCell);
            CameraJumper.TryJump(focusCell, map);
        }

        // Dispose the previous replica map AFTER the new map is active so RimWorld never drops to 0 maps.
        if (oldParent != null && !ReferenceEquals(oldParent, parent))
        {
            try
            {
                Find.Selector?.ClearSelection();
                if (oldMap != null && !oldMap.Disposed)
                    Current.Game?.DeinitAndRemoveMap(oldMap, notifyPlayer: false);
                if (Find.WorldObjects != null && Find.WorldObjects.Contains(oldParent))
                    Find.WorldObjects.Remove(oldParent);
            }
            catch (Exception ex)
            {
                RimSphereLog.Warn("REPLICA", $"切换清理旧镜像地图告警：{ex.Message}");
            }
            if (Find.UIRoot is UIRoot_Play playUi && playUi.mapUI != null)
            {
                playUi.mapUI.colonistBar?.MarkColonistsDirty();
                MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged();
            }
        }

        ApplyHostClock(snap.HostTicksGame, snap.HostTimeSpeed, snap.HostGameStartAbsTick);
        ReplicaWorkProgress.Apply(snap.WorkProgress);
        ReplicaReadouts.Apply(map, snap.ColonyStatus);
        ApplyHostEnvironment(
            map,
            snap.HostOutdoorTemp,
            snap.HostWeatherDefName,
            snap.HostTileLong,
            snap.HostTileLat);
        DateReadout.Reset();

        ApplyHostRightPanel(snap.HostAlerts, snap.HostLetters);

        if (ShouldIsolatePureCoopReplica)
            CleanupPureCoopShellColony(map);
        World.SharedWorldSync.SyncRemoteSettlements(RimSphereRuntime.Settlements, RimSphereRuntime.LocalPlayerId);

        ReplicaFogSync.ApplySnapshotFog(map, snap.FogGrid);
        if (ModsConfig.OdysseyActive && snap.HostRenderWorld && map.Biome?.inVacuum == true)
        {
            try { map.GetComponent<VacuumComponent>()?.RebuildData(); }
            catch (Exception ex) { RimSphereLog.Warn("REPLICA", $"重建真空网格失败：{ex.Message}"); }
        }
        // Re-apply gas/snow/sand/pollution/conditions AFTER terrain setup so SetTerrain never wipes them.
        try { ReplicaEnvironmentSync.Apply(map, snap.ColonyStatus?.Environment); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 初始环境与气体同步失败：{ex.Message}", 507793); }
        try { ReplicaItemVisualSync.Apply(map, snap.ItemVisuals); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 初始物品外观同步失败：{ex.Message}", 508913); }

        // Unpack exact host colonist Scribe payload ONCE (preserves mod races/genes/hair/clothes/weapons/traits!).
        var unpackedColonists = new Dictionary<int, Pawn>();
        if (snap.ColonistScribeBlob != null && snap.ColonistScribeBlob.Length > 0 && snap.ColonistScribeThingIds.Count > 0)
        {
            try
            {
                List<Pawn> list = Transfer.ScribeTransferPacker.UnpackReplicaPawns(snap.ColonistScribeBlob, Faction.OfPlayer);
                int count = Math.Min(list.Count, snap.ColonistScribeThingIds.Count);
                for (int i = 0; i < count; i++)
                {
                    if (list[i] != null)
                        unpackedColonists[snap.ColonistScribeThingIds[i]] = list[i];
                }
                RimSphereLog.Diagnostic("REPLICA", $"已还原房主 {unpackedColonists.Count} 名殖民者完整外观与基因。");
            }
            catch (Exception ex)
            {
                RimSphereLog.Warn("REPLICA", $"还原房主殖民者 Scribe 失败，将回退轻量外观：{ex.Message}");
            }
        }

        // Start movement as soon as pawns exist. Object orders require their target to exist first.
        _spawningPawns = true;
        _buildingThings = true;
        for (int i = 0; i < snap.Pawns.Count; i++)
        {
            var look = snap.Pawns[i];
            var state = i < snap.PawnStates.Count ? snap.PawnStates[i] : null;
            unpackedColonists.TryGetValue(look.ThingId, out Pawn? exactPawn);
            ProgressiveBuildQueue.Enqueue(() =>
            {
                try
                {
                    SpawnReplicaPuppet(map, snap, look, state, exactPawn);
                }
                catch (Exception ex)
                {
                    RimSphereLog.Error("REPLICA", $"生成镜像人物失败（ID {look.ThingId}）", ex);
                }
            });
        }
        ProgressiveBuildQueue.Enqueue(() =>
        {
            _spawningPawns = false;
            int expected = snap.Pawns.Count(look => IsPlayerHumanlike(snap, look));
            int registered = map.mapPawns.FreeColonistsSpawned.Count(p => PuppetsByLocalPawn.ContainsKey(p));
            RimSphereLog.Diagnostic("REPLICA", $"镜像人物就绪 {PuppetsByRemoteId.Count}/{snap.Pawns.Count}，殖民者在册 {registered}/{expected}，待同步 {LoadingDeltas.Count} 帧，房主速度 {HostSpeed}。");
            if (Find.UIRoot is UIRoot_Play play && play.mapUI != null)
            {
                play.mapUI.colonistBar?.MarkColonistsDirty();
                MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged();
            }
        });

        // Build combat-essential things (buildings, fires, items) first, then blueprints/frames,
        // and decorative wild plants/filth last so structures & fires appear in the first frames.
        var priorityThings = new List<CompactThingRecord>();
        var blueprintThings = new List<CompactThingRecord>();
        var backgroundThings = new List<CompactThingRecord>();
        foreach (var t in snap.Things)
        {
            if ((t.Flags & 0x04) != 0)
            {
                blueprintThings.Add(t);
                continue;
            }
            ThingDef? def = DefDatabase<ThingDef>.GetNamedSilentFail(snap.ResolveDef(t.DefIdx));
            if (def != null && def.category is ThingCategory.Plant or ThingCategory.Filth)
                backgroundThings.Add(t);
            else
                priorityThings.Add(t);
        }
        foreach (var t in priorityThings)
        {
            var captured = t;
            ProgressiveBuildQueue.Enqueue(() => SpawnReplicaThing(map, snap, captured));
        }
        foreach (var t in blueprintThings)
        {
            var captured = t;
            ProgressiveBuildQueue.Enqueue(() => SpawnReplicaThing(map, snap, captured));
        }
        foreach (var t in backgroundThings)
        {
            var captured = t;
            ProgressiveBuildQueue.Enqueue(() => SpawnReplicaThing(map, snap, captured));
        }

        foreach (var d in snap.Designations)
        {
            var captured = d;
            ProgressiveBuildQueue.Enqueue(() => ApplyReplicaDesignation(map, snap.ResolveDef(captured.DesignationDefIdx), captured.CellX, captured.CellZ, captured.TargetThingId, captured.AuthorName, add: true));
        }
        ProgressiveBuildQueue.Enqueue(() => ReplicaReadouts.OnBuilt(map));
        CoopRecovery.Synced(snap.SettlementKey);
        RimSphereLog.Info("REPLICA", $"已进入「{snap.SettlementName}」镜像视图，正在渐进载入人物和建筑。");
    }

    internal static void ReceiveFromNetwork(ReplicaDeltaBatchPacket batch)
    {
        if (CoopRecovery.Waiting && (!CoopRecovery.Approved ||
            (!PendingAssemblies.ContainsKey(batch.SettlementKey) && _pendingEntrySnapshot == null))) return;
        bool current = string.Equals(ActiveSettlementKey, batch.SettlementKey, StringComparison.OrdinalIgnoreCase);
        if (current) Inbox.Observe(batch, Environment.TickCount64);
        Inbox.Add(batch, OnDeltaBatch, current && Inbox.QueueMs >= 300);
    }

    internal static void FlushMotion() => Inbox.Flush(OnDeltaBatch);

    internal static void ReportViewport() =>
        _viewport?.Tick(!_exitShellRequested && _pendingEntrySnapshot == null &&
            !PendingAssemblies.ContainsKey(ActiveSettlementKey) && !LongEventHandler.AnyEventNowOrWaiting);

    internal static void ApplyPreview(ReplicaMotionPreview frame)
    {
        if (!ShouldIsolatePureCoopReplica || HostSpeed is null or TimeSpeed.Paused ||
            !frame.Matches(ActiveSettlementKey, _lastOpenedSnapshotId) || _exitShellRequested ||
            _spawningPawns || LoadingDeltas.Count > 0 || LongEventHandler.AnyEventNowOrWaiting ||
            PendingAssemblies.ContainsKey(ActiveSettlementKey) || ActiveMap is not { Disposed: false } map)
            return;
        if (frame.HostMs <= _pauseStamp) return;
        if (frame.HostMs > _playbackHostMs)
        {
            _playbackHostMs = frame.HostMs;
            Playback.Receive(frame.HostMs, frame.ReceivedMs, false);
            ObserveInterval(true);
        }
        if (frame.HostMs > _lastPreviewStamp)
        {
            // Count one arrival per host update, even when a raid needs several datagrams.
            if (_previewReceivedMs > 0)
            {
                LastPreviewGap = Math.Max(0, frame.ReceivedMs - _previewReceivedMs);
                _peakPreviewGap = Math.Max(_peakPreviewGap, LastPreviewGap);
            }
            _previewReceivedMs = frame.ReceivedMs;
            _lastPreviewStamp = frame.HostMs;
            PreviewCount++;
        }
        foreach (var point in frame.Points)
        {
            if (!PuppetsByRemoteId.TryGetValue(point.Id, out var pawn) || !pawn.LocalPawn.Spawned ||
                point.X >= map.Size.x || point.Z >= map.Size.z) continue;
            PushPosition(map, pawn, frame.HostMs, point.X, point.Z, point.WalkRoute,
                (pawn.Flags & 14) == 8 || pawn.Walk.HasRoute);
        }
    }

    // UDP and TCP are independent. Apply every reliable gameplay change, but never
    // rewind a pawn's drawing to a position older than its own newest sample.
    private static void PushPosition(Map map, PuppetVisualState puppet, double stamp, float x, float z,
        uint route, bool moving)
    {
        if (!puppet.Walk.Push(stamp, x, z, puppet.CurrentDrawPos.x, puppet.CurrentDrawPos.z,
            route, map.Size.x, map.Size.z, moving, RimSphereMod.Settings.EnableRoutePlayback)) return;
        if (puppet.Walk.HasRoute) _routed++;
        puppet.TargetDrawPos = new Vector3(x, puppet.LocalPawn.def.Altitude, z);
    }

    private static void ObserveInterval(bool running)
    {
        _peakHostGapMs = Math.Max(_peakHostGapMs, Playback.HostIntervalMs);
        if (running) _peakRunningGapMs = Math.Max(_peakRunningGapMs, Playback.LastIntervalMs);
    }

    internal static void ObserveDrawing(PuppetVisualState state, Vector3 pos)
    {
        if ((!state.Walk.HasRoute && (state.Flags & 8) == 0) || HostSpeed == TimeSpeed.Paused) return;
        int frame = Time.frameCount;
        if (state.LastDrawFrame == frame) return;
        if (state.LastDrawFrame == frame - 1)
        {
            _draws++;
            bool still = state.LastDraw.x == pos.x && state.LastDraw.z == pos.z;
            if (still) _still++;
            if (state.Walk.UsingCoordinates)
            {
                _coordinateDraws++;
                if (still) _coordinateStill++;
                if (state.Walk.OutOfCoordinates) _coordinateEmpty++;
            }
            if (state.Walk.Extending) _extending++;
            if (state.Walk.Waiting) _waiting++;
        }
        state.LastDrawFrame = frame;
        state.LastDraw = pos;
    }

    public static void OnDeltaBatch(ReplicaDeltaBatchPacket batch)
    {
        // A stationary pawn won't be sent again after its last movement. Keep updates received
        // during the Play scene transition and progressive pawn creation, in TCP order.
        if (PendingAssemblies.ContainsKey(batch.SettlementKey) ||
            string.Equals(_pendingEntrySnapshot?.SettlementKey, batch.SettlementKey, StringComparison.OrdinalIgnoreCase) ||
            ((_spawningPawns || LoadingDeltas.Count > 0 || LongEventHandler.AnyEventNowOrWaiting) &&
             string.Equals(batch.SettlementKey, ActiveSettlementKey, StringComparison.OrdinalIgnoreCase)))
        {
            if (LoadingDeltas.Count >= 64) CompactLoadingDeltas();
            LoadingDeltas.Enqueue(batch);
            return;
        }
        ApplyDeltaBatch(batch);
    }

    private static void CompactLoadingDeltas()
    {
        if (LoadingDeltas.Count < 2) return;
        var latest = ReplicaCatchUp.MergeForPlayback(LoadingDeltas);
        LoadingDeltas.Clear();
        LoadingDeltas.Enqueue(latest);
    }

    // Apply one batch in host order.
    private static void ApplyDeltaBatch(ReplicaDeltaBatchPacket batch)
    {
        Map? map = ActiveMap;
        if (map == null || !CurrentReplica(map) || !string.Equals(batch.SettlementKey, ActiveSettlementKey, StringComparison.OrdinalIgnoreCase))
            return;

        double arrivalMs = batch.ReceivedAtMs > 0 ? batch.ReceivedAtMs : Environment.TickCount64;
        double frameMs = batch.HostFrameMs > 0 ? batch.HostFrameMs : arrivalMs;
        if (frameMs > _playbackHostMs || frameMs == _playbackHostMs && batch.HostTimeSpeed == (byte)TimeSpeed.Paused)
        {
            _playbackHostMs = frameMs;
            Playback.Receive(frameMs, arrivalMs, batch.HostTimeSpeed == (byte)TimeSpeed.Paused);
            ObserveInterval(batch.HostTimeSpeed != 0 && HostSpeed != TimeSpeed.Paused);
        }
        _framesSinceReport++;
        if (batch.HostTimeSpeed == (byte)TimeSpeed.Paused)
        {
            _pausedFrames++;
            _pauseStamp = (long)frameMs;
            _previewReceivedMs = LastPreviewGap = 0;
        }
        if (Time.realtimeSinceStartup >= _nextReport)
        {
            RimSphereLog.Diagnostic("REPLICA", $"本段处理 {_framesSinceReport} 帧（暂停 {_pausedFrames}），主连接收包最长间隔 {Inbox.PeakIntervalMs} ms，收件排队最长 {Inbox.PeakQueueMs} ms，运行中移动间隔 {_peakRunningGapMs:0} ms，房主帧时间差 {_peakHostGapMs:0} ms，客机主线程 {_peakViewerFrameMs:0} ms，往返 {RimSphereRuntime.Transport.PingMs} ms，移动快传 {UsingPreview}（累计 {PreviewCount}），抖动 {Playback.JitterMs:0} ms，目标缓冲 {Playback.BufferMs:0} ms，主连接序号间隔累计 {SkippedFrames}，本机合并 {Inbox.Coalesced}，过期折叠 {Inbox.Retired}，敌对 {PuppetsByRemoteId.Values.Count(p => ReplicaHostilityFlags.IsHostile(p.Flags))}。");
            RimSphereLog.Diagnostic("REPLICA", $"移动绘制 快传最长间隔 {_peakPreviewGap} ms，有路线的位置 {_routed} 次，屏内行走 {_draws} 人帧，其中相邻帧同位置 {_still}，沿路线续画 {_extending}，路线用尽或无速度 {_waiting}，坐标模式 {_coordinateDraws}，其中位置未变 {_coordinateStill}，已到末点 {_coordinateEmpty}，断档平滑恢复 {_recoveries} 次。");
            _coordinateDraws = _coordinateStill = _coordinateEmpty = _recoveries = 0;
            _peakPreviewGap = 0;
            _routed = _draws = _still = _extending = _waiting = 0;
            Inbox.ResetPeaks();
            _nextReport = Time.realtimeSinceStartup + 15f;
            _framesSinceReport = 0;
            _peakHostGapMs = _peakViewerFrameMs = _peakRunningGapMs = 0;
            _pausedFrames = 0;
        }
        ReplicaWorkProgress.Apply(batch.WorkProgress);
        if (batch.HasEnvSync || batch.HostTimeSpeed.HasValue)
        {
            LastHostFrameRealtime = Time.realtimeSinceStartup;
            HasSyncedHostClock = true;
            SyncedHostTicksGame = batch.HostTicksGame;
            if (batch.HasEnvSync)
            {
                SyncedHostGameStartAbsTick = batch.HostGameStartAbsTick;
                if (ShouldIsolatePureCoopReplica)
                    Current.Game.tickManager.gameStartAbsTick = batch.HostGameStartAbsTick;
            }
            if (batch.HostTimeSpeed is <= (byte)TimeSpeed.Ultrafast)
                HostSpeed = (TimeSpeed)batch.HostTimeSpeed.Value;
            Animation.Receive(batch.HostTicksGame, (byte)(HostSpeed ?? TimeSpeed.Paused), batch.HostFrameMs);
        }
        if (batch.HasEnvSync)
        {
            ApplyHostEnvironment(
                map,
                batch.HostOutdoorTemp,
                batch.HostWeatherDefName);
        }

        if (batch.HasRightPanelSync)
        {
            ApplyHostRightPanel(batch.HostAlerts, batch.HostLetters);
        }

        // Associate new pawns with their latest position before the budgeted spawn.
        List<MapDeltaEvent>? animalRoster = null;
        if (batch.CustomDeltaBlob.Length > 0)
        {
            foreach (var ev in MapDeltaEvent.DecodeList(batch.CustomDeltaBlob))
            {
                if (ev.Kind == MapDeltaEventKind.AnimalRoster)
                {
                    if (ev.Flags == 0) animalRoster = new();
                    animalRoster?.Add(ev);
                    continue;
                }
                if (ev.Kind is MapDeltaEventKind.PawnSpawned or MapDeltaEventKind.PawnDespawned)
                    animalRoster = null;
                if (ev.Kind == MapDeltaEventKind.PawnProfile)
                {
                    batch.ColonyStatus?.Pawns?.AttachProfile(ev);
                    continue;
                }
                if (ReplicaCueBudget.IsCue(ev.Kind))
                {
                    if (HasActiveReplica)
                        ReplicaLocalEffects.Receive(ev, batch.HostTicksGame, frameMs, arrivalMs);
                    continue;
                }
                if (ev.Kind == MapDeltaEventKind.PawnSelectionPath)
                {
                    if (PuppetsByRemoteId.TryGetValue(ev.ThingId, out var selected))
                        selected.SelectionPath.Receive(ev, map.Size.x, map.Size.z);
                    continue;
                }
                if (ev.Kind == MapDeltaEventKind.PawnSpawned)
                {
                    if (PuppetsByRemoteId.ContainsKey(ev.ThingId) || PendingPawns.ContainsKey(ev.ThingId)) continue;
                    var arrival = new Arrival(ev);
                    PendingPawns.Add(ev.ThingId, arrival);
                    Arrivals.Enqueue(arrival);
                    continue;
                }
                if (ev.Kind == MapDeltaEventKind.PawnDespawned) PendingPawns.Remove(ev.ThingId);
                // Preserve the order snapshot -> live work state while the
                // initial spawn and designation queues are still in flight.
                if (_buildingThings && ev.Kind is MapDeltaEventKind.DesignationAdded or MapDeltaEventKind.DesignationRemoved
                    or MapDeltaEventKind.PowerDevice or MapDeltaEventKind.PowerCircuit or MapDeltaEventKind.MiningPage
                    or MapDeltaEventKind.NeedLevel or MapDeltaEventKind.ModState)
                {
                    ProgressiveBuildQueue.Enqueue(() => ApplyDeltaEvent(map, ev));
                    continue;
                }
                if (_buildingThings && ev.Kind == MapDeltaEventKind.ThingDespawned && !RemoteIdToLocal.ContainsKey(ev.ThingId))
                    PendingSnapshotDespawns.Add(ev.ThingId);
                ApplyDeltaEvent(map, ev);
            }
        }

        // Reconcile only after new objects in this update have their remote IDs.
        if (batch.ColonyStatus?.FogMask is { Length: > 0 } mask)
            ReplicaFogSync.Apply(map, mask);
        // Record authoritative hits before ApplyHealth derives fallback numbers
        // from the same update. Ignore replayed frames for both types of cues.
        if (CombatTimeline.TryReceive(batch, frameMs))
            foreach (var fx in batch.CombatVisuals)
                if (fx.Kind == CombatVisualKind.DamagePulse)
                    ReplicaDamageNumbers.EmitFromVisual(fx);
        if (batch.ColonyStatus is { } status && !status.IsFogOnly())
            ReplicaReadouts.Apply(map, status, applySummary: batch.HasEnvSync);
        if (animalRoster != null) ApplyAnimalRoster(map, animalRoster);
        ReplicaReadouts.ApplyCombat(map, batch);
        foreach (var pd in batch.PawnDeltas)
        {
            if (PendingPawns.TryGetValue(pd.ThingId, out var arrival))
            {
                arrival.Latest = pd;
                arrival.FrameMs = frameMs;
            }
            else if (PuppetsByRemoteId.TryGetValue(pd.ThingId, out var puppet) && puppet.LocalPawn.Spawned)
            {
                if (!_loggedMovement && puppet.LocalPawn.Faction == Faction.OfPlayer &&
                    puppet.LocalPawn.Position != new IntVec3((int)pd.X, 0, (int)pd.Z))
                {
                    _loggedMovement = true;
                    RimSphereLog.Diagnostic("REPLICA", $"已应用房主人物移动，帧 {batch.Sequence}，tick {batch.HostTicksGame}。");
                }
                UpdatePuppet(map, puppet, pd, frameMs);
            }
        }
    }

    private static void UpdatePuppet(Map map, PuppetVisualState puppet, CompactPawnDelta pd, double frameMs)
    {
        IntVec3 cell = new((int)pd.X, 0, (int)pd.Z);
        if (!cell.InBounds(map)) return;
        var pawn = puppet.LocalPawn;
        puppet.SelectionPath.Observe(pd);
        bool moving = HostSpeed != TimeSpeed.Paused && (pd.Flags & 14) == 8;
        PushPosition(map, puppet, frameMs, pd.X, pd.Z, moving ? pd.WalkRoute : 0, moving);
        if (!moving) puppet.Walk.ConfirmStop(frameMs);
        puppet.HealthPercent = pd.HealthPercent;
        byte prevFlags = puppet.Flags;
        puppet.Flags = pd.Flags;
        if (ReplicaHostilityFlags.IsHostile(prevFlags) != ReplicaHostilityFlags.IsHostile(pd.Flags))
            ReplicaHostility.SyncHostilityFlip(map, pawn, ReplicaHostilityFlags.IsHostile(pd.Flags));
        ReplicaReadouts.ApplyOrders(puppet);
        pawn.Rotation = new Rot4(pd.Rotation);
        if (pawn.Position != cell) pawn.Position = cell;
        ReplicaPawnSync.ApplyDownedFlag(pawn, (pd.Flags & 0x02) != 0);
        if (pawn.needs?.mood is { } mood && MathF.Abs(mood.CurLevelPercentage - pd.MoodPercent / 100f) >= 0.03f)
            mood.CurLevel = Math.Clamp(pd.MoodPercent / 100f, 0.01f, 1f);
    }

    private static void ApplyHostClock(int ticks, byte? speed, int? startTick)
    {
        LastHostFrameRealtime = Time.realtimeSinceStartup;
        HasSyncedHostClock = true;
        SyncedHostTicksGame = ticks;
        if (startTick.HasValue) SyncedHostGameStartAbsTick = startTick.Value;
        HostSpeed = speed is <= (byte)TimeSpeed.Ultrafast ? (TimeSpeed)speed.Value : null;
        Animation.Start(ticks, (byte)(HostSpeed ?? TimeSpeed.Paused));
        if (!ShouldIsolatePureCoopReplica) return;
        TickManager clock = Current.Game.tickManager;
        if (startTick.HasValue) clock.gameStartAbsTick = startTick.Value;
        clock.DebugSetTicksGame(ticks);
    }

    private static void ApplyHostEnvironment(
        Map map,
        float outdoorTemp,
        string weatherDefName,
        float? tileLong = null,
        float? tileLat = null)
    {
        if (IsReplicaMap(map) && !map.Disposed && float.IsFinite(outdoorTemp))
        {
            SyncedHostOutdoorTemp = outdoorTemp;
            HasSyncedHostTemp = true;

            // The HUD reads Room.Temperature over visible terrain. Replica maps skip
            // native equalization, so existing rooms can retain the shell climate.
            // Refresh even at unchanged temperatures after roof or room changes.
            // New rooms start with the patched MapTemperature.OutdoorTemp.
            var rooms = map.regionGrid.AllRooms;
            for (int i = 0; i < rooms.Count; i++)
            {
                Room room = rooms[i];
                if (!room.Dereferenced && room.UsesOutdoorTemperature)
                    room.Temperature = outdoorTemp;
            }
        }

        if (tileLong.HasValue && tileLat.HasValue)
        {
            SyncedHostLongLat = new Vector2(tileLong.Value, tileLat.Value);
            HasSyncedHostLocation = true;
        }

        if (!string.IsNullOrEmpty(weatherDefName) && map.weatherManager != null)
        {
            WeatherDef? wd = DefDatabase<WeatherDef>.GetNamedSilentFail(weatherDefName);
            if (wd != null)
            {
                map.weatherManager.curWeather = wd;
                map.weatherManager.lastWeather = wd;
                map.weatherManager.curWeatherAge = 4000;
            }
        }
    }

    private static IntVec3 ComputeHostColonistsFocusCell(Map map, MapSnapshotData snap)
    {
        float sumX = 0f;
        float sumZ = 0f;
        int count = 0;
        for (int i = 0; i < snap.Pawns.Count && i < snap.PawnStates.Count; i++)
        {
            if (snap.Pawns[i].FactionTag != 1) continue;
            sumX += snap.PawnStates[i].X;
            sumZ += snap.PawnStates[i].Z;
            count++;
        }

        if (count == 0 && snap.PawnStates.Count > 0)
        {
            for (int i = 0; i < snap.PawnStates.Count; i++)
            {
                sumX += snap.PawnStates[i].X;
                sumZ += snap.PawnStates[i].Z;
                count++;
            }
        }

        if (count == 0) return map.Center;
        int cx = Math.Clamp((int)(sumX / count), 0, map.Size.x - 1);
        int cz = Math.Clamp((int)(sumZ / count), 0, map.Size.z - 1);
        return new IntVec3(cx, 0, cz);
    }

    private sealed class ReplicaMirrorLetter : StandardLetter
    {
        public int MatchedQuestId = -1;
        public int DeliveryId;
        public MapDeltaEvent? Target;

        private bool CanJump()
        {
            if (Target is not { } target || !CanReadHostLetters || !ReplicaLetters.Contains(this) ||
                Find.CurrentMap is not { } map || !CurrentReplica(map) || WorldRendererUtility.WorldSelected) return false;
            if (target.ThingId > 0)
            {
                if (!TryResolveRemoteThing(target.ThingId, out var thing) || !thing.Spawned || thing.Map != map ||
                    thing.Position.Fogged(map) || thing is Pawn p && p.IsHiddenFromPlayer()) return false;
                lookTargets = new LookTargets(thing);
            }
            else
            {
                var cell = new IntVec3(target.CellX, 0, target.CellZ);
                if (!cell.InBounds(map) || cell.Fogged(map)) return false;
                lookTargets = new LookTargets(cell, map);
            }
            return true;
        }

        public override void CheckForMouseOverTextAt(float topY)
        {
            if (Mouse.IsOver(new Rect(Verse.UI.screenWidth - 50f, topY, 38f, 30f)) && CanJump())
                lookTargets.TryHighlight();
            base.CheckForMouseOverTextAt(topY);
        }

        public override void Removed()
        {
            // Native close options and right click both call Find.LetterStack.RemoveLetter.
            // A visiting player's copy lives in the detached stack. Keep its delivery ID.
            if (ReplicaLetters.Remove(this) && inboxStack != localInbox)
                inboxStack?.LettersListForReading.Remove(this);
            base.Removed();
        }

        public override IEnumerable<DiaOption> Choices
        {
            get
            {
                yield return Option_Close;
                if (CanJump())
                {
                    var jump = Option_JumpToLocation;
                    jump.action = () =>
                    {
                        if (CanJump()) Option_JumpToLocation.action();
                    };
                    yield return jump;
                }
                if (MatchedQuestId >= 0 && ReplicaQuestSync.FindSynced(MatchedQuestId) != null)
                {
                    int targetId = MatchedQuestId;
                    yield return new DiaOption(RimText.Get("查看任务"))
                    {
                        action = () => ReplicaQuestSync.OpenQuestInTab(targetId),
                        resolveTree = true
                    };
                }
            }
        }
    }

    // Only redirect drawing. Serialization, letter delivery, the archive and outgoing
    // snapshots must always see the original home stack, including during GUI events.
    [HarmonyPatch(typeof(LetterStack), nameof(LetterStack.LettersOnGUI))]
    private static class Patch_VisitingInbox
    {
        private static bool Prefix(LetterStack __instance, float __0, ref float ___lastTopYInt)
        {
            if (__instance != localInbox || inboxStack == null || inboxStack == __instance ||
                !CurrentReplica(Find.CurrentMap) || WorldRendererUtility.WorldSelected || !CanReadHostLetters ||
                !string.Equals(inboxSettlement, ActiveSettlementKey, StringComparison.OrdinalIgnoreCase)) return true;
            inboxStack.LettersOnGUI(__0);
            ___lastTopYInt = inboxStack.LastTopY;
            return false;
        }
    }

    private static bool CanReadHostLetters => !IsSilentInspecting && UI.CoopAccess.IsManagingColony(ActiveSettlementKey) &&
        (CurrentPermissions & ColonyPermissionFlags.View) != 0;

    internal static void ResetLetterInbox()
    {
        inboxStack?.LettersListForReading.RemoveAll(ReplicaLetters.Contains);
        ReplicaLetters.Clear();
        ReceivedLetterIds.Clear();
        inboxStack = null;
        localInbox = null;
        inboxSettlement = "";
    }

    // Keep host notifications scoped to the active colony.
    private static void ApplyHostRightPanel(List<RemoteAlertDto> alerts, List<RemoteLetterDto> letters)
    {
        SyncedHostAlerts = alerts ?? new List<RemoteAlertDto>();
        ReplicaAlertNavigation.BeginPanel();
        HasSyncedHostAlerts = true;

        if (!CanReadHostLetters || Find.LetterStack == null)
            return;

        try
        {
            // Letters are deliveries, never a replacement for this player's inbox.
            // Keep the IDs when the same world refreshes its snapshot, including
            // IDs whose local copies the player has already opened or dismissed.
            if (inboxStack == null || localInbox != Find.LetterStack ||
                (inboxStack == localInbox) != ShouldIsolatePureCoopReplica ||
                !string.Equals(inboxSettlement, ActiveSettlementKey, StringComparison.OrdinalIgnoreCase))
            {
                ResetLetterInbox();
                localInbox = Find.LetterStack;
                inboxStack = ShouldIsolatePureCoopReplica ? localInbox : new LetterStack();
                inboxSettlement = ActiveSettlementKey;
            }
            var localLetters = inboxStack.LettersListForReading;
            ReplicaLetters.RemoveWhere(l => !localLetters.Contains(l));
            if (letters == null || letters.Count == 0) return;

            foreach (var dto in letters)
            {
                if (dto == null || string.IsNullOrEmpty(dto.Label) || ReceivedLetterIds.Contains(dto.Id)) continue;
                try
                {
                    LetterDef? targetDef = !string.IsNullOrEmpty(dto.DefName)
                        ? DefDatabase<LetterDef>.GetNamedSilentFail(dto.DefName)
                        : null;
                    if (targetDef == null || targetDef.letterClass != typeof(StandardLetter))
                        targetDef = LetterDefOf.NeutralEvent;

                    int matchedQuestId = -1;
                    ReplicaQuestSync.TryMatchQuestForLetter(dto.Label, dto.Text, out matchedQuestId);
                    var cl = new ReplicaMirrorLetter
                    {
                        ID = inboxStack == localInbox ? Find.UniqueIDsManager?.GetNextLetterID() ?? dto.Id : dto.Id,
                        def = targetDef,
                        Label = dto.Label,
                        Text = dto.Text ?? string.Empty,
                        arrivalTick = Find.TickManager?.TicksGame ?? 0,
                        arrivalTime = Time.time,
                        MatchedQuestId = matchedQuestId,
                        DeliveryId = dto.Id
                    };
                    localLetters.Add(cl);
                    ReplicaLetters.Add(cl);
                    ReceivedLetterIds.Add(dto.Id);
                }
                catch (Exception e)
                {
                    Log.WarningOnce($"[RimSphere] 无法显示一封共管信件：{e.Message}", 515831);
                }
            }
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("REPLICA", $"同步右侧信件异常：{ex.Message}");
        }
    }

    internal static void FinishShellExit()
    {
        if (!_exitShellRequested || LongEventHandler.AnyEventNowOrWaiting) return;
        _exitShellRequested = false;
        if (ShouldIsolatePureCoopReplica && Current.ProgramState == ProgramState.Playing)
            GenScene.GoToMainMenu();
    }

    // Share frame time between pending work and movement playback.
    public static void TickFrameBudgetAndInterpolation()
    {
        // Never touch maps, cleanup, or pending snapshot while RimWorld is executing a LongEvent.
        if (LongEventHandler.AnyEventNowOrWaiting)
            return;

        if (_exitShellRequested && Current.ProgramState == ProgramState.Playing && ShouldIsolatePureCoopReplica) return;

        if (Current.ProgramState == ProgramState.Entry && !_bootstrappingPureCoopPlay)
        {
            if (ActiveParent != null || !string.IsNullOrEmpty(ActiveSettlementKey) || _shellGame != null)
                CloseReplica(notifyServer: false);
            _shellGame = null;
            _exitShellRequested = false;
            return;
        }

        if (Current.ProgramState == ProgramState.Playing)
        {
            if (Find.CurrentMap is { Disposed: false, IsPlayerHome: true } curHome && !IsReplicaMap(curHome))
                _lastHomeMap = curHome;

            if (_pendingEntrySnapshot != null || (!string.IsNullOrEmpty(_pendingEntrySettlementKey) && !HasActiveReplica))
                TryConsumePendingEntryReplica();

            if (HasActiveReplica && ShouldIsolatePureCoopReplica && Find.Maps != null && Find.Maps.Count > 1)
                CleanupPureCoopShellColony(ActiveMap!);
        }

        if (CoopRecovery.Waiting) return;
        // 1. Progressive frame-budgeted construction (<= 5ms per frame).
        if ((ProgressiveBuildQueue.Count > 0 || Arrivals.Count > 0) && HasActiveReplica)
        {
            var sw = Stopwatch.StartNew();
            var map = ActiveMap!;
            while (sw.Elapsed.TotalMilliseconds < BuildBudgetMsPerFrame && Arrivals.TryDequeue(out var item))
            {
                int id = item.Spawn.ThingId;
                if (!PendingPawns.TryGetValue(id, out var active) || active != item) continue;
                PendingPawns.Remove(id);
                ApplyDeltaEvent(map, item.Spawn);
                if (item.Latest != null && PuppetsByRemoteId.TryGetValue(id, out var spawned))
                    UpdatePuppet(map, spawned, item.Latest, item.FrameMs);
            }
            while (ProgressiveBuildQueue.Count > 0 && sw.Elapsed.TotalMilliseconds < BuildBudgetMsPerFrame)
            {
                try
                {
                    ProgressiveBuildQueue.Dequeue()();
                }
                catch
                {
                    // Single unknown mod entity error never aborts replica construction.
                }
            }
        }

        if (ProgressiveBuildQueue.Count == 0 && _buildingThings)
        {
            _buildingThings = false;
            ReplicaBandSync.DirtySeeBelow(ActiveMap);
        }
        if (!_spawningPawns && _pendingEntrySnapshot == null && HasActiveReplica && !PendingAssemblies.ContainsKey(ActiveSettlementKey))
        {
            if (LoadingDeltas.Count > 1) CompactLoadingDeltas();
            while (LoadingDeltas.TryDequeue(out var batch))
                ApplyDeltaBatch(batch);
            TravelPortraits.Tick();
        }

        // Keep multiple movement samples even when the transport drains a burst in one frame.
        float dt = Math.Clamp(Time.unscaledDeltaTime, 0.001f, 0.1f);
        if (HasActiveReplica && Animation.Initialized)
        {
            Animation.Advance(dt * 1000d);
            if (ShouldIsolatePureCoopReplica)
                Current.Game.tickManager.DebugSetTicksGame(Animation.DisplayTick);
        }
        if (HasActiveReplica && ActiveMap is { Disposed: false } repMap && repMap.flecks != null &&
            HostSpeed != TimeSpeed.Paused)
        {
            _fleckTickAccum += Math.Clamp(VisualDeltaTicks > 0 ? VisualDeltaTicks : dt * 60d, 0d, 12d);
            int fleckSteps = 0;
            while (_fleckTickAccum >= 1d && fleckSteps < 8)
            {
                _fleckTickAccum -= 1d;
                fleckSteps++;
                try { repMap.flecks.FleckManagerTick(); }
                catch { _fleckTickAccum = 0d; break; }
            }
        }
        double timeMs = Playback.Advance(dt * 1000);
        CombatTimeline.Advance(timeMs, dt * 1000);
        RouteCount = CoordinateCount = 0;
        foreach (var puppet in PuppetsByRemoteId.Values)
        {
            if (!puppet.Track.HasSamples) continue;
            if (HostSpeed != TimeSpeed.Paused && puppet.Walk.NeedsRecovery)
            {
                bool clear = ActiveMap is { Disposed: false } active &&
                    ClearRecoverySegment(active, puppet.CurrentDrawPos, puppet.TargetDrawPos);
                puppet.Walk.Recover(clear);
                if (clear) _recoveries++;
            }
            var point = puppet.Walk.Advance(timeMs, dt * 1000d, HostSpeed == TimeSpeed.Paused);
            if (puppet.Walk.HasRoute) RouteCount++;
            else if (puppet.Walk.UsingCoordinates) CoordinateCount++;
            puppet.CurrentDrawPos = new Vector3(point.X, puppet.TargetDrawPos.y, point.Z);
        }
        ReplicaWeaponVisuals.Advance(CombatTimeline);
        ReplicaLocalEffects.Update(timeMs);
    }

    // Check each cell touched by the short correction, including both neighbours
    // at a grid corner. Do not run the game's pathfinder or open a door locally.
    private static bool ClearRecoverySegment(Map map, Vector3 from, Vector3 to)
    {
        int x = (int)from.x, z = (int)from.z, tx = (int)to.x, tz = (int)to.z;
        float dx = to.x - from.x, dz = to.z - from.z;
        int sx = Math.Sign(dx), sz = Math.Sign(dz);
        bool Open(int a, int b)
        {
            IntVec3 cell = new(a, 0, b);
            return cell.InBounds(map) && !cell.Fogged(map) && cell.Walkable(map) &&
                cell.GetEdifice(map) is not Building_Door;
        }
        if (!Open(x, z)) return false;
        for (int steps = 0; steps < 16 && (x != tx || z != tz); steps++)
        {
            float crossX = x == tx ? float.PositiveInfinity : (x + (sx > 0 ? 1 : 0) - from.x) / dx;
            float crossZ = z == tz ? float.PositiveInfinity : (z + (sz > 0 ? 1 : 0) - from.z) / dz;
            if (Math.Abs(crossX - crossZ) < .00001f)
            {
                if (!Open(x + sx, z) || !Open(x, z + sz)) return false;
                x += sx;
                z += sz;
            }
            else if (crossX < crossZ) x += sx;
            else z += sz;
            if (!Open(x, z)) return false;
        }
        return x == tx && z == tz;
    }

    public static void DrawReplicaOverlays(Map map)
    {
        if (!IsReplicaMap(map)) return;
        ReplicaWorkProgress.Draw(map);
        if (map == ActiveMap && map == Find.CurrentMap)
        {
            ReplicaShotRenderer.Draw(map, CombatTimeline);
            ReplicaWeaponVisuals.DrawAimOverlays(map);
            ReplicaModVisualThingSync.Draw(map);
        }
    }

    private static void DestroyContainedPawns(IThingHolder holder)
    {
        var tmpContained = new List<Thing>();
        try
        {
            ThingOwnerUtility.GetAllThingsRecursively(holder, tmpContained);
            foreach (Thing contained in tmpContained)
            {
                if (contained is Pawn p && !PuppetsByLocalPawn.ContainsKey(p))
                {
                    try
                    {
                        if (!p.Destroyed) p.Destroy(DestroyMode.Vanish);
                    }
                    catch
                    {
                    }
                }
            }
        }
        catch
        {
        }
    }

    // Release the temporary map used during direct co-op entry.
    private static void CleanupPureCoopShellColony(Map replicaMap)
    {
        try
        {
            if (Find.GameInitData?.startingAndOptionalPawns != null && Find.GameInitData.startingAndOptionalPawns.Count > 0)
            {
                foreach (Pawn p in Find.GameInitData.startingAndOptionalPawns.ToList())
                {
                    if (p != null && !PuppetsByLocalPawn.ContainsKey(p))
                    {
                        try
                        {
                            if (!p.Destroyed) p.Destroy(DestroyMode.Vanish);
                        }
                        catch
                        {
                        }
                    }
                }
                Find.GameInitData.startingAndOptionalPawns.Clear();
            }

            var shellMaps = Find.Maps?.Where(m => m != replicaMap && !IsReplicaMap(m)).ToList() ?? new List<Map>();
            foreach (Map shellMap in shellMaps)
            {
                try
                {
                    // Destroy pawns hidden inside DropPodIncoming / IThingHolder skyfallers before they land.
                    var allShellThings = shellMap.listerThings?.AllThings?.ToList() ?? new List<Thing>();
                    foreach (Thing st in allShellThings)
                    {
                        if (st is IThingHolder holder)
                            DestroyContainedPawns(holder);

                        if (st is Skyfaller sf)
                        {
                            try
                            {
                                if (!sf.Destroyed) sf.Destroy(DestroyMode.Vanish);
                            }
                            catch
                            {
                            }
                        }
                    }

                    var shellPawns = shellMap.mapPawns?.AllPawns?.ToList() ?? new List<Pawn>();
                    foreach (Pawn p in shellPawns)
                    {
                        if (p == null || PuppetsByLocalPawn.ContainsKey(p)) continue;
                        try
                        {
                            if (!p.Destroyed)
                                p.Destroy(DestroyMode.Vanish);
                        }
                        catch
                        {
                        }
                    }

                    if (Current.Game != null && Current.Game.CurrentMap != replicaMap)
                        Current.Game.CurrentMap = replicaMap;

                    MapParent? shellParent = shellMap.Parent;
                    Current.Game?.DeinitAndRemoveMap(shellMap, notifyPlayer: false);
                    if (shellParent != null && Find.WorldObjects != null && Find.WorldObjects.Contains(shellParent))
                        Find.WorldObjects.Remove(shellParent);
                }
                catch (Exception ex)
                {
                    RimSphereLog.Warn("REPLICA", $"清理纯共管临时壳地图异常：{ex.Message}");
                }
            }

            if (Find.WorldPawns != null)
            {
                var leftover = Find.WorldPawns.AllPawnsAliveOrDead
                    .Where(p => p != null && p.Faction == Faction.OfPlayer && !PuppetsByLocalPawn.ContainsKey(p))
                    .ToList();
                foreach (Pawn p in leftover)
                {
                    try
                    {
                        if (Find.WorldPawns.Contains(p))
                            Find.WorldPawns.RemovePawn(p);
                        if (!p.Destroyed) p.Destroy(DestroyMode.Vanish);
                    }
                    catch
                    {
                    }
                }
            }

            Find.ColonistBar?.MarkColonistsDirty();
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("REPLICA", $"清理纯共管临时殖民地失败：{ex.Message}");
        }
    }

    private static bool IsUnsafeBareSpawnDef(ThingDef def)
    {
        Type? tc = def.thingClass;
        if (tc == null) return false;
        return typeof(Corpse).IsAssignableFrom(tc)
               || typeof(MinifiedThing).IsAssignableFrom(tc)
               || typeof(Blueprint_Install).IsAssignableFrom(tc)
               || typeof(UnfinishedThing).IsAssignableFrom(tc);
    }

    private static void SpawnReplicaThing(Map map, MapSnapshotData snap, CompactThingRecord rec)
    {
        if (PendingSnapshotDespawns.Remove(rec.ThingId) || RemoteIdToLocal.ContainsKey(rec.ThingId)) return;
        ThingDef? def = DefDatabase<ThingDef>.GetNamedSilentFail(snap.ResolveDef(rec.DefIdx));
        if (def == null) return;

        SpawnReplicaThingInternal(
            map,
            rec.ThingId,
            def,
            snap.ResolveDef(rec.StuffIdx),
            new IntVec3(rec.CellX, 0, rec.CellZ),
            rec.Rotation,
            rec.StackCount,
            rec.HitPoints,
            rec.Flags,
            rec.FactionTag,
            rec.AuthorName);
    }

    // Resolve the definition before placing a mirrored object.
    private static void SpawnReplicaThingInternal(
        Map map,
        int remoteThingId,
        ThingDef def,
        string stuffName,
        IntVec3 cell,
        byte rot,
        int stackCount,
        int hitPoints,
        byte flags,
        byte factionTag,
        string authorName)
    {
        if (def == null || IsUnsafeBareSpawnDef(def) || !cell.InBounds(map)) return;

        if (RemoteIdToLocal.TryGetValue(remoteThingId, out var prev))
        {
            RemoteIdToLocal.Remove(remoteThingId);
            LocalToRemoteId.Remove(prev);
            if (!prev.Destroyed) prev.Destroy(DestroyMode.Vanish);
        }

        // Blueprint_Build stores material in stuffToUse (not Thing.Stuff) and def.MadeFromStuff is false.
        if (def.IsBlueprint && def.thingClass != null && typeof(Blueprint_Build).IsAssignableFrom(def.thingClass))
        {
            try
            {
                ThingDef? stuffToUse = null;
                if (def.entityDefToBuild is ThingDef buildTd && buildTd.MadeFromStuff)
                {
                    stuffToUse = string.IsNullOrEmpty(stuffName)
                        ? GenStuff.DefaultStuffFor(buildTd)
                        : (DefDatabase<ThingDef>.GetNamedSilentFail(stuffName) ?? GenStuff.DefaultStuffFor(buildTd));
                }

                var bp = (Blueprint_Build)ThingMaker.MakeThing(def);
                bp.stuffToUse = stuffToUse;
                bp.SetFactionDirect(Faction.OfPlayer);
                GenSpawn.Spawn(bp, cell, map, new Rot4(rot), WipeMode.Vanish, respawningAfterLoad: true);
                bp.DirtyMapMesh(map);
                if (def.CanAffectLinker)
                    map.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Things, regenAdjacentCells: true, regenAdjacentSections: false);
                ReplicaForbidState.Apply(bp, (flags & 1) != 0);

                RegisterReplicaThing(remoteThingId, bp);
                if (!string.IsNullOrEmpty(authorName))
                    PlanAttributionTracker.RecordThingAuthor(remoteThingId, authorName);
            }
            catch (Exception ex)
            {
                RimSphereLog.Warn("REPLICA", $"生成蓝图失败 ({def.defName} @ {cell}): {ex.Message}");
            }
            return;
        }

        ThingDef? stuff = null;
        if (def.MadeFromStuff)
        {
            stuff = string.IsNullOrEmpty(stuffName)
                ? GenStuff.DefaultStuffFor(def)
                : (DefDatabase<ThingDef>.GetNamedSilentFail(stuffName) ?? GenStuff.DefaultStuffFor(def));
        }

        Thing thing = ReplicaItemSync.MakeDisplayThing(def, stuff);
        ReplicaItemSync.ApplyQuality(thing, thing is Building_Door ? (byte)(flags & ~ReplicaDoor.Held) : flags);
        float? fireSizeToApply = null;
        if (thing is Fire spawnFire)
        {
            fireSizeToApply = Math.Clamp((stackCount >= 10 ? stackCount : 50) / 100f, 0.1f, 1.75f);
            spawnFire.fireSize = fireSizeToApply.Value;
        }
        // Set growth before the first terrain section is printed. Plants otherwise
        // keep the game's 15% seedling default until a later crop update.
        else if (thing is Plant plant && ReplicaPlantState.TryUnpack(stackCount, out var growth, out var sown))
        {
            plant.sown = sown;
            plant.Growth = growth;
        }
        else if (stackCount > 1 && def.stackLimit > 1)
            thing.stackCount = Math.Clamp(stackCount, 1, def.stackLimit);
        if (hitPoints > 0 && def.useHitPoints)
            thing.HitPoints = Math.Clamp(hitPoints, 1, thing.MaxHitPoints);
        if ((factionTag == 1 || (flags & 0x08) != 0 || def.IsFrame) && (def.CanHaveFaction || def.IsFrame))
            thing.SetFactionDirect(Faction.OfPlayer);
        else if (factionTag == 3 && def.CanHaveFaction)
            thing.SetFactionDirect(ReplicaHostility.GetShadowFaction(FactionDefOf.Mechanoid?.defName ?? "", "", FactionRelationKind.Hostile));
        else if (factionTag == 2 && def.CanHaveFaction)
            thing.SetFactionDirect(ReplicaHostility.GetShadowFaction("", "", FactionRelationKind.Neutral));

        if (thing.def.category == ThingCategory.Item)
            ReplicaForbidState.Apply(thing, (flags & 1) != 0);
        if (!ReplicaItemSync.TrySpawnExact(map, thing, cell, rot))
            GenSpawn.Spawn(thing, cell, map, new Rot4(rot), WipeMode.Vanish, respawningAfterLoad: true);
        if (fireSizeToApply.HasValue && thing is Fire spawnedFire)
            spawnedFire.fireSize = fireSizeToApply.Value;
        if (thing is Building_Door door) ApplyDoor(door, flags);
        if (thing is ThingWithComps)
            ReplicaForbidState.Apply(thing, (flags & 1) != 0);

        RegisterReplicaThing(remoteThingId, thing);
        if (!string.IsNullOrEmpty(authorName))
            PlanAttributionTracker.RecordThingAuthor(remoteThingId, authorName);
    }

    private static void ApplyDoor(Building_Door door, byte flags)
    {
        bool open = (flags & 0x02) != 0;
        DoorOpen(door) = open;
        ReplicaDoor.Apply(door, flags);
        DoorTicks(door) = open ? door.TicksToOpenNow : 0;
    }

    private static Color RgbaToColor(uint rgba) => new(
        ((rgba >> 24) & 0xFF) / 255f,
        ((rgba >> 16) & 0xFF) / 255f,
        ((rgba >> 8) & 0xFF) / 255f,
        (rgba & 0xFF) / 255f);

    private static bool IsPlayerHumanlike(MapSnapshotData snap, CompactPawnLook look) =>
        look.FactionTag == 1 && (snap.ColonistScribeThingIds.Contains(look.ThingId) ||
            DefDatabase<ThingDef>.GetNamedSilentFail(snap.ResolveDef(look.RaceDefIdx))?.race?.Humanlike == true);

    // A continuous random age cannot hit a single allowed value reliably.
    // Such modded kinds would exhaust the game's 300 retries for each puppet.
    // The host's age ticks are still applied by ReplicaPawnProfile afterwards.
    internal static float? FixedKindAge(PawnKindDef kind) =>
        kind.minGenerationAge == kind.maxGenerationAge && kind.minGenerationAge >= 0
            ? kind.minGenerationAge : null;

    // Create the local pawn used to display the host's character.
    private static void SpawnReplicaPuppet(Map map, MapSnapshotData snap, CompactPawnLook look, CompactPawnDelta? state, Pawn? exactPawn)
    {
        bool colonist = IsPlayerHumanlike(snap, look);
        float x = state?.X ?? map.Center.x;
        float z = state?.Z ?? map.Center.z;
        IntVec3 cell = new IntVec3((int)x, 0, (int)z);
        if (!cell.InBounds(map)) cell = map.Center;

        // Prefer the original pawn. Fall back to the matching kind, and finally to
        // a basic colonist if the modded kind itself cannot be generated locally.
        Pawn? pawn = null;
        for (int attempt = exactPawn == null ? 1 : 0; ; attempt++)
        {
            try
            {
                if (attempt == 0)
                {
                    pawn = exactPawn!;
                    if (!ReplicaPawnRegistration.ReadyForSpawn(pawn))
                        throw new InvalidOperationException(RimText.Get("完整人物缺少必需组件或无法作为活动人物生成。"));
                    if (pawn.Faction != Faction.OfPlayer) pawn.SetFactionDirect(Faction.OfPlayer);
                    RestoreReplicaGear(pawn, snap, look, generated: false);
                }
                else
                {
                    var kind = attempt == 2 ? PawnKindDefOf.Colonist :
                        DefDatabase<PawnKindDef>.GetNamedSilentFail(snap.ResolveDef(look.KindDefIdx)) ?? PawnKindDefOf.Colonist;
                    pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, ReplicaHostility.FactionFor(look.FactionTag),
                        PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, allowDead: false, allowDowned: !colonist,
                        canGeneratePawnRelations: false, fixedBiologicalAge: FixedKindAge(kind),
                        fixedGender: look.Gender is 1 or 2 ? (Gender)look.Gender : null));
                    if (pawn.health?.hediffSet != null)
                    {
                        pawn.health.hediffSet.hediffs.Clear();
                        pawn.health.hediffSet.DirtyCache();
                    }
                    if (attempt == 1) ApplyFallbackPawnAppearance(pawn, snap, look);
                    RestoreReplicaGear(pawn, snap, look, generated: true);
                }
                if (!string.IsNullOrEmpty(look.DisplayName) && (attempt != 0 || pawn.Name == null))
                    pawn.Name = new NameSingle(look.DisplayName);
                if (look.FactionTag == 1) pawn.playerSettings ??= new Pawn_PlayerSettings(pawn);
                if (pawn.playerSettings != null) pawn.playerSettings.displayOrder = look.DisplayOrder;
                if (pawn.needs?.mood != null)
                    pawn.needs.mood.CurLevel = Math.Clamp((state?.MoodPercent ?? look.MoodPercent) / 100f, 0.01f, 1f);
                if (colonist && pawn.Faction != Faction.OfPlayer)
                    throw new InvalidOperationException(RimText.Get("镜像人物未加入本地玩家派系。"));
                ReplicaPawnRegistration.Spawn(map, pawn, cell, new Rot4(state?.Rotation ?? 2), look.ThingId, attempt == 0);
                break;
            }
            catch (Exception ex)
            {
                if (pawn != null) ReplicaPawnRegistration.DiscardFailedSpawn(map, pawn);
                if (attempt >= (colonist ? 2 : 1)) throw;
                RimSphereLog.Warn("REPLICA", $"镜像人物 {look.ThingId} 生成未完成，改用{(attempt == 0 ? "轻量外观" : "基础殖民者")}：{ex}");
                pawn = null;
            }
        }
        try
        {
            pawn.Drawer?.renderer?.SetAllGraphicsDirty();
            PortraitsCache.SetDirty(pawn);
        }
        catch
        {
        }

        var pState = new PuppetVisualState
        {
            RemoteThingId = look.ThingId,
            LocalPawn = pawn,
            CurrentDrawPos = new Vector3(x, pawn.def.Altitude, z),
            TargetDrawPos = new Vector3(x, pawn.def.Altitude, z),
            HealthPercent = state?.HealthPercent ?? 100,
            Flags = state?.Flags ?? (look.FactionTag == 3 ? ReplicaHostilityFlags.Hostile : (byte)0),
            LockedToHost = look.LockedToHost,
            DisplayName = look.DisplayName
        };

        RegisterReplicaThing(look.ThingId, pawn);
        PuppetsByRemoteId[look.ThingId] = pState;
        PuppetsByLocalPawn[pawn] = pState;
        if (look.FactionTag != 1 &&
            ReplicaHostility.ProvisionalFactionFor(ReplicaHostilityFlags.PackSpawn(look.FactionTag, ReplicaHostilityFlags.IsHostile(pState.Flags))) is { } provFaction &&
            pawn.Faction != provFaction)
            ReplicaHostility.ApplyPawnFaction(map, pawn, provFaction);
        if (state != null) ReplicaPawnSync.ApplyDownedFlag(pawn, (state.Flags & 0x02) != 0);
        ReplicaReadouts.Bind(pState);
        if (look.FactionTag == 1 && Find.UIRoot is UIRoot_Play play)
            play.mapUI?.colonistBar?.MarkColonistsDirty();
    }

    internal static void ApplyFallbackPawnAppearance(Pawn pawn, MapSnapshotData snap, CompactPawnLook look)
    {
        try
        {
            if (pawn.story != null)
            {
                string hairName = snap.ResolveDef(look.HairDefIdx);
                if (!string.IsNullOrEmpty(hairName))
                {
                    HairDef? hd = DefDatabase<HairDef>.GetNamedSilentFail(hairName);
                    if (hd != null) pawn.story.hairDef = hd;
                }

                string headName = snap.ResolveDef(look.HeadTypeDefIdx);
                if (!string.IsNullOrEmpty(headName))
                {
                    HeadTypeDef? htd = DefDatabase<HeadTypeDef>.GetNamedSilentFail(headName);
                    if (htd != null) pawn.story.headType = htd;
                }

                string bodyName = snap.ResolveDef(look.BodyTypeDefIdx);
                if (!string.IsNullOrEmpty(bodyName))
                {
                    BodyTypeDef? btd = DefDatabase<BodyTypeDef>.GetNamedSilentFail(bodyName);
                    if (btd != null) pawn.story.bodyType = btd;
                }

                if (look.HairColorRgba != 0)
                    pawn.story.HairColor = RgbaToColor(look.HairColorRgba);
                if (look.SkinColorRgba != 0)
                    pawn.story.skinColorOverride = RgbaToColor(look.SkinColorRgba);
            }

            if (ModsConfig.BiotechActive && pawn.genes != null)
            {
                string xenoName = snap.ResolveDef(look.XenotypeDefIdx);
                if (!string.IsNullOrEmpty(xenoName))
                {
                    XenotypeDef? xd = DefDatabase<XenotypeDef>.GetNamedSilentFail(xenoName);
                    if (xd != null) pawn.genes.SetXenotype(xd);
                }
            }

        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("REPLICA", $"镜像人物 {look.ThingId} 轻量外观部分不可用：{ex.Message}");
        }
    }

    internal static void RestoreReplicaGear(Pawn pawn, MapSnapshotData snap, CompactPawnLook look, bool generated)
    {
        try
        {
            if (generated && pawn.RaceProps.Humanlike) ReplicaPawnSync.ClearGeneratedGear(pawn);
            if (pawn.apparel != null && look.ApparelDefIdxs.Count > 0)
            {
                // Keep all valid Scribe apparel (including quality, style and colors).
                var existing = pawn.apparel.WornApparel.Select(a => a.def).ToList();
                foreach (ushort idx in look.ApparelDefIdxs)
                {
                    ThingDef? ad = DefDatabase<ThingDef>.GetNamedSilentFail(snap.ResolveDef(idx));
                    if (ad == null || !ad.IsApparel || existing.Remove(ad)) continue;
                    try
                    {
                        ThingDef? st = ad.MadeFromStuff ? GenStuff.DefaultStuffFor(ad) : null;
                        if (ThingMaker.MakeThing(ad, st) is Apparel ap)
                            pawn.apparel.Wear(ap, dropReplacedApparel: false);
                    }
                    catch (Exception ex)
                    {
                        Log.WarningOnce($"[RimSphere] 镜像服装 {ad.defName} 无法补齐：{ex.Message}", 920113 + ad.index);
                    }
                }
            }

            if (pawn.equipment != null && look.WeaponDefIdx != 0 && (generated || pawn.equipment.Primary == null))
            {
                ThingDef? wd = DefDatabase<ThingDef>.GetNamedSilentFail(snap.ResolveDef(look.WeaponDefIdx));
                if (wd != null && wd.IsWeapon && pawn.equipment.Primary?.def != wd)
                {
                    ThingDef? st = wd.MadeFromStuff ? GenStuff.DefaultStuffFor(wd) : null;
                    if (ThingMaker.MakeThing(wd, st) is ThingWithComps eq)
                    {
                        if (generated) pawn.equipment.DestroyAllEquipment();
                        pawn.equipment.AddEquipment(eq);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("REPLICA", $"镜像人物 {look.ThingId} 装备部分不可用：{ex.Message}");
        }
    }

    // Route each delta to the matching map subsystem.
    private static void ApplyDeltaEvent(Map map, MapDeltaEvent ev)
    {
        try
        {
            switch (ev.Kind)
            {
                case MapDeltaEventKind.ModState:
                    Compat.ModSyncBridge.Restore(map, ev);
                    break;
                case MapDeltaEventKind.AlertTarget:
                    ReplicaAlertNavigation.Receive(ev);
                    break;
                case MapDeltaEventKind.LetterTarget:
                    if (CanReadHostLetters && CurrentReplica(map))
                        foreach (var letter in ReplicaLetters.OfType<ReplicaMirrorLetter>())
                            if (letter.DeliveryId == ev.IntValue) letter.Target = ev;
                    break;
                case MapDeltaEventKind.NeedLevel:
                    if (TryResolveRemoteThing(ev.ThingId, out var targetNeed) && targetNeed is Pawn pawnNeed &&
                        pawnNeed.Map == map && ev.IntValue is >= 0 and <= 10000 &&
                        pawnNeed.needs?.AllNeeds.FirstOrDefault(n => n.def.defName == ev.DefName) is { } need)
                        need.CurLevelPercentage = ev.IntValue / 10000f;
                    break;
                case MapDeltaEventKind.MiningPage:
                case MapDeltaEventKind.PowerCircuit:
                case MapDeltaEventKind.PowerDevice:
                    ReplicaWorkState.Apply(map, ev);
                    break;
                case MapDeltaEventKind.ThingDespawned:
                case MapDeltaEventKind.PawnDespawned:
                    ReplicaWorkState.Forget(ev.ThingId);
                    PendingPawnHydrates.Remove(ev.ThingId);
                    if (RemoteIdToLocal.TryGetValue(ev.ThingId, out var existing))
                    {
                        RemoteIdToLocal.Remove(ev.ThingId);
                        LocalToRemoteId.Remove(existing);
                        if (existing is Pawn p)
                        {
                            PuppetsByRemoteId.Remove(ev.ThingId);
                            PuppetsByLocalPawn.Remove(p);
                            if (ReplicaFallenColonists.Remember(map, p, ev.ThingId)) break;
                            ReplicaHostility.CleanupDespawningPawn(map, p);
                        }
                        if (!existing.Destroyed) existing.Destroy(DestroyMode.Vanish);
                        ReplicaBandSync.DirtySeeBelow(map);
                    }
                    break;

                case MapDeltaEventKind.PawnSpawned:
                    if (!PuppetsByRemoteId.ContainsKey(ev.ThingId))
                    {
                        PawnKindDef pk = DefDatabase<PawnKindDef>.GetNamedSilentFail(ev.DefName) ?? PawnKindDefOf.Colonist;
                        Faction? pf = ReplicaHostility.FactionFor(ev.Flags);
                        IntVec3 pcell = new IntVec3(ev.CellX, 0, ev.CellZ);
                        if (!pcell.InBounds(map)) break;
                        int rawGender = ev.IntValue & 0x3;
                        var devStage = (DevelopmentalStage)((ev.IntValue >> 2) & 0xF);
                        bool isYoung = pk.race?.race?.Humanlike == true &&
                            devStage is DevelopmentalStage.Newborn or DevelopmentalStage.Baby or DevelopmentalStage.Child;
                        var passenger = TravelPortraits.TakeLanding(ev, out bool locked);
                        Pawn newPawn = passenger ?? PawnGenerator.GeneratePawn(new PawnGenerationRequest(pk, pf,
                            PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, allowDead: false, allowDowned: true,
                            canGeneratePawnRelations: false,
                            fixedBiologicalAge: isYoung ? (devStage == DevelopmentalStage.Newborn ? 0f : devStage == DevelopmentalStage.Baby ? 0.1f : 5f) : FixedKindAge(pk),
                            fixedGender: rawGender is 1 or 2 ? (Gender)rawGender : null,
                            developmentalStages: isYoung ? devStage : DevelopmentalStage.Adult));
                        if (passenger == null && newPawn.RaceProps.Humanlike)
                            ReplicaPawnSync.ClearGeneratedGear(newPawn);
                        if (passenger == null && newPawn.health?.hediffSet != null)
                        {
                            newPawn.health.hediffSet.hediffs.Clear();
                            newPawn.health.hediffSet.DirtyCache();
                        }
                        if (!string.IsNullOrEmpty(ev.Label) && (passenger == null || newPawn.Name == null))
                            newPawn.Name = new NameSingle(ev.Label);
                        try { ReplicaPawnRegistration.Spawn(map, newPawn, pcell, new Rot4(ev.Rotation), ev.ThingId, passenger != null); }
                        catch
                        {
                            ReplicaPawnRegistration.DiscardFailedSpawn(map, newPawn);
                            throw;
                        }
                        if (isYoung && devStage is DevelopmentalStage.Newborn or DevelopmentalStage.Baby)
                        {
                            try
                            {
                                newPawn.Drawer?.renderer?.SetAllGraphicsDirty();
                                PortraitsCache.SetDirty(newPawn);
                            }
                            catch { }
                        }
                        var npState = new PuppetVisualState
                        {
                            RemoteThingId = ev.ThingId,
                            LocalPawn = newPawn,
                            CurrentDrawPos = new Vector3(ev.CellX + 0.5f, newPawn.def.Altitude, ev.CellZ + 0.5f),
                            TargetDrawPos = new Vector3(ev.CellX + 0.5f, newPawn.def.Altitude, ev.CellZ + 0.5f),
                            HealthPercent = 100,
                            Flags = (byte)(ev.Flags & ReplicaHostilityFlags.Hostile),
                            LockedToHost = locked,
                            DisplayName = ev.Label
                        };
                        RegisterReplicaThing(ev.ThingId, newPawn);
                        PuppetsByRemoteId[ev.ThingId] = npState;
                        PuppetsByLocalPawn[newPawn] = npState;
                        if (ReplicaHostilityFlags.FactionTag(ev.Flags) != 1 &&
                            ReplicaHostility.ProvisionalFactionFor(ev.Flags) is { } provFaction &&
                            newPawn.Faction != provFaction)
                            ReplicaHostility.ApplyPawnFaction(map, newPawn, provFaction);
                        ReplicaReadouts.Bind(npState);
                        if (ReplicaHostilityFlags.FactionTag(ev.Flags) == 1 && Find.UIRoot is UIRoot_Play play)
                            play.mapUI?.colonistBar?.MarkColonistsDirty();
                    }
                    break;

                case MapDeltaEventKind.ThingSpawned:
                    ThingDef? def = DefDatabase<ThingDef>.GetNamedSilentFail(ev.DefName);
                    if (def == null) break;
                    byte fTag = (ev.Flags & 0x08) != 0 ? (byte)1 : ev.IntValue == -3 ? (byte)3 : ev.IntValue == -2 ? (byte)2 : (byte)0;
                    SpawnReplicaThingInternal(
                        map,
                        ev.ThingId,
                        def,
                        ev.StuffDefName,
                        new IntVec3(ev.CellX, 0, ev.CellZ),
                        ev.Rotation,
                        ev.IntValue,
                        hitPoints: -1,
                        ev.Flags,
                        factionTag: fTag,
                        ev.Label);
                    ReplicaBandSync.DirtySeeBelow(map);
                    break;

                case MapDeltaEventKind.ThingUpdated:
                    if (RemoteIdToLocal.TryGetValue(ev.ThingId, out var upd))
                    {
                        if (upd is Fire updFire && ev.IntValue >= 10)
                        {
                            updFire.fireSize = Math.Clamp(ev.IntValue / 100f, 0.1f, 1.75f);
                            break;
                        }
                        if (upd is Building_Door changedDoor) ApplyDoor(changedDoor, ev.Flags);
                        if (ev.IntValue > 0 && upd.Spawned && upd.Map == map && upd.def.defName == ev.DefName &&
                            ReplicaItemSync.Eligible(upd) && upd.def.stackLimit > 1 &&
                            ev.IntValue <= upd.def.stackLimit && upd.stackCount != ev.IntValue)
                        {
                            upd.stackCount = ev.IntValue;
                            upd.DirtyMapMesh(map);
                        }
                        ReplicaForbidState.Apply(upd, (ev.Flags & 1) != 0);
                    }
                    break;

                case MapDeltaEventKind.TerrainChanged:
                    TerrainDef? terr = DefDatabase<TerrainDef>.GetNamedSilentFail(ev.DefName);
                    IntVec3 tc = new IntVec3(ev.CellX, 0, ev.CellZ);
                    if (terr != null && tc.InBounds(map))
                    {
                        map.terrainGrid.SetTerrain(tc, terr);
                        ReplicaBandSync.DirtySeeBelow(map);
                    }
                    break;

                case MapDeltaEventKind.RoofChanged:
                    IntVec3 rc = new IntVec3(ev.CellX, 0, ev.CellZ);
                    if (rc.InBounds(map))
                    {
                        map.roofGrid.SetRoof(rc, string.IsNullOrEmpty(ev.DefName) ? null : DefDatabase<RoofDef>.GetNamedSilentFail(ev.DefName));
                        ReplicaBandSync.DirtySeeBelow(map);
                    }
                    break;

                case MapDeltaEventKind.DesignationAdded:
                    ApplyReplicaDesignation(map, ev.DefName, ev.CellX, ev.CellZ, ev.ThingId, ev.Label, add: true);
                    break;

                case MapDeltaEventKind.DesignationRemoved:
                    ApplyReplicaDesignation(map, ev.DefName, ev.CellX, ev.CellZ, ev.ThingId, string.Empty, add: false);
                    break;

                case MapDeltaEventKind.ColonyFactionName:
                    if (ShouldIsolatePureCoopReplica && Faction.OfPlayer != null &&
                        ev.Label.Length is > 0 and <= 64 && Faction.OfPlayer.Name != ev.Label)
                        Faction.OfPlayer.Name = ev.Label;
                    break;

                case MapDeltaEventKind.PawnScribeHydrate:
                    if (ev.ThingId <= 0 || ev.Label.Length is 0 or > 16384) break;
                    int totalParts = ev.IntValue & 0xFFFF;
                    int partIdx = (ev.IntValue >> 16) & 0xFFFF;
                    if (totalParts is < 1 or > 16 || partIdx < 0 || partIdx >= totalParts) break;
                    byte[] partBytes = Convert.FromBase64String(ev.Label);
                    if (!PendingPawnHydrates.TryGetValue(ev.ThingId, out var asm) || asm.Total != totalParts)
                        PendingPawnHydrates[ev.ThingId] = asm = (totalParts, new byte[totalParts][]);
                    asm.Parts[partIdx] = partBytes;
                    bool complete = true;
                    int totalLen = 0;
                    for (int pi = 0; pi < totalParts; pi++)
                    {
                        if (asm.Parts[pi] == null) { complete = false; break; }
                        totalLen += asm.Parts[pi]!.Length;
                    }
                    if (!complete) break;
                    PendingPawnHydrates.Remove(ev.ThingId);
                    byte[] fullBlob = new byte[totalLen];
                    int writePos = 0;
                    for (int pi = 0; pi < totalParts; pi++)
                    {
                        var seg = asm.Parts[pi]!;
                        Buffer.BlockCopy(seg, 0, fullBlob, writePos, seg.Length);
                        writePos += seg.Length;
                    }
                    if (ev.CellX == 65535 && ev.CellZ == 65535 && ev.Rotation == 255)
                        Compat.BuiltInAdapters.VFEEmpireCompatModule.ReceiveHydratedNoble(ev.ThingId, fullBlob);
                    else
                        HydrateExactColonist(map, ev.ThingId, new IntVec3(ev.CellX, 0, ev.CellZ), new Rot4(ev.Rotation), fullBlob);
                    break;
            }
        }
        catch (Exception ex)
        {
            // Fault isolation: never break replica loop on a single mod delta edge case.
            if (ev.Kind is MapDeltaEventKind.PawnSpawned or MapDeltaEventKind.PawnScribeHydrate)
                RimSphereLog.Warn("REPLICA", $"新到单位 {ev.ThingId} 生成或同步失败：{ex}");
        }
    }

    // Bind full character data to the existing host identity.
    private static void HydrateExactColonist(Map map, int remoteThingId, IntVec3 fallbackCell, Rot4 fallbackRot, byte[] blob)
    {
        try
        {
            var unpacked = Transfer.ScribeTransferPacker.UnpackReplicaPawns(blob, Faction.OfPlayer);
            if (unpacked.Count != 1 || unpacked[0] is not { } exact || !ReplicaPawnRegistration.ReadyForSpawn(exact))
                return;

            PuppetsByRemoteId.TryGetValue(remoteThingId, out var oldState);
            Pawn? oldPawn = oldState?.LocalPawn;
            IntVec3 cell = oldPawn is { Spawned: true } ? oldPawn.Position : fallbackCell;
            if (!cell.InBounds(map)) cell = map.Center;
            Rot4 rot = oldPawn is { Spawned: true } ? oldPawn.Rotation : fallbackRot;
            bool wasSelected = oldPawn != null && Find.Selector?.IsSelected(oldPawn) == true;
            Vector3 drawPos = oldState?.CurrentDrawPos ?? new Vector3(cell.x + 0.5f, exact.def.Altitude, cell.z + 0.5f);
            byte flags = oldState?.Flags ?? 0;
            byte hp = oldState?.HealthPercent ?? 100;
            bool locked = oldState?.LockedToHost ?? false;

            if (exact.Faction != Faction.OfPlayer) exact.SetFactionDirect(Faction.OfPlayer);
            ReplicaPawnRegistration.Spawn(map, exact, cell, rot, remoteThingId, exact: true);
            if (!exact.Spawned) return;

            if (oldPawn != null)
            {
                LocalToRemoteId.Remove(oldPawn);
                PuppetsByLocalPawn.Remove(oldPawn);
                ReplicaHostility.CleanupDespawningPawn(map, oldPawn);
                if (!oldPawn.Destroyed) oldPawn.Destroy(DestroyMode.Vanish);
            }

            var newState = new PuppetVisualState
            {
                RemoteThingId = remoteThingId,
                LocalPawn = exact,
                CurrentDrawPos = drawPos,
                TargetDrawPos = drawPos,
                HealthPercent = hp,
                Flags = flags,
                LockedToHost = locked,
                DisplayName = exact.LabelShortCap
            };
            RegisterReplicaThing(remoteThingId, exact);
            PuppetsByRemoteId[remoteThingId] = newState;
            PuppetsByLocalPawn[exact] = newState;
            ReplicaPawnSync.ApplyDownedFlag(exact, (flags & 0x02) != 0);
            ReplicaReadouts.Bind(newState);
            try
            {
                exact.Drawer?.renderer?.SetAllGraphicsDirty();
                PortraitsCache.SetDirty(exact);
                if (Find.UIRoot is UIRoot_Play play) play.mapUI?.colonistBar?.MarkColonistsDirty();
            }
            catch { }
            if (wasSelected) Find.Selector?.Select(exact, playSound: false, forceDesignatorDeselect: false);
            RimSphereLog.Info("REPLICA", $"已同步局中新成员完整数据：{exact.LabelShortCap}（#{remoteThingId}，阶段={exact.DevelopmentalStage}）。");
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("REPLICA", $"局中新成员 #{remoteThingId} 完整同步失败，保留占位外观：{ex.Message}");
        }
    }

    private static void ApplyReplicaDesignation(Map map, string defName, ushort cx, ushort cz, int targetThingId, string author, bool add)
    {
        DesignationDef? desDef = DefDatabase<DesignationDef>.GetNamedSilentFail(defName);
        if (desDef == null) return;

        IntVec3 cell = new IntVec3(cx, 0, cz);
        bool prev = Control.WildlifeOrders.ApplyingHostDesignations;
        Control.WildlifeOrders.ApplyingHostDesignations = true;
        try
        {
            if (desDef.targetType == TargetType.Thing)
            {
                if (!TryResolveRemoteThing(targetThingId, out var thing)) return;
                var existing = map.designationManager.DesignationOn(thing, desDef);
                if (add && existing == null) map.designationManager.AddDesignation(new Designation(thing, desDef));
                else if (!add && existing != null) map.designationManager.RemoveDesignation(existing);
            }
            else if (cell.InBounds(map))
            {
                var existing = map.designationManager.DesignationAt(cell, desDef);
                if (add && existing == null)
                {
                    map.designationManager.AddDesignation(new Designation(cell, desDef));
                    if (!string.IsNullOrEmpty(author)) PlanAttributionTracker.RecordPlanCell(map, cell, author);
                }
                else if (!add && existing != null)
                {
                    map.designationManager.RemoveDesignation(existing);
                    PlanAttributionTracker.RemovePlanCell(map, cell);
                }
            }
        }
        finally { Control.WildlifeOrders.ApplyingHostDesignations = prev; }
    }

    private static void RegisterReplicaThing(int remoteId, Thing localThing)
    {
        RemoteIdToLocal[remoteId] = localThing;
        LocalToRemoteId[localThing] = remoteId;
        ReplicaItemVisualSync.OnThingSpawned(localThing.Map, remoteId, localThing);
    }
}
