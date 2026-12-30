using System.Reflection;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;
using PawnSignature = RimSphere.Protocol.ReplicaViewportPolicy.PawnSignature;

namespace RimSphere.Client.Replica;

/// <summary>
/// Host-side on-demand map sampler.
/// Zero CPU and zero bandwidth when no remote viewers are subscribed (IsSamplingAny == false).
/// When active, sends ONE compressed delta stream to the server for 1-to-N fan-out.
/// </summary>
public static class ReplicaHostSampler
{
    private sealed class StreamSession
    {
        public required string SettlementKey { get; init; }
        public Map? Map;
        public bool HadBoundMap;
        public int SilentViewerCount;
        public Map? PendingSwitchMap;
        public float PendingSwitchAt;
        public uint Sequence;
        public readonly List<MapDeltaEvent> PendingEvents = new();
        public readonly Dictionary<int, Thing> ChangedItems = new();
        public ReplicaShotSampler Shots = new();
        public ReplicaEffectSampler Effects = new();
        public readonly Dictionary<int, (PawnSignature Signature, long Stamp, int Interval)> LastSentPawns = new();
        public ReplicaViewportPolicy Views = new();
        public ReplicaSelectionRoutes SelectionRoutes = new();
        public bool UsingViews => Views.UsingViews;
        public int Reduced, Promoted;
        public long TotalReduced;
        public readonly Dictionary<int, ReplicaWalkPolicy> Walks = new();
        public readonly HashSet<int> UnsupportedPaths = new();
        public ReplicaPositionMode PositionMode;
        public int Deferred, Routed, Coordinates, SwitchedCost, SwitchedError, SwitchedTurn, SwitchedBlock, Recovered;
        public float MaxPredictionError;
        public readonly Dictionary<int, byte> LastDoorStates = new();
        public readonly Dictionary<int, (int CellX, int CellZ, byte Angle, int WarmupBucket)> LastCombatAims = new();
        public readonly Dictionary<int, int> LastFireSizes = new();
        public float NextFireSyncRealtime;
        public readonly HashSet<string> FriendlyViewers = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> HostileFoggedViewers = new(StringComparer.OrdinalIgnoreCase);
        internal sealed class AttackerVisionState
        {
            public int SizeX;
            public int SizeZ;
            public byte[] FogMask = Array.Empty<byte>();
            public readonly HashSet<int> RevealedThingIds = new();
            public readonly HashSet<int> RevealedPawnIds = new();
            public float NextScanAt;
        }
        public readonly Dictionary<string, AttackerVisionState> AttackerVision = new(StringComparer.OrdinalIgnoreCase);
        public int ViewerCount;
        public float NextEnvSyncRealtime;
        public float LastPanelCapture;
        public bool Requested;
        public bool NotifiedGravshipTransition;
        public ReplicaReadoutFilter Changes = new();
        public ReplicaFieldSync.WildPlants WildPlants = new();
        public float LastClock;
        public long LastSampleMs, LongestIntervalMs, ReportAtMs;
        public double LongestWorkMs;
        public int Samples;
        public float NextPlayerRefreshRealtime;
        public byte[] LastFog = Array.Empty<byte>();
        public float NextFogRefresh;
        public List<ReplicaWorkProgressDto>? LastProgress;
        public byte? LastTimeSpeed;
        public string LastSentWeatherDef = string.Empty;
        public string LastRightPanelSig = string.Empty;
        public ReplicaWorkState WorkState = new();
        public readonly HostLetterOutbox Letters = new();
        public readonly HashSet<int> SentExactColonistIds = new();
        public string LastSentFactionName = string.Empty;

        public void ResetForMap(Map newMap)
        {
            ReplicaEnvironmentSync.ResetHostMap(newMap);
            ReplicaItemVisualSync.ResetHostMap(newMap);
            Map = newMap;
            PendingSwitchMap = null;
            PendingSwitchAt = 0f;
            PendingEvents.Clear();
            ChangedItems.Clear();
            Shots = new();
            Effects = new();
            LastSentPawns.Clear();
            Views = new();
            SelectionRoutes = new();
            Walks.Clear();
            UnsupportedPaths.Clear();
            LastDoorStates.Clear();
            LastCombatAims.Clear();
            LastFireSizes.Clear();
            NextFireSyncRealtime = 0f;
            NextEnvSyncRealtime = 0f;
            LastPanelCapture = 0f;
            Requested = false;
            Changes = new();
            WildPlants = new();
            LastClock = 0f;
            NextPlayerRefreshRealtime = 0f;
            LastFog = Array.Empty<byte>();
            NextFogRefresh = 0f;
            LastProgress = null;
            LastTimeSpeed = null;
            LastSentWeatherDef = string.Empty;
            LastRightPanelSig = string.Empty;
            WorkState = new();
            Letters.Clear();
            SentExactColonistIds.Clear();
            LastSentFactionName = string.Empty;
            AttackerVision.Clear();
        }
    }

    private static readonly FieldInfo? AlertsActiveField = AccessTools.Field(typeof(AlertsReadout), "activeAlerts");
    private static readonly Func<PawnTweener, Vector3>? MovementRoot =
        AccessTools.Method(typeof(PawnTweener), "TweenedPosRoot", Type.EmptyTypes)?.CreateDelegate<Func<PawnTweener, Vector3>>();

    private static readonly Dictionary<string, StreamSession> SessionsByKey = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<Map, StreamSession> SessionsByMap = new();
    // Don't reuse snapshot #1 when a friendly stream closes and the same map immediately
    // reopens under fog. The viewer de-duplicates by settlement and snapshot ID.
    private static uint _snapshotCounter;

    private const float ActiveSampleIntervalSec = 0.05f;
    private const float IdleSampleIntervalSec = 0.125f;
    private const float MapSwitchDebounceSec = 0.35f;
    private static float _nextSampleRealtime;

    /// <summary>Fast-path flag checked as line 1 of Harmony hooks; false = zero idle overhead.</summary>
    public static volatile bool IsSamplingAny;

    public static int TotalActiveViewers
    {
        get
        {
            int sum = 0;
            foreach (var s in SessionsByKey.Values) sum += Math.Max(0, s.ViewerCount - s.SilentViewerCount);
            return sum;
        }
    }

    public static bool IsSamplingMap(Map? map) => IsSamplingAny && map != null && SessionsByMap.ContainsKey(map);

    internal static bool IsViewerSelection(Map map, int id) =>
        SessionsByMap.TryGetValue(map, out var session) && session.SelectionRoutes.IsSelected(id);

    internal static ReplicaEffectSampler? PresentationFor(Map? map) =>
        IsSamplingAny && map is { Disposed: false } && SessionsByMap.TryGetValue(map, out var s) &&
        s.ViewerCount > s.HostileFoggedViewers.Count ? s.Effects : null;

    internal static bool HasCameraCoverage => IsSamplingAny && SessionsByKey.Values.Any(s => s.UsingViews);
    internal static long ReducedPositions => SessionsByKey.Values.Sum(s => s.TotalReduced);

    internal static void OnSelection(CoopSelectionPacket packet)
    {
        if (packet.SenderId.Length != 0 && SessionsByKey.TryGetValue(packet.SettlementKey, out var session) &&
            !session.HostileFoggedViewers.Contains(packet.SenderId))
        {
            session.SelectionRoutes.Select(packet, (long)(Time.realtimeSinceStartupAsDouble * 1000));
            if (session.Map is { Disposed: false } map) Compat.ModSyncBridge.OnSelection(map, packet);
        }
    }

    internal static void OnViewport(ReplicaViewportPacket packet)
    {
        if (SessionsByKey.TryGetValue(packet.SettlementKey, out var s) && s.Map is { Disposed: false } map)
            s.Views.Report(packet, map.Size.x, map.Size.z, (long)(Time.realtimeSinceStartupAsDouble * 1000));
    }

    internal static string? FriendlyStreamKey(Map map) =>
        IsSamplingAny && SessionsByMap.TryGetValue(map, out var stream) && stream.ViewerCount > stream.HostileFoggedViewers.Count
            ? stream.SettlementKey : null;

    internal static void NotifyNeedChanged(Map map, int pawnId, Need need)
    {
        if (SessionsByMap.TryGetValue(map, out var session))
            session.PendingEvents.Add(new MapDeltaEvent
            {
                Kind = MapDeltaEventKind.NeedLevel, ThingId = pawnId, DefName = need.def.defName,
                IntValue = (int)Math.Round(Math.Clamp(need.CurLevelPercentage, 0f, 1f) * 10000)
            });
    }

    public static void RequestPanelRefresh(Map map)
    {
        // Coalesce drags and multiple tab openings into at most four extra captures per second.
        if (SessionsByMap.TryGetValue(map, out var session) && session.NextEnvSyncRealtime > 0)
        {
            session.Requested = true;
            session.NextEnvSyncRealtime = Math.Min(session.NextEnvSyncRealtime,
                Math.Max(session.LastPanelCapture + 0.25f, Time.realtimeSinceStartup));
        }
    }

    internal static bool QueueWorldPawnHydrate(Map? map, Pawn? worldPawn)
    {
        if (worldPawn == null || !IsSamplingAny) return false;
        StreamSession? session = null;
        if (map != null && SessionsByMap.TryGetValue(map, out var bound))
            session = bound;
        else
            session = SessionsByKey.Values.FirstOrDefault(s => s.ViewerCount > s.HostileFoggedViewers.Count && s.Map is { Disposed: false });
        if (session?.Map is not { Disposed: false } targetMap || session.ViewerCount <= session.HostileFoggedViewers.Count)
            return false;

        try
        {
            const int HydrateRawChunk = 9000;
            byte[] blob = Transfer.ScribeTransferPacker.PackReplicaPawns([worldPawn], includeRecords: true);
            if (blob.Length is <= 0 or > HydrateRawChunk * 16)
            {
                RimSphereLog.Warn("COMPAT", $"打包贵族 {worldPawn.thingIDNumber} 完整 Scribe 数据大小越界（{blob.Length} 字节）。");
                return false;
            }
            int totalParts = (blob.Length + HydrateRawChunk - 1) / HydrateRawChunk;
            for (int pi = 0; pi < totalParts; pi++)
            {
                int offset = pi * HydrateRawChunk;
                int len = Math.Min(HydrateRawChunk, blob.Length - offset);
                session.PendingEvents.Add(new MapDeltaEvent
                {
                    Kind = MapDeltaEventKind.PawnScribeHydrate,
                    ThingId = worldPawn.thingIDNumber,
                    CellX = 65535,
                    CellZ = 65535,
                    Rotation = 255,
                    IntValue = (pi << 16) | totalParts,
                    Label = Convert.ToBase64String(blob, offset, len)
                });
            }
            RequestPanelRefresh(targetMap);
            return true;
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("COMPAT", $"打包贵族 {worldPawn.thingIDNumber} 完整 Scribe 数据失败：{ex.Message}");
            return false;
        }
    }

    private static bool IsGravshipTransitioning()
    {
        if (!ModsConfig.OdysseyActive) return false;
        if (WorldComponent_GravshipController.CutsceneInProgress) return true;
        var ctrl = Find.GravshipController;
        return ctrl != null && (ctrl.IsGravshipTravelling || ctrl.LandingAreaConfirmationInProgress);
    }

    public static Map? ResolveHostedMap(string settlementKey)
    {
        var comp = Current.Game?.GetComponent<RimSphereGameComponent>();
        if (comp != null && string.Equals(comp.SettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase))
        {
            if (UI.ColonyName.FindActiveStreamMap() is { Disposed: false } active)
                return active;
        }

        if (SessionsByKey.TryGetValue(settlementKey, out var s) && s.Map is { Disposed: false })
            return s.Map;

        return UI.ColonyName.FindActiveStreamMap();
    }

    // Track which viewers need an initial map.
    public static void OnStreamState(ReplicaStreamStatePacket pkt)
    {
        if (!pkt.ShouldStream || pkt.ViewerCount <= 0)
        {
            if (SessionsByKey.TryGetValue(pkt.SettlementKey, out var existing))
            {
                SessionsByKey.Remove(pkt.SettlementKey);
                if (existing.Map != null)
                {
                    ReplicaEnvironmentSync.ResetHostMap(existing.Map);
                    ReplicaItemVisualSync.ResetHostMap(existing.Map);
                    SessionsByMap.Remove(existing.Map);
                }
            }
            IsSamplingAny = SessionsByKey.Count > 0;
            return;
        }

        Map? map = ResolveHostedMap(pkt.SettlementKey);
        if (map is { Disposed: true }) map = null;

        if (!SessionsByKey.TryGetValue(pkt.SettlementKey, out var session))
        {
            session = new StreamSession { SettlementKey = pkt.SettlementKey, Map = map, HadBoundMap = map != null };
            SessionsByKey[pkt.SettlementKey] = session;
            if (map != null)
            {
                SessionsByMap[map] = session;
                session.Views.SetBandSlot(ReplicaBandSync.GetBandSlot(map));
                TrackExistingProjectiles(session, map);
            }
        }
        else if (session.Map != map)
        {
            if (session.Map != null) SessionsByMap.Remove(session.Map);
            if (map != null)
            {
                session.ResetForMap(map);
                session.HadBoundMap = true;
                SessionsByMap[map] = session;
                session.Views.SetBandSlot(ReplicaBandSync.GetBandSlot(map));
                TrackExistingProjectiles(session, map);
            }
            else
            {
                session.Map = null;
            }
        }

        session.ViewerCount = pkt.ViewerCount;
        session.SilentViewerCount = Math.Clamp(pkt.SilentViewerCount, 0, pkt.ViewerCount);
        session.PositionMode = pkt.PositionMode;
        session.Walks.Clear();
        if (!string.IsNullOrEmpty(pkt.TargetViewerId))
        {
            session.Views.Remove(pkt.TargetViewerId);
            session.SelectionRoutes.Forget(pkt.TargetViewerId);
            if (pkt.IsHostileFoggedViewer)
            {
                session.HostileFoggedViewers.Add(pkt.TargetViewerId);
                session.FriendlyViewers.Remove(pkt.TargetViewerId);
            }
            else
            {
                session.HostileFoggedViewers.Remove(pkt.TargetViewerId);
                session.AttackerVision.Remove(pkt.TargetViewerId);
                if (pkt.RequestSnapshot) session.FriendlyViewers.Add(pkt.TargetViewerId);
                else session.FriendlyViewers.Remove(pkt.TargetViewerId);
            }
        }
        IsSamplingAny = true;
        if (session.ViewerCount <= session.HostileFoggedViewers.Count) session.Letters.Clear();

        if (pkt.RequestSnapshot && map != null && !IsGravshipTransitioning())
        {
            SendInitialSnapshot(session, pkt.TargetViewerId, pkt.IsHostileFoggedViewer);
        }
    }

    private static void TrackExistingProjectiles(StreamSession session, Map map)
    {
        if (map.listerThings?.ThingsInGroup(ThingRequestGroup.Projectile) is { Count: > 0 } existingShots)
            foreach (Thing shot in existingShots)
                session.Shots.Track(shot, Find.TickManager.TicksGame, existing: true);
    }

    public static void RefreshHostileSnapshotFor(string attackerPlayerId)
    {
        if (string.IsNullOrEmpty(attackerPlayerId)) return;
        foreach (var session in SessionsByKey.Values)
        {
            if (session.Map is not { Disposed: false } || !session.HostileFoggedViewers.Contains(attackerPlayerId))
                continue;
            if (!session.AttackerVision.TryGetValue(attackerPlayerId, out var vis) || vis.RevealedPawnIds.Count == 0)
                SendInitialSnapshot(session, attackerPlayerId, isHostileFogged: true);
        }
    }

    public static void ClearAll()
    {
        foreach (var m in SessionsByMap.Keys)
        {
            ReplicaEnvironmentSync.ResetHostMap(m);
            ReplicaItemVisualSync.ResetHostMap(m);
        }
        SessionsByKey.Clear();
        SessionsByMap.Clear();
        IsSamplingAny = false;
    }

    internal static void NotifyItemChanged(Thing thing)
    {
        if (!IsSamplingAny || thing.Map is not { } map || !SessionsByMap.TryGetValue(map, out var s) ||
            s.ViewerCount <= s.HostileFoggedViewers.Count) return;
        // A mass casualty event otherwise invalidates the entire panel several
        // times a second. Spawn/despawn remains immediate and the ordinary
        // one-second inspection page follows even while paused.
        if (thing is Corpse && (ReplicaPawnSync.HasCrowd(map) ||
            map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).Count >= 12))
            return;
        if (thing is Corpse or MinifiedThing or UnfinishedThing)
            RequestPanelRefresh(map);
        else if (s.ChangedItems.Count < 8192)
            s.ChangedItems[thing.thingIDNumber] = thing;
        else RequestPanelRefresh(map);
    }

    public static void NotifyThingSpawned(Thing thing)
    {
        if (!IsSamplingAny || thing?.Map == null || !SessionsByMap.TryGetValue(thing.Map, out var s)) return;
        if (ReplicaShotSampler.IsShot(thing))
        {
            s.Shots.Track(thing, Find.TickManager.TicksGame);
            return;
        }
        if (ShouldSkipThing(thing) || IsFilteredDecorativeGroundcover(thing, thing.Map)) return;

        if (thing is Pawn pawn)
        {
            int devBits = pawn.RaceProps.Humanlike ? ((int)pawn.DevelopmentalStage & 0xF) : 0;
            s.PendingEvents.Add(new MapDeltaEvent
            {
                Kind = MapDeltaEventKind.PawnSpawned,
                ThingId = pawn.thingIDNumber,
                DefName = pawn.kindDef?.defName ?? pawn.def.defName,
                StuffDefName = pawn.def.defName,
                IntValue = ((int)pawn.gender & 0x3) | (devBits << 2),
                CellX = (ushort)Math.Clamp(pawn.Position.x, 0, 65535),
                CellZ = (ushort)Math.Clamp(pawn.Position.z, 0, 65535),
                Rotation = pawn.Rotation.AsByte,
                Flags = ReplicaHostility.SpawnFlags(ComputeFactionTag(pawn.Faction), pawn),
                Label = pawn.LabelShortCap ?? pawn.LabelCap ?? "Pawn"
            });
            if (pawn.Faction == Faction.OfPlayer) RequestPanelRefresh(pawn.Map);
            return;
        }

        int spawnedIntVal = thing is Fire spawnFire ? EncodeFireSize(spawnFire)
            : thing is Building && thing.def.stackLimit == 1 && thing.Faction != null && thing.Faction != Faction.OfPlayer
                ? (ComputeFactionTag(thing.Faction) == 3 ? -3 : -2)
                : s.WildPlants.SpawnValue(thing);
        if (thing is Fire) s.LastFireSizes[thing.thingIDNumber] = spawnedIntVal;
        s.PendingEvents.Add(new MapDeltaEvent
        {
            Kind = MapDeltaEventKind.ThingSpawned,
            ThingId = thing.thingIDNumber,
            DefName = thing.def.defName,
            StuffDefName = GetThingStuffDefName(thing),
            CellX = (ushort)Math.Clamp(thing.Position.x, 0, 65535),
            CellZ = (ushort)Math.Clamp(thing.Position.z, 0, 65535),
            Rotation = thing.Rotation.AsByte,
            IntValue = spawnedIntVal,
            Flags = BuildThingFlags(thing),
            Label = PlanAttributionTracker.GetThingAuthor(thing.thingIDNumber)
        });
    }

    public static void NotifyThingDespawned(Thing thing, Map map)
    {
        if (!IsSamplingAny || thing == null || map == null || !SessionsByMap.TryGetValue(map, out var s)) return;
        if (ShouldSkipThing(thing) || IsFilteredDecorativeGroundcover(thing, map)) return;

        if (thing is Plant) s.WildPlants.Forget(thing.thingIDNumber);
        s.LastSentPawns.Remove(thing.thingIDNumber);
        if (thing is Pawn)
        {
            s.Walks.Remove(thing.thingIDNumber);
            s.UnsupportedPaths.Remove(thing.thingIDNumber);
            s.SentExactColonistIds.Remove(thing.thingIDNumber);
        }
        s.LastDoorStates.Remove(thing.thingIDNumber);
        s.LastCombatAims.Remove(thing.thingIDNumber);
        s.LastFireSizes.Remove(thing.thingIDNumber);
        s.ChangedItems.Remove(thing.thingIDNumber);
        PlanAttributionTracker.RemoveThing(thing.thingIDNumber);

        s.PendingEvents.Add(new MapDeltaEvent
        {
            Kind = thing is Pawn ? MapDeltaEventKind.PawnDespawned : MapDeltaEventKind.ThingDespawned,
            ThingId = thing.thingIDNumber
        });
    }

    public static void NotifyTerrainChanged(Map map, IntVec3 cell, TerrainDef newTerr)
    {
        if (!IsSamplingAny || map == null || newTerr == null || !SessionsByMap.TryGetValue(map, out var s)) return;
        s.PendingEvents.Add(new MapDeltaEvent
        {
            Kind = MapDeltaEventKind.TerrainChanged,
            DefName = newTerr.defName,
            CellX = (ushort)cell.x,
            CellZ = (ushort)cell.z
        });
    }

    public static void NotifyRoofChanged(Map map, IntVec3 cell, RoofDef? newRoof)
    {
        if (!IsSamplingAny || map == null || !SessionsByMap.TryGetValue(map, out var s)) return;
        s.PendingEvents.Add(new MapDeltaEvent
        {
            Kind = MapDeltaEventKind.RoofChanged,
            DefName = newRoof?.defName ?? string.Empty,
            CellX = (ushort)cell.x,
            CellZ = (ushort)cell.z
        });
    }

    public static void NotifyDesignation(Map map, Designation des, bool added)
    {
        if (!IsSamplingAny || map == null || des?.def == null || !SessionsByMap.TryGetValue(map, out var s)) return;
        IntVec3 cell = des.target.HasThing ? des.target.Thing.Position : des.target.Cell;
        s.PendingEvents.Add(new MapDeltaEvent
        {
            Kind = added ? MapDeltaEventKind.DesignationAdded : MapDeltaEventKind.DesignationRemoved,
            ThingId = des.target.HasThing ? des.target.Thing.thingIDNumber : 0,
            DefName = des.def.defName,
            CellX = (ushort)Math.Clamp(cell.x, 0, 65535),
            CellZ = (ushort)Math.Clamp(cell.z, 0, 65535),
            Label = added ? PlanAttributionTracker.GetPlanCellAuthor(map, cell) : string.Empty
        });
    }

    internal static void NotifyProjectileContact(Thing shot, Thing? target)
    {
        if (shot.Map is { } map && SessionsByMap.TryGetValue(map, out var s))
            s.Shots.Contact(shot, target);
    }

    internal static void NotifyProjectileRemoved(Map map, Thing thing)
    {
        if (SessionsByMap.TryGetValue(map, out var s)) s.Shots.Finish(thing, Find.TickManager.TicksGame);
    }

    internal static void NotifyInstantBeam(Thing shot, Vector3 from, Vector3 to)
    {
        if (shot.Map is { } map && SessionsByMap.TryGetValue(map, out var s))
            s.Shots.Beam(shot, from, to, Find.TickManager.TicksGame);
    }

    internal static void NotifyExplosion(Explosion blast)
    {
        if (blast.doVisualEffects && blast.Map is { } map && SessionsByMap.TryGetValue(map, out var s))
            s.Shots.Blast(blast, Find.TickManager.TicksGame);
    }

    internal static void NotifyPawnDamage(Map map, int victimId, IntVec3 cell, float amount)
    {
        if (SessionsByMap.TryGetValue(map, out var s))
            s.Shots.Damage(victimId, cell, amount, Find.TickManager.TicksGame);
    }

    private static byte ReadHostSpeed(TickManager clock) =>
        (byte)(clock.Paused ? TimeSpeed.Paused : clock.CurTimeSpeed);

    // Schedule movement and slower colony updates independently.
    public static void TickSample()
    {
        if (!IsSamplingAny || !RimSphereRuntime.IsConnected) return;

        float now = Time.realtimeSinceStartup;
        if (now < _nextSampleRealtime) return;

        bool anyActivity = false;

        foreach (var session in SessionsByKey.Values.ToList())
        {
            if (session.ViewerCount <= 0)
            {
                SessionsByKey.Remove(session.SettlementKey);
                if (session.Map != null)
                {
                    ReplicaEnvironmentSync.ResetHostMap(session.Map);
                    SessionsByMap.Remove(session.Map);
                }
                continue;
            }

            if (IsGravshipTransitioning())
            {
                if (!session.NotifiedGravshipTransition && session.FriendlyViewers.Count > 0)
                {
                    session.NotifiedGravshipTransition = true;
                    RimSphereRuntime.Transport.Send(new ChatSendPacket
                    {
                        ChatChannel = ChatChannel.Global,
                        Text = RimText.Get("[星环共境] 房主正在驾驶逆重飞船升空/转场，着陆后将自动同步新地图。")
                    });
                }
                if (session.Map is { Disposed: true } oldMap)
                {
                    SessionsByMap.Remove(oldMap);
                    session.Map = null;
                }
                continue;
            }
            if (session.NotifiedGravshipTransition) session.NotifiedGravshipTransition = false;

            Map? targetMap = ResolveHostedMap(session.SettlementKey);
            if (targetMap == null || targetMap.Disposed)
            {
                if (session.Map != null)
                {
                    SessionsByMap.Remove(session.Map);
                    session.Map = null;
                }
                continue;
            }

            if (session.Map != targetMap)
            {
                if (session.Map is { Disposed: false })
                {
                    if (!ReferenceEquals(session.PendingSwitchMap, targetMap))
                    {
                        session.PendingSwitchMap = targetMap;
                        session.PendingSwitchAt = now + MapSwitchDebounceSec;
                        continue;
                    }
                    if (now < session.PendingSwitchAt)
                        continue;
                }
                if (session.Map != null) SessionsByMap.Remove(session.Map);
                session.ResetForMap(targetMap);
                session.HadBoundMap = true;
                SessionsByMap[targetMap] = session;
                TrackExistingProjectiles(session, targetMap);
                RimSphereRuntime.RegisterOrSyncLocalHomeSettlement(mapChanged: false);
                World.TravelSync.ResetFeed(session.SettlementKey);
                if (session.ViewerCount > session.HostileFoggedViewers.Count)
                    SendInitialSnapshot(session, string.Empty, isHostileFogged: false);
                foreach (string attackerId in session.HostileFoggedViewers)
                    SendInitialSnapshot(session, attackerId, isHostileFogged: true);
                if (session.ViewerCount > session.SilentViewerCount)
                {
                    string newName = UI.ColonyName.Read(targetMap);
                    RimSphereLog.Info("REPLICA", $"房主地图已切换至 {targetMap.Tile}（{newName}），已自动无缝跟随并推送新快照。");
                    Messages.Message(string.Format(RimText.Get("共管画面已自动跟随切换至「{0}」。"), newName), MessageTypeDefOf.NeutralEvent, false);
                }
                continue;
            }
            session.PendingSwitchMap = null;
            session.PendingSwitchAt = 0f;

            Map sessionMap = targetMap;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            TickManager clock = Find.TickManager;
            var batch = new ReplicaDeltaBatchPacket
            {
                SettlementKey = session.SettlementKey,
                HostFrameMs = (long)(Time.realtimeSinceStartupAsDouble * 1000),
                HostSimTime = clock.TicksGame / 60f,
                HostTicksGame = clock.TicksGame,
                HostTimeSpeed = ReadHostSpeed(clock)
            };

            string curWeather = sessionMap.weatherManager?.CurWeatherPerceived?.defName ?? string.Empty;
            bool speedChanged = session.LastTimeSpeed != batch.HostTimeSpeed;
            if (speedChanged) session.Walks.Clear();
            bool envSyncDue = now >= session.NextEnvSyncRealtime || speedChanged ||
                !string.Equals(curWeather, session.LastSentWeatherDef, StringComparison.Ordinal);
            if (envSyncDue)
            {
                session.LastPanelCapture = now;
                session.NextEnvSyncRealtime = now + 1.0f;
                session.LastTimeSpeed = batch.HostTimeSpeed;
                session.LastSentWeatherDef = curWeather;
                batch.HasEnvSync = true;
                batch.HostGameStartAbsTick = clock.gameStartAbsTick;
                batch.HostOutdoorTemp = sessionMap.mapTemperature?.OutdoorTemp ?? 21f;
                batch.HostWeatherDefName = curWeather;
                if (session.ViewerCount > session.HostileFoggedViewers.Count)
                {
                    batch.ColonyStatus = ReplicaReadouts.CaptureWithViews(
                        sessionMap, initial: false, session.UsingViews ? session.Views : null);
                    batch.ColonyStatus.Pawns?.AddProfileEvents(session.PendingEvents);
                    ReplicaClientManager.AppendAnimalRoster(sessionMap, session.PendingEvents);
                    Compat.ModSyncBridge.Capture(sessionMap, session.PendingEvents);
                    if (batch.ColonyStatus.Fields is { } fields)
                        session.WildPlants.AppendChanges(sessionMap, fields, now);
                    session.WorkState.Sample(sessionMap, session.PendingEvents, now);
                    session.Changes.Trim(batch.ColonyStatus, session.Requested);
                    session.Requested = false;
                    var fog = ReplicaFogSync.Capture(sessionMap);
                    if (now >= session.NextFogRefresh || !fog.AsSpan().SequenceEqual(session.LastFog))
                    {
                        batch.ColonyStatus.FogMask = session.LastFog = fog;
                        session.NextFogRefresh = now + 8f;
                    }
                    session.Letters.CheckOpenStack();
                    string curFactionName = Faction.OfPlayer?.Name ?? string.Empty;
                    if (curFactionName.Length is > 0 and <= 64 && curFactionName != session.LastSentFactionName)
                    {
                        session.LastSentFactionName = curFactionName;
                        session.PendingEvents.Add(new MapDeltaEvent { Kind = MapDeltaEventKind.ColonyFactionName, Label = curFactionName });
                    }
                    const int HydrateRawChunk = 9000;
                    int hydratedCount = 0;
                    foreach (Pawn hp in sessionMap.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
                    {
                        if (hp == null || !hp.Spawned || hp.Dead || !hp.RaceProps.Humanlike ||
                            !session.SentExactColonistIds.Add(hp.thingIDNumber)) continue;
                        try
                        {
                            byte[] blob = Transfer.ScribeTransferPacker.PackReplicaPawns([hp]);
                            if (blob.Length is > 0 and <= HydrateRawChunk * 16)
                            {
                                int totalParts = (blob.Length + HydrateRawChunk - 1) / HydrateRawChunk;
                                for (int pi = 0; pi < totalParts; pi++)
                                {
                                    int offset = pi * HydrateRawChunk;
                                    int len = Math.Min(HydrateRawChunk, blob.Length - offset);
                                    session.PendingEvents.Add(new MapDeltaEvent
                                    {
                                        Kind = MapDeltaEventKind.PawnScribeHydrate,
                                        ThingId = hp.thingIDNumber,
                                        CellX = (ushort)Math.Clamp(hp.Position.x, 0, 65535),
                                        CellZ = (ushort)Math.Clamp(hp.Position.z, 0, 65535),
                                        Rotation = hp.Rotation.AsByte,
                                        IntValue = (pi << 16) | totalParts,
                                        Label = Convert.ToBase64String(blob, offset, len)
                                    });
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            RimSphereLog.Warn("REPLICA", $"打包新成员 {hp.thingIDNumber} 完整数据失败，将保留基础外观：{ex.Message}");
                        }
                        if (++hydratedCount >= 2) break;
                    }
                }
            }
            else if (session.ViewerCount > session.HostileFoggedViewers.Count)
            {
                var fastEnv = ReplicaEnvironmentSync.CaptureFastGasDelta(
                    sessionMap, now, session.UsingViews ? session.Views : null);
                if (fastEnv != null)
                    batch.ColonyStatus = new ReplicaColonyStatus { Environment = fastEnv };
            }

            // A letter can be dismissed before the next one-second map update.
            // Deliver it as an ordered panel frame, even when the game is paused.
            string? pendingPanelSig = null;
            if (session.ViewerCount > session.HostileFoggedViewers.Count &&
                (envSyncDue || session.Letters.Pending))
            {
                var targets = new List<MapDeltaEvent>();
                var alerts = CaptureHostAlerts(sessionMap, targets);
                string rpSig = BuildRightPanelSig(alerts, targets);
                if (session.Letters.Pending || !string.Equals(rpSig, session.LastRightPanelSig, StringComparison.Ordinal))
                {
                    pendingPanelSig = rpSig;
                    batch.HasRightPanelSync = true;
                    batch.HostAlerts = alerts;
                    session.PendingEvents.AddRange(targets);
                    session.Letters.CopyBatchTo(batch.HostLetters);
                    HostLetterOutbox.AppendTargets(sessionMap, batch.HostLetters, session.PendingEvents);
                }
            }

            // A dropped final step would otherwise leave a stationary colonist at an old cell.
            // Refresh humanlikes and hostile animals as well as player units.
            bool refreshPlayers = now >= session.NextPlayerRefreshRealtime;
            if (refreshPlayers) session.NextPlayerRefreshRealtime = now + 2f;
            var pawns = sessionMap.mapPawns?.AllPawnsSpawned;
            bool adaptive = session.PositionMode == ReplicaPositionMode.AdaptiveRoutes;
            bool includeWalkRoutes = batch.HostTimeSpeed is > 0 &&
                (adaptive || session.PositionMode == ReplicaPositionMode.FullRateWithRoutes) &&
                session.ViewerCount > session.HostileFoggedViewers.Count;
            int cameras = session.PositionMode != ReplicaPositionMode.Coordinates &&
                session.HostileFoggedViewers.Count == 0 ? session.ViewerCount : 0;
            session.Views.BeginSample(RimSphereMod.Settings.EnableViewportCache, cameras, batch.HostFrameMs);
            bool fullRefresh = session.Views.FullRefreshPending && session.ViewerCount > session.HostileFoggedViewers.Count;
            if (fullRefresh) session.Walks.Clear();
            session.SelectionRoutes.Refresh(batch.HostFrameMs);
            session.Effects.Crowd.Begin(session.UsingViews ? session.Views : null);
            if (pawns != null)
            {
                // Mixed/legacy rooms, PvP, player units and both players' selections
                // retain their existing cadence. Count the group once per sample.
                static bool CrowdNpc(Pawn actor) => actor is { Spawned: true, Faction.IsPlayer: false } &&
                    (actor.RaceProps.Humanlike || actor.RaceProps.IsMechanoid) &&
                    !actor.IsPlayerControlled && !actor.IsPrisonerOfColony && !actor.IsSlaveOfColony;
                int group = 0;
                if (adaptive && session.HostileFoggedViewers.Count == 0 && pawns.Count >= ReplicaCrowdMotion.MinimumGroup)
                    for (int n = 0; n < pawns.Count; n++)
                        if (CrowdNpc(pawns[n])) group++;
                int groupPeriod = ReplicaCrowdMotion.PeriodMs(group);
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null || !p.Spawned) continue;

                    Vector3 drawPos = MovementPosition(p);
                    ushort qx = (ushort)MathF.Round(Math.Clamp(drawPos.x, 0f, 1023.98f) * 64f);
                    ushort qz = (ushort)MathF.Round(Math.Clamp(drawPos.z, 0f, 1023.98f) * 64f);
                    byte rot = p.Rotation.AsByte;
                    byte hp = (byte)Math.Clamp((int)(p.health.summaryHealth.SummaryHealthPercent * 100f), 0, 100);
                    byte moodPct = p.needs?.mood != null
                        ? (byte)Math.Clamp((int)(p.needs.mood.CurLevelPercentage * 100f), 0, 100)
                        : (byte)100;
                    byte moodBucket = (byte)(moodPct / 5);
                    bool moving = p.pather?.Moving == true;
                    byte flags = BuildPawnFlags(p, moving);
                    int pathSig = moving ? (p.pather!.Destination.Cell.x | (p.pather.Destination.Cell.z << 16)) : 0;
                    bool pathChanged = session.SelectionRoutes.Capture(p, pathSig, flags, batch.HostFrameMs, session.PendingEvents);
                    bool known = session.LastSentPawns.TryGetValue(p.thingIDNumber, out var last);
                    var prev = last.Signature;
                    bool crowd = groupPeriod > 0 && CrowdNpc(p) && !session.SelectionRoutes.IsSelected(p.thingIDNumber) &&
                        Find.Selector?.IsSelected(p) != true && !session.UnsupportedPaths.Contains(p.thingIDNumber);
                    if (groupPeriod > 0 && !speedChanged && batch.HostTimeSpeed is > 0)
                        session.Effects.Crowd.Track(p.thingIDNumber, p.Position.x, p.Position.z, crowd);
                    bool outside = crowd && session.UsingViews && !session.Views.IsNearAnyView(qx >> 6, qz >> 6);
                    if (outside)
                    {
                        // Drop only invisible aiming animations. Clear the lease and
                        // force a fresh aim as soon as any viewer approaches or selects.
                        if (session.LastCombatAims.Remove(p.thingIDNumber))
                            ReplicaEffectSampler.EmitStopAim(sessionMap, p);
                    }
                    else if (session.ViewerCount > session.HostileFoggedViewers.Count)
                        SamplePawnAim(session, sessionMap, p, crowd);
                    bool refresh = fullRefresh || (crowd
                        ? ReplicaCrowdMotion.Refresh(p.thingIDNumber, batch.HostFrameMs, last.Stamp, moving)
                        : refreshPlayers && (p.Faction == Faction.OfPlayer || p.RaceProps.Humanlike || (flags & 0x10) != 0));
                    int interval = 0;
                    uint route = 0;
                    if (moving && batch.HostTimeSpeed is > 0 && (includeWalkRoutes || session.UsingViews) &&
                        !session.UnsupportedPaths.Contains(p.thingIDNumber))
                    {
                        try
                        {
                            if (session.UsingViews) interval = session.Views.IntervalMs(qx >> 6, qz >> 6, flags);
                            if (interval > 0 && (p.stances?.FullBodyBusy != false || p.IsFighting() || p.stances?.curStance is Stance_Busy)) interval = 0;
                            if (interval == 0 && includeWalkRoutes)
                                route = CaptureWalkRoute(p, sessionMap, drawPos, qx >> 6, qz >> 6);
                        }
                        catch (Exception ex)
                        {
                            // A custom pather must not interrupt movement for the whole map.
                            interval = 0;
                            crowd = false;
                            session.UnsupportedPaths.Add(p.thingIDNumber);
                            RimSphereLog.Warn("REPLICA", $"无法读取 {p.def.defName} 的路线，改用坐标同步（{ex.GetType().Name}）。");
                        }
                    }

                    var sig = new PawnSignature(qx, qz, rot, hp, moodBucket, flags, pathSig, route);
                    if (known && hp != prev.Hp && session.ViewerCount > session.HostileFoggedViewers.Count)
                    {
                        // HP is already in this movement sample. Group a raid's
                        // wounds without rebuilding every colony page on each hit.
                        float delay = pawns.Count >= 96 && p.Faction != Faction.OfPlayer && !p.IsPrisonerOfColony ? 1f : .25f;
                        session.NextEnvSyncRealtime = Math.Min(session.NextEnvSyncRealtime, now + delay);
                    }
                    bool changed = !known || prev != sig;
                    bool grouped = crowd && moving && includeWalkRoutes && (flags & 15) == 8;
                    if (grouped) interval = Math.Max(interval, ReplicaCrowdMotion.IntervalMs(groupPeriod, outside));
                    bool promoted = moving && interval < last.Interval;
                    if (!changed && !refresh && !promoted && !pathChanged && !(moving && speedChanged))
                        continue;

                    anyActivity |= changed;
                    bool force = !known || refresh || speedChanged || promoted || pathChanged || !sig.SameState(prev);
                    if (promoted) session.Promoted++;
                    if (grouped)
                    {
                        if (ReplicaCrowdMotion.Defer(p.thingIDNumber, batch.HostFrameMs, last.Stamp, interval, force, sig, prev))
                        {
                            session.Deferred++;
                            continue;
                        }
                        if (last.Interval == 0) session.Walks.Remove(p.thingIDNumber);
                        // The route is a drawing hint only. Keep observing it for
                        // blockage and turn detection, even outside every camera.
                        if (outside) route = 0;
                    }
                    else if (interval > 0)
                    {
                        // The last sent signature stays intact while we wait. Stops, turns,
                        // order changes, HP, clock and other non-position changes go through.
                        if (!force && ReplicaViewportPolicy.Defer(interval, last.Interval,
                            batch.HostFrameMs - last.Stamp, qx - prev.QX, qz - prev.QZ))
                        {
                            session.Reduced++;
                            session.TotalReduced++;
                            continue;
                        }
                        if (last.Interval == 0) session.Walks.Remove(p.thingIDNumber);
                    }
                    else if (moving && includeWalkRoutes && adaptive)
                    {
                        if (!session.Walks.TryGetValue(p.thingIDNumber, out var walk))
                            session.Walks[p.thingIDNumber] = walk = new();
                        var decision = walk.Sample(batch.HostFrameMs, qx / 64f, qz / 64f, route,
                            force, p.thingIDNumber, pathSig, batch.PawnDeltas.Count);
                        session.MaxPredictionError = Math.Max(session.MaxPredictionError, decision.Error);
                        switch (decision.Reason)
                        {
                            case WalkSwitchReason.Traffic: session.SwitchedCost++; break;
                            case WalkSwitchReason.Deviation: session.SwitchedError++; break;
                            case WalkSwitchReason.Unstable: session.SwitchedTurn++; break;
                            case WalkSwitchReason.NoRoute: session.SwitchedBlock++; break;
                            case WalkSwitchReason.Stable: session.Recovered++; break;
                        }
                        if (!decision.Send)
                        {
                            session.Deferred++;
                            continue;
                        }
                        // Keep the sampled route in the signature, even in coordinate
                        // mode. Otherwise an unmoving pawn looks dirty every frame.
                        route = decision.Route;
                    }
                    else if ((prev.Flags & 8) != 0) session.Walks.Remove(p.thingIDNumber);
                    if (route != 0) session.Routed++;
                    else if (moving) session.Coordinates++;
                    session.LastSentPawns[p.thingIDNumber] = (sig, batch.HostFrameMs, interval);

                    batch.PawnDeltas.Add(new CompactPawnDelta
                    {
                        ThingId = p.thingIDNumber,
                        X = drawPos.x,
                        Z = drawPos.z,
                        Rotation = rot,
                        HealthPercent = hp,
                        MoodPercent = moodPct,
                        Flags = flags,
                        PathSignature = pathSig,
                        WalkRoute = route,
                        DestX = moving ? p.pather!.Destination.Cell.x + 0.5f : drawPos.x,
                        DestZ = moving ? p.pather!.Destination.Cell.z + 0.5f : drawPos.z
                    });
                }
            }

            // 2. Door state change polling (lightweight, only emits on transition).
            var doors = sessionMap.listerBuildings?.AllBuildingsColonistOfClass<Building_Door>();
            if (doors != null)
            {
                foreach (var door in doors)
                {
                    if (door == null || !door.Spawned) continue;
                    byte state = ReplicaDoor.State(door);
                    if (!session.LastDoorStates.TryGetValue(door.thingIDNumber, out byte previous) || previous != state)
                    {
                        session.LastDoorStates[door.thingIDNumber] = state;
                        session.PendingEvents.Add(new MapDeltaEvent
                        {
                            Kind = MapDeltaEventKind.ThingUpdated,
                            ThingId = door.thingIDNumber,
                            Flags = BuildThingFlags(door)
                        });
                    }
                }
            }

            // 2b. Fire size change polling (~2.5Hz only when fires exist and size changes meaningfully).
            if (now >= session.NextFireSyncRealtime)
            {
                session.NextFireSyncRealtime = now + 0.4f;
                var fires = sessionMap.listerThings?.ThingsOfDef(ThingDefOf.Fire);
                if (fires is { Count: > 0 })
                {
                    for (int i = 0; i < fires.Count; i++)
                    {
                        if (fires[i] is not Fire { Spawned: true } f) continue;
                        int sz = EncodeFireSize(f);
                        if (!session.LastFireSizes.TryGetValue(f.thingIDNumber, out int prevSz) || Math.Abs(sz - prevSz) >= 15)
                        {
                            session.LastFireSizes[f.thingIDNumber] = sz;
                            session.PendingEvents.Add(new MapDeltaEvent
                            {
                                Kind = MapDeltaEventKind.ThingUpdated,
                                ThingId = f.thingIDNumber,
                                IntValue = sz
                            });
                        }
                    }
                }
            }

            // Read the final value, coalescing all changes for a stack in this
            // frame. Limit bursts when an allow-all tool touches the whole map.
            if (session.ChangedItems.Count != 0)
            {
                int budget = 256;
                foreach (var (id, item) in session.ChangedItems)
                {
                    session.ChangedItems.Remove(id);
                    if (!item.Spawned || item.Map != sessionMap) continue;
                    bool stack = ReplicaItemSync.Eligible(item) && item.def.stackLimit > 1;
                    session.PendingEvents.Add(new MapDeltaEvent
                    {
                        Kind = MapDeltaEventKind.ThingUpdated, ThingId = id, Flags = BuildThingFlags(item),
                        IntValue = stack ? item.stackCount : 0, DefName = stack ? item.def.defName : string.Empty
                    });
                    if (--budget == 0) break;
                }
            }
            session.Shots.Crowd = session.Effects.Crowd;
            session.Shots.Flush(sessionMap, batch);
            anyActivity |= batch.CombatVisuals.Count > 0;
            if (session.ViewerCount > session.HostileFoggedViewers.Count)
                session.Effects.Flush(sessionMap, session.PendingEvents, batch);
            else session.Effects.Reset();

            if (session.PendingEvents.Count > 0)
            {
                anyActivity = true;
                batch.CustomDeltaBlob = MapDeltaEvent.EncodeList(session.PendingEvents);
                session.PendingEvents.Clear();
            }

            if (session.ViewerCount > session.HostileFoggedViewers.Count)
                ReplicaReadouts.CaptureCombat(sessionMap, batch);
            batch.WorkProgress = ReplicaWorkProgress.CaptureChanged(sessionMap, ref session.LastProgress, batch.HasEnvSync);
            // A quiet map still needs occasional time anchors, not an entire
            // colony refresh to keep native visuals moving. No idle traffic on pause.
            bool clockDue = batch.HostTimeSpeed != 0 && now - session.LastClock >= .20f;
            if (!clockDue && !batch.HasEnvSync && !batch.HasRightPanelSync && batch.ColonyStatus == null && batch.Turrets == null && batch.Suppression == null && batch.WorkProgress == null && batch.PawnDeltas.Count == 0 && batch.CombatVisuals.Count == 0 && batch.CustomDeltaBlob.Length == 0)
            {
                RecordSample(session, batch, started);
                continue;
            }
            session.LastClock = now;
            batch.Sequence = ++session.Sequence;

            // 1. Send unclipped stream to friendly co-op/ally viewers (server excludes hostile attackers).
            if (session.ViewerCount > session.HostileFoggedViewers.Count)
            {
                batch.TargetViewerId = string.Empty;
                bool sent = RimSphereRuntime.Transport.Send(batch);
                if (sent && batch.ColonyStatus?.Extras?.GlobalModStates != null)
                    Compat.ModSyncBridge.ConfirmGlobalsWritten(batch.ColonyStatus.Extras.WrittenGlobalSchemas);
                if (sent && fullRefresh && pawns != null) session.Views.ConfirmFullRefresh();
                if (sent && pendingPanelSig != null)
                {
                    session.LastRightPanelSig = pendingPanelSig;
                    session.Letters.Accept(batch.HostLetters.Count);
                }
            }

            // 2. For each active PvP attacker, run TRUE host-side Fog-of-War LOS clipping + dynamic exploration (Anti-MapHack).
            if (session.HostileFoggedViewers.Count > 0)
            {
                var defenderColonistIds = new HashSet<int>();
                var allSpawned = sessionMap.mapPawns?.AllPawnsSpawned;
                if (allSpawned != null)
                {
                    for (int pi = 0; pi < allSpawned.Count; pi++)
                    {
                        Pawn dp = allSpawned[pi];
                        if (dp != null && dp.Faction == Faction.OfPlayer)
                            defenderColonistIds.Add(dp.thingIDNumber);
                    }
                }
                foreach (string attackerId in session.HostileFoggedViewers)
                {
                    var (ownedIds, observers) = Combat.WarClientManager.GetInvaderObservers(sessionMap, attackerId);
                    var clipped = FogOfWarFilter.ClipDeltaBatch(
                        batch,
                        ownedIds,
                        observers,
                        FogOfWarFilter.DefaultAttackerSightRadius,
                        (x, z) => IsCellOpaqueForLos(sessionMap, x, z),
                        defenderColonistIds);
                    clipped.TargetViewerId = attackerId;

                    ExpandHostileVision(session, sessionMap, attackerId, ownedIds, observers, clipped, now);

                    if (clipped.HasEnvSync || clipped.ColonyStatus != null || clipped.PawnDeltas.Count > 0 ||
                        clipped.CombatVisuals.Count > 0 || clipped.CustomDeltaBlob.Length > 0)
                        RimSphereRuntime.Transport.Send(clipped);
                }
            }
            RecordSample(session, batch, started);
        }

        IsSamplingAny = SessionsByKey.Count > 0;
        // Keep a stable cadence on 60 Hz hosts without accumulating a frame of error per sample.
        float sampleInterval = anyActivity ? ActiveSampleIntervalSec : IdleSampleIntervalSec;
        _nextSampleRealtime = Math.Max(now + sampleInterval * 0.5f, _nextSampleRealtime + sampleInterval);
    }

    private static void RecordSample(StreamSession session, ReplicaDeltaBatchPacket batch, long started)
    {
        long now = batch.HostFrameMs;
        if (session.LastSampleMs > 0 && batch.HostTimeSpeed != 0)
            session.LongestIntervalMs = Math.Max(session.LongestIntervalMs, now - session.LastSampleMs);
        session.LastSampleMs = batch.HostTimeSpeed == 0 ? 0 : now;
        session.LongestWorkMs = Math.Max(session.LongestWorkMs,
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        session.Samples++;
        if (session.ReportAtMs == 0) session.ReportAtMs = now + 15000;
        if (now < session.ReportAtMs) return;
        var stats = RimSphereRuntime.Transport.Telemetry;
        RimSphereLog.Diagnostic("REPLICA", $"房主本段采样 {session.Samples} 次，运行中最长间隔 {session.LongestIntervalMs} ms，最长采样及入队 {session.LongestWorkMs:0.0} ms，最新序号 {session.Sequence}，本机累计合并 {stats.CoalescedReplicaFrames}，跳过 {stats.DroppedStaleReplicaFrames}，路线校准 {session.Routed}，沿原路省去 {session.Deferred} 次位置更新。");
        RimSphereLog.Diagnostic("REPLICA", $"移动自动切换 坐标更新 {session.Coordinates}，按流量回退 {session.SwitchedCost}，位置偏差 {session.SwitchedError}（最大 {session.MaxPredictionError:0.00} 格），方向或步速不稳 {session.SwitchedTurn}，无可用路线 {session.SwitchedBlock}，恢复路线 {session.Recovered}。");
        RimSphereLog.Diagnostic("REPLICA", $"镜头缓冲 {(session.UsingViews ? "开启" : "全图更新")}，本段省去 {session.Reduced} 次远处位置更新，提高频率 {session.Promoted} 次。");
        session.Reduced = session.Promoted = 0;
        session.Deferred = session.Routed = session.Coordinates = 0;
        session.SwitchedCost = session.SwitchedError = session.SwitchedTurn = session.SwitchedBlock = session.Recovered = 0;
        session.MaxPredictionError = 0;
        session.ReportAtMs = now + 15000;
        session.LongestIntervalMs = session.Samples = 0;
        session.LongestWorkMs = 0;
    }

    private static bool IsCellOpaqueForLos(Map map, int x, int z)
    {
        IntVec3 c = new IntVec3(x, 0, z);
        if (!c.InBounds(map)) return true;
        Building? edifice = c.GetEdifice(map);
        return edifice != null && edifice.def.blockLight;
    }

    // Send the initial map before incremental changes.
    private static void SendInitialSnapshot(StreamSession session, string targetViewerId, bool isHostileFogged)
    {
        if (session.Map is not { Disposed: false } map) return;
        try
        {
            var defLookup = new Dictionary<string, ushort>(StringComparer.Ordinal);
            int cellCount = map.cellIndices.NumGridCells;

        Vector2 longLat = Find.WorldGrid != null && map.Tile.Valid
            ? Find.WorldGrid.LongLatOf(map.Tile)
            : Vector2.zero;
        string weatherDefName = map.weatherManager?.CurWeatherPerceived?.defName ?? string.Empty;
        TickManager clock = Find.TickManager;

        var snap = new MapSnapshotData
        {
            SettlementKey = session.SettlementKey,
            SettlementName = UI.ColonyName.Read(map),
            SizeX = map.Size.x,
            SizeZ = map.Size.z,
            HostSimTime = clock.TicksGame / 60f,
            DayPercent = GenLocalDate.DayPercent(map),
            SunGlow = map.skyManager?.CurSkyGlow ?? 1f,
            HostTicksGame = clock.TicksGame,
            HostTimeSpeed = ReadHostSpeed(clock),
            HostGameStartAbsTick = clock.gameStartAbsTick,
            HostTileLong = longLat.x,
            HostTileLat = longLat.y,
            HostOutdoorTemp = map.mapTemperature?.OutdoorTemp ?? 21f,
            HostWeatherDefName = weatherDefName,
            HostTileId = map.Tile.Valid ? map.Tile.tileId : -1,
            HostLayerId = map.Tile.Valid ? (map.Tile.Layer?.LayerID ?? 0) : 0,
            HostRenderWorld = map.generatorDef?.renderWorld == true || map.Tile.LayerDef?.isSpace == true,
            TerrainGrid = new ushort[cellCount],
            RoofGrid = new ushort[cellCount],
            FogGrid = new byte[cellCount]
        };
        session.LastSentWeatherDef = weatherDefName;
        session.NextEnvSyncRealtime = Time.realtimeSinceStartup + 1.0f;

        if (!isHostileFogged)
        {
            snap.ColonyStatus = ReplicaReadouts.Capture(map, initial: true);
            try { snap.ItemVisuals = ReplicaItemVisualSync.Capture(map, initial: true); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 物品外观快照采集失败：{ex.Message}", 508914); }
            snap.WorkProgress = ReplicaWorkProgress.Capture(map);
            snap.HostAlerts = CaptureHostAlerts(map, null);
            // New subscribers also need the current targets and circuit membership.
            session.LastRightPanelSig = string.Empty;
            session.WorkState.Refresh();
            snap.HostLetters = session.Letters.Snapshot(session.ViewerCount > session.HostileFoggedViewers.Count + 1);
            HostLetterOutbox.AppendTargets(map, snap.HostLetters, session.PendingEvents);
        }

        for (int i = 0; i < cellCount; i++)
        {
            IntVec3 c = map.cellIndices.IndexToCell(i);
            TerrainDef? terr = map.terrainGrid.TerrainAt(c);
            RoofDef? roof = map.roofGrid.RoofAt(c);
            snap.TerrainGrid[i] = snap.InternDef(terr?.defName, defLookup);
            snap.RoofGrid[i] = snap.InternDef(roof?.defName, defLookup);
            snap.FogGrid[i] = map.fogGrid.IsFogged(c) ? (byte)1 : (byte)0;
            TerrainDef? fd = map.terrainGrid.FoundationAt(i);
            if (fd != null)
            {
                if (snap.FoundationGrid.Length == 0) snap.FoundationGrid = new ushort[cellCount];
                snap.FoundationGrid[i] = snap.InternDef(fd.defName, defLookup);
            }
        }

        // Things (buildings, blueprints, frames, items, plants).
        int skippedGroundcover = 0;
        foreach (Thing t in map.listerThings.AllThings)
        {
            if (t == null || !t.Spawned || t is Pawn || ShouldSkipThing(t)) continue;
            if (IsFilteredDecorativeGroundcover(t, map))
            {
                skippedGroundcover++;
                continue;
            }

            int snapStack = t is Fire snapFire ? EncodeFireSize(snapFire) : session.WildPlants.SpawnValue(t);
            if (t is Fire) session.LastFireSizes[t.thingIDNumber] = snapStack;
            snap.Things.Add(new CompactThingRecord
            {
                ThingId = t.thingIDNumber,
                DefIdx = snap.InternDef(t.def.defName, defLookup),
                StuffIdx = snap.InternDef(GetThingStuffDefName(t), defLookup),
                CellX = (ushort)t.Position.x,
                CellZ = (ushort)t.Position.z,
                Rotation = t.Rotation.AsByte,
                StackCount = snapStack,
                HitPoints = t.def.useHitPoints ? t.HitPoints : -1,
                Flags = BuildThingFlags(t),
                FactionTag = ComputeFactionTag(t.Faction),
                AuthorName = PlanAttributionTracker.GetThingAuthor(t.thingIDNumber)
            });
        }

        // Pawns (look + initial compact state + exact Scribe payload for player colonists).
        var colonistsToPack = new List<Pawn>();
        foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
        {
            if (p == null || !p.Spawned) continue;
            var look = TravelPortraits.Capture(p, snap, defLookup);

            if (!isHostileFogged && p.Faction == Faction.OfPlayer && p.RaceProps.Humanlike)
                colonistsToPack.Add(p);

            snap.Pawns.Add(look);
            Vector3 pos = MovementPosition(p);
            snap.PawnStates.Add(new CompactPawnDelta
            {
                ThingId = p.thingIDNumber,
                X = pos.x,
                Z = pos.z,
                Rotation = p.Rotation.AsByte,
                HealthPercent = (byte)Math.Clamp((int)(p.health.summaryHealth.SummaryHealthPercent * 100f), 0, 100),
                MoodPercent = look.MoodPercent,
                Flags = BuildPawnFlags(p, p.pather?.Moving == true)
            });
        }

        if (!isHostileFogged && colonistsToPack.Count > 0)
        {
            try
            {
                var ordered = colonistsToPack
                    .OrderBy(p => p.playerSettings?.displayOrder ?? 0)
                    .Take(32)
                    .ToList();
                byte[] blob = Transfer.ScribeTransferPacker.PackReplicaPawns(ordered);
                if (blob.Length > 0)
                {
                    snap.ColonistScribeBlob = blob;
                    snap.ColonistScribeThingIds = ordered.Select(p => p.thingIDNumber).ToList();
                    foreach (int id in snap.ColonistScribeThingIds)
                        session.SentExactColonistIds.Add(id);
                }
                session.LastSentFactionName = string.Empty;
            }
            catch (Exception ex)
            {
                RimSphereLog.Warn("REPLICA", $"打包房主殖民者外观 Scribe 失败，将回退轻量外观：{ex.Message}");
            }
        }

        // Designations (mine, cut, plan, deconstruct, haul, etc.).
        if (map.designationManager?.AllDesignations != null)
        {
            foreach (Designation d in map.designationManager.AllDesignations)
            {
                if (d?.def == null) continue;
                IntVec3 cell = d.target.HasThing ? d.target.Thing.Position : d.target.Cell;
                snap.Designations.Add(new CompactDesignationRecord
                {
                    DesignationDefIdx = snap.InternDef(d.def.defName, defLookup),
                    CellX = (ushort)Math.Clamp(cell.x, 0, 65535),
                    CellZ = (ushort)Math.Clamp(cell.z, 0, 65535),
                    TargetThingId = d.target.HasThing ? d.target.Thing.thingIDNumber : 0,
                    AuthorName = PlanAttributionTracker.GetPlanCellAuthor(map, cell)
                });
            }
        }

        MapSnapshotData outboundSnap = snap;
        if (isHostileFogged && !string.IsNullOrEmpty(targetViewerId))
        {
            var (ownedIds, observers) = Combat.WarClientManager.GetInvaderObservers(map, targetViewerId);
            outboundSnap = FogOfWarFilter.ClipSnapshotForAttacker(
                snap,
                ownedIds,
                observers,
                FogOfWarFilter.DefaultAttackerSightRadius,
                (x, z) => IsCellOpaqueForLos(map, x, z));

            // Pack ONLY the attacker's own invading pawns so they keep exact mod race/hair/apparel/weapons.
            var ownInvaders = map.mapPawns.AllPawnsSpawned
                .Where(p => p != null && ownedIds.Contains(p.thingIDNumber))
                .ToList();
            if (ownInvaders.Count > 0)
            {
                try
                {
                    byte[] invBlob = Transfer.ScribeTransferPacker.PackReplicaPawns(ownInvaders);
                    if (invBlob.Length > 0)
                    {
                        outboundSnap.ColonistScribeBlob = invBlob;
                        outboundSnap.ColonistScribeThingIds = ownInvaders.Select(p => p.thingIDNumber).ToList();
                    }
                }
                catch (Exception ex)
                {
                    RimSphereLog.Warn("REPLICA", $"打包进攻方自有小人外观失败，回退轻量外观：{ex.Message}");
                }
            }

            // Initialize per-attacker dynamic exploration state.
            int cellTotal = outboundSnap.FogGrid.Length;
            var fogMask = new byte[(cellTotal + 7) / 8];
            for (int fi = 0; fi < cellTotal; fi++)
                if (outboundSnap.FogGrid[fi] != 0) fogMask[fi >> 3] |= (byte)(1 << (fi & 7));
            var vis = new StreamSession.AttackerVisionState
            {
                SizeX = map.Size.x,
                SizeZ = map.Size.z,
                FogMask = fogMask,
                NextScanAt = Time.realtimeSinceStartup + 0.15f
            };
            foreach (var t in outboundSnap.Things) vis.RevealedThingIds.Add(t.ThingId);
            foreach (var p in outboundSnap.Pawns) vis.RevealedPawnIds.Add(p.ThingId);
            session.AttackerVision[targetViewerId] = vis;
        }

            ReplicaSnapshotPolicy.SortThingsForCompression(outboundSnap.Things);
            byte[] encoded = outboundSnap.Encode();
            uint snapId = ++_snapshotCounter;
            var chunks = MapSnapshotData.SplitIntoChunks(session.SettlementKey, targetViewerId, snapId, encoded);
            bool offerViews = !isHostileFogged;
            if (offerViews)
            {
                session.Views.SetBandSlot(ReplicaBandSync.GetBandSlot(map));
                if (!string.IsNullOrEmpty(targetViewerId))
                    session.Views.Expect(targetViewerId, snapId);
                else
                    foreach (string fid in session.FriendlyViewers)
                        session.Views.Expect(fid, snapId);
            }
            foreach (var chunk in chunks)
            {
                chunk.IsHostileFoggedViewer = isHostileFogged;
                chunk.SupportsViewport = offerViews && chunk.ChunkIndex + 1 == chunk.TotalChunks;
                RimSphereRuntime.Transport.Send(chunk);
            }

            string targetDesc = string.IsNullOrEmpty(targetViewerId) ? "all-friendly" : targetViewerId;
            RimSphereLog.Diagnostic("REPLICA", $"已发送基地快照 #{snapId}（{encoded.Length:N0} B 原始，迷雾={isHostileFogged}，{chunks.Count} 片，{outboundSnap.Things.Count} 物体，跳过装饰野草={skippedGroundcover}，{outboundSnap.Pawns.Count} 小人）-> {targetDesc}");
        }
        catch (Exception ex)
        {
            RimSphereLog.Error("REPLICA", $"生成/发送基地快照失败 ({session.SettlementKey})", ex);
        }
    }

    // Include visible threats near the reported views.
    private static void ExpandHostileVision(
        StreamSession session,
        Map map,
        string attackerId,
        HashSet<int> ownedIds,
        List<FogOfWarFilter.ObserverPos> observers,
        ReplicaDeltaBatchPacket clipped,
        float now)
    {
        if (!session.AttackerVision.TryGetValue(attackerId, out var vis))
        {
            int count = map.cellIndices.NumGridCells;
            var fogMask = new byte[(count + 7) / 8];
            Array.Fill(fogMask, (byte)0xFF);
            vis = new StreamSession.AttackerVisionState
            {
                SizeX = map.Size.x,
                SizeZ = map.Size.z,
                FogMask = fogMask,
                NextScanAt = 0f
            };
            session.AttackerVision[attackerId] = vis;
        }

        List<MapDeltaEvent>? extraEvents = null;
        void AddEvent(MapDeltaEvent ev)
        {
            extraEvents ??= clipped.CustomDeltaBlob.Length > 0
                ? MapDeltaEvent.DecodeList(clipped.CustomDeltaBlob)
                : new List<MapDeltaEvent>();
            extraEvents.Add(ev);
        }

        bool fogChanged = false;
        // A visible hit can arrive during the 150 ms scan interval. Publish its
        // normal LOS-checked exploration update in the same frame as the pulse.
        if (observers.Count > 0 && vis.FogMask.Length > 0 &&
            (now >= vis.NextScanAt || FogOfWarFilter.HasUnrevealedDamage(clipped, vis.FogMask, vis.SizeX, vis.SizeZ)))
        {
            vis.NextScanAt = now + 0.15f;
            float r = FogOfWarFilter.DefaultAttackerSightRadius;
            float rSq = r * r;
            int ri = (int)MathF.Ceiling(r);
            for (int oi = 0; oi < observers.Count; oi++)
            {
                var obs = observers[oi];
                int ox = (int)MathF.Floor(obs.X);
                int oz = (int)MathF.Floor(obs.Z);
                int minX = Math.Max(0, ox - ri);
                int maxX = Math.Min(vis.SizeX - 1, ox + ri);
                int minZ = Math.Max(0, oz - ri);
                int maxZ = Math.Min(vis.SizeZ - 1, oz + ri);
                for (int z = minZ; z <= maxZ; z++)
                {
                    int rowBase = z * vis.SizeX;
                    for (int x = minX; x <= maxX; x++)
                    {
                        int idx = rowBase + x;
                        int byteIdx = idx >> 3;
                        if (byteIdx >= vis.FogMask.Length) continue;
                        int bit = 1 << (idx & 7);
                        if ((vis.FogMask[byteIdx] & bit) == 0) continue;
                        float dx = (x + 0.5f) - obs.X;
                        float dz = (z + 0.5f) - obs.Z;
                        if (dx * dx + dz * dz > rSq) continue;
                        if (!FogOfWarFilter.HasLineOfSight(ox, oz, x, z, (lx, lz) => IsCellOpaqueForLos(map, lx, lz)))
                            continue;

                        vis.FogMask[byteIdx] &= (byte)~bit;
                        fogChanged = true;

                        var cell = new IntVec3(x, 0, z);
                        var list = cell.GetThingList(map);
                        for (int ti = 0; ti < list.Count; ti++)
                        {
                            Thing t = list[ti];
                            if (t == null || !t.Spawned || t is Pawn || ShouldSkipThing(t) || IsFilteredDecorativeGroundcover(t, map))
                                continue;
                            if (!vis.RevealedThingIds.Add(t.thingIDNumber)) continue;

                            byte flags = BuildThingFlags(t);
                            int intVal = t is Fire sf ? EncodeFireSize(sf)
                                : t is Building && t.def.stackLimit == 1 && t.Faction != null && t.Faction != Faction.OfPlayer
                                    ? (ComputeFactionTag(t.Faction) == 3 ? -3 : -2)
                                    : session.WildPlants.SpawnValue(t);
                            if (t.Faction == Faction.OfPlayer)
                            {
                                flags = (byte)(flags & ~0x08);
                                if (t is Building && t.def.stackLimit == 1)
                                    intVal = -3;
                            }
                            AddEvent(new MapDeltaEvent
                            {
                                Kind = MapDeltaEventKind.ThingSpawned,
                                ThingId = t.thingIDNumber,
                                DefName = t.def.defName,
                                StuffDefName = GetThingStuffDefName(t),
                                CellX = (ushort)Math.Clamp(t.Position.x, 0, 65535),
                                CellZ = (ushort)Math.Clamp(t.Position.z, 0, 65535),
                                Rotation = t.Rotation.AsByte,
                                IntValue = intVal,
                                Flags = flags
                            });
                        }
                    }
                }
            }
        }

        // Reconcile pawns entering/leaving attacker line-of-sight every tick.
        // Scan live spawned pawns (NOT delta-compressed clipped.PawnDeltas, which omits
        // stationary pawns on quiet ticks and caused constant despawn/respawn flickering).
        var deltaIds = new HashSet<int>();
        for (int i = 0; i < clipped.PawnDeltas.Count; i++)
            deltaIds.Add(clipped.PawnDeltas[i].ThingId);

        var visibleNow = new HashSet<int>();
        float sightRadius = FogOfWarFilter.DefaultAttackerSightRadius;
        bool IsOpaque(int cx, int cz) => IsCellOpaqueForLos(map, cx, cz);
        var allSpawned = map.mapPawns.AllPawnsSpawned;
        for (int i = 0; i < allSpawned.Count; i++)
        {
            Pawn p = allSpawned[i];
            if (p == null || !p.Spawned) continue;
            int pid = p.thingIDNumber;
            bool isOwned = ownedIds.Contains(pid);
            if (!isOwned)
            {
                if (observers.Count == 0) continue;
                Vector3 drawPos = p.DrawPos;
                if (!FogOfWarFilter.IsPointVisible(drawPos.x, drawPos.z, observers, sightRadius, IsOpaque))
                    continue;
            }

            visibleNow.Add(pid);
            if (!vis.RevealedPawnIds.Add(pid)) continue;

            int devBits = p.RaceProps.Humanlike ? ((int)p.DevelopmentalStage & 0xF) : 0;
            byte spawnFlags = isOwned
                ? ReplicaHostilityFlags.PackSpawn(1, false)
                : p.Faction == Faction.OfPlayer
                    ? ReplicaHostilityFlags.PackSpawn(3, true)
                    : ReplicaHostility.SpawnFlags(ComputeFactionTag(p.Faction), p);
            AddEvent(new MapDeltaEvent
            {
                Kind = MapDeltaEventKind.PawnSpawned,
                ThingId = pid,
                DefName = p.kindDef?.defName ?? p.def.defName,
                StuffDefName = p.def.defName,
                IntValue = ((int)p.gender & 0x3) | (devBits << 2),
                CellX = (ushort)Math.Clamp(p.Position.x, 0, 65535),
                CellZ = (ushort)Math.Clamp(p.Position.z, 0, 65535),
                Rotation = p.Rotation.AsByte,
                Flags = spawnFlags,
                Label = p.LabelShortCap ?? p.LabelCap ?? "Pawn"
            });

            if (!deltaIds.Contains(pid))
            {
                Vector3 pos = MovementPosition(p);
                byte flags = BuildPawnFlags(p, p.pather?.Moving == true);
                if (isOwned)
                    flags = (byte)(flags & ~0x10);
                else if (p.Faction == Faction.OfPlayer)
                    flags = (byte)(flags | 0x10);

                clipped.PawnDeltas.Add(new CompactPawnDelta
                {
                    ThingId = pid,
                    X = pos.x,
                    Z = pos.z,
                    Rotation = p.Rotation.AsByte,
                    HealthPercent = (byte)Math.Clamp((int)(p.health.summaryHealth.SummaryHealthPercent * 100f), 0, 100),
                    MoodPercent = (byte)(p.needs?.mood != null ? Math.Clamp((int)(p.needs.mood.CurLevelPercentage * 100f), 0, 100) : 50),
                    Flags = flags
                });
                deltaIds.Add(pid);
            }
        }

        // Hide enemy pawns that step back out of LOS or despawn (true Anti-MapHack).
        List<int>? toHide = null;
        foreach (int id in vis.RevealedPawnIds)
        {
            if (ownedIds.Contains(id) || visibleNow.Contains(id)) continue;
            toHide ??= new List<int>();
            toHide.Add(id);
        }
        if (toHide != null)
        {
            for (int i = 0; i < toHide.Count; i++)
            {
                int hid = toHide[i];
                vis.RevealedPawnIds.Remove(hid);
                AddEvent(new MapDeltaEvent
                {
                    Kind = MapDeltaEventKind.PawnDespawned,
                    ThingId = hid
                });
            }
        }

        if (extraEvents != null)
            clipped.CustomDeltaBlob = MapDeltaEvent.EncodeList(extraEvents);
        if (fogChanged)
            clipped.ColonyStatus = new ReplicaColonyStatus { FogMask = (byte[])vis.FogMask.Clone() };
    }

    internal static uint ColorToRgba(Color c) =>
        ((uint)Math.Clamp((int)(c.r * 255f), 0, 255) << 24)
        | ((uint)Math.Clamp((int)(c.g * 255f), 0, 255) << 16)
        | ((uint)Math.Clamp((int)(c.b * 255f), 0, 255) << 8)
        | (uint)Math.Clamp((int)(c.a * 255f), 0, 255);

    private static List<RemoteAlertDto> CaptureHostAlerts(Map map, List<MapDeltaEvent>? targets)
    {
        var result = new List<RemoteAlertDto>();
        try
        {
            if (Find.Alerts == null) return result;
            if (AlertsActiveField?.GetValue(Find.Alerts) is not List<Alert> active) return result;

            foreach (Alert a in active)
            {
                if (a == null || !a.Active) continue;
                try
                {
                    string label = a.Label ?? string.Empty;
                    if (string.IsNullOrEmpty(label)) continue;
                    string exp = string.Empty;
                    try
                    {
                        exp = a.GetExplanation().Resolve() ?? string.Empty;
                        if (exp.Length > 400) exp = exp[..400];
                    }
                    catch
                    {
                    }
                    result.Add(new RemoteAlertDto
                    {
                        Label = label,
                        Priority = (byte)a.Priority,
                        Explanation = exp
                    });
                    if (targets != null) ReplicaAlertNavigation.Capture(map, a, result.Count - 1, targets);
                    if (result.Count >= 16) break;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return result;
    }

    [HarmonyPatch(typeof(LetterStack), nameof(LetterStack.ReceiveLetter),
        new[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) })]
    private static class CaptureIncomingLetter
    {
        [HarmonyPriority(Priority.First)]
        private static void Postfix(LetterStack __instance, Letter __0, int __2)
        {
            // Scheduled letters call this overload again on arrival. A suppressed
            // letter is never inserted, even when delayTicks is zero.
            if (!IsSamplingAny || __2 > 0 || __0 == null || ReplicaClientManager.ShouldIsolatePureCoopReplica ||
                !ReferenceEquals(Find.LetterStack, __instance) || !__instance.LettersListForReading.Contains(__0)) return;
            foreach (var session in SessionsByKey.Values)
                if (session.ViewerCount > session.HostileFoggedViewers.Count && session.Map is { Disposed: false })
                    session.Letters.Capture(__0);
        }
    }

    private static int EncodeFireSize(Fire f) =>
        Math.Clamp((int)MathF.Round(f.fireSize * 100f), 10, 200);

    private static void SamplePawnAim(StreamSession session, Map map, Pawn p, bool crowd)
    {
        int id = p.thingIDNumber;
        if (p.Dead || p.Downed)
        {
            if (session.LastCombatAims.Remove(id))
                ReplicaEffectSampler.EmitStopAim(map, p);
            return;
        }
        bool hasTarget = false;
        Vector3 targetPos = default;
        IntVec3 targetCell = default;
        int warmup = 0;
        if (p.stances?.curStance is Stance_Busy busy && busy.focusTarg.IsValid && !busy.neverAimWeapon)
        {
            targetPos = busy.focusTarg.CenterVector3;
            targetCell = busy.focusTarg.Cell;
            warmup = busy is Stance_Warmup ? Math.Clamp(busy.ticksLeft, 1, 255) : 0;
            hasTarget = true;
        }
        else if (p.CurJob?.def == JobDefOf.AttackMelee && p.CurJob.targetA.IsValid &&
                 p.Position.AdjacentTo8WayOrInside(p.CurJob.targetA.Cell))
        {
            targetPos = p.CurJob.targetA.CenterVector3;
            targetCell = p.CurJob.targetA.Cell;
            hasTarget = true;
        }
        if (hasTarget && targetCell.InBounds(map) && !targetCell.Fogged(map))
        {
            Vector3 dir = targetPos - p.DrawPos;
            if (dir.x * dir.x + dir.z * dir.z >= 0.0001f)
            {
                float angle = dir.AngleFlat();
                byte angleByte = (byte)(Mathf.RoundToInt(Mathf.Repeat(angle, 360f) * (256f / 360f)) & 255);
                int warmupBucket = warmup > 0 ? Math.Max(1, (warmup + 14) / 15) : 0;
                if (!session.LastCombatAims.TryGetValue(id, out var prevAim) ||
                    ReplicaCrowdVisuals.ChangeAim(crowd, targetCell.x - prevAim.CellX, targetCell.z - prevAim.CellZ,
                        prevAim.Angle, angleByte, prevAim.WarmupBucket, warmupBucket))
                {
                    session.LastCombatAims[id] = (targetCell.x, targetCell.z, angleByte, warmupBucket);
                    ReplicaEffectSampler.EmitAim(map, p, targetCell, angle, warmup);
                }
            }
        }
        else if (session.LastCombatAims.Remove(id))
        {
            ReplicaEffectSampler.EmitStopAim(map, p);
        }
    }

    private static string BuildRightPanelSig(List<RemoteAlertDto> alerts, List<MapDeltaEvent> targets)
    {
        var sb = new System.Text.StringBuilder(256);
        foreach (var a in alerts)
            sb.Append(a.Priority).Append(':').Append(a.Label).Append(':').Append(a.Explanation).Append('|');
        foreach (var target in targets)
        {
            sb.Append(target.IntValue).Append('/').Append(target.ThingId).Append('|');
            if (target.ThingId == 0) sb.Append(target.CellX).Append('/').Append(target.CellZ).Append('|');
        }
        return sb.ToString();
    }

    private static string GetThingStuffDefName(Thing t) =>
        (t is Blueprint_Build bp ? bp.stuffToUse?.defName : t.Stuff?.defName) ?? string.Empty;

    // The rendered spring trails the actual walk on camera, but resets to the
    // root off camera. Sample the same native root for both. This also keeps
    // crawling, sitting and collision offsets without advancing the host drawer.
    private static Vector3 MovementPosition(Pawn pawn)
    {
        if (pawn.pather == null) return pawn.Position.ToVector3Shifted();
        var motion = pawn.Drawer.tweener;
        if (MovementRoot != null) return MovementRoot(motion);
        // Keep the previous rendering fallback on versions without this helper.
        motion.PreDrawPosCalculation();
        return motion.TweenedPos;
    }

    // Only export a short prefix of the path the game is actually following.
    // A repath, a blocking stance or a door can invalidate even the next step.
    private static uint CaptureWalkRoute(Pawn pawn, Map map, Vector3 drawPos, int wireX, int wireZ)
    {
        var follower = pawn.pather;
        if (!follower.MovingNow || follower.debugDisabled || follower.curPathJobIsStale ||
            follower.curPathRequest != null || !follower.Destination.IsValid ||
            pawn.Dead || pawn.Downed || pawn.Crawling || pawn.stances?.FullBodyBusy != false ||
            pawn.IsFighting() || follower.curPath is not { Found: true, NodesLeftCount: > 0 } path ||
            path.NodesLeftCount > path.NodesReversed.Count) return 0;

        IntVec3 current = pawn.Position;
        IntVec3 next = follower.nextCell;
        bool collide = PawnUtility.ShouldCollideWithPawns(pawn);
        if (path.Peek(0) != next || !CanPreviewStep(pawn, map, current, next, collide)) return 0;

        // Anchor to the decoded cell, including the case where 1/64 rounding
        // crossed a cell boundary. Never aim backwards at a cell already passed.
        bool behind = (drawPos.x - current.x - .5f) * (next.x - current.x) +
                      (drawPos.z - current.z - .5f) * (next.z - current.z) < -.015625f;
        IntVec3 first = behind ? current : next;
        uint route = ReplicaWalkRoute.Start(first.x - wireX, first.z - wireZ);
        if (route == 0) return 0;
        if (behind) route = ReplicaWalkRoute.Append(route, next.x - current.x, next.z - current.z);

        // SetupMoveIntoNextCell has already consumed nextCell, so Peek(0)
        // is that cell and Peek(1) is the following one. Never consume nodes.
        int limit = Math.Min(path.NodesLeftCount - 1, behind ? 5 : 6);
        for (int i = 1; i <= limit; i++)
        {
            IntVec3 cell = path.Peek(i);
            if (!CanPreviewStep(pawn, map, next, cell, collide)) break;
            route = ReplicaWalkRoute.Append(route, cell.x - next.x, cell.z - next.z);
            next = cell;
        }
        return route;
    }

    private static bool CanPreviewStep(Pawn pawn, Map map, IntVec3 from, IntVec3 to, bool collide)
    {
        if (!to.InBounds(map) || !from.AdjacentTo8Way(to) || !to.WalkableBy(map, pawn)) return false;
        if (to.GetEdifice(map) is { } building && (building is Building_Door || building.BlocksPawn(pawn)))
            return false;
        if (collide && PawnUtility.AnyPawnBlockingPathAt(to, pawn)) return false;
        if (from.x == to.x || from.z == to.z) return true;
        var context = map.pathing.For(pawn);
        return !PathUtility.BlocksDiagonalMovement(from.x, to.z, context, false) &&
               !PathUtility.BlocksDiagonalMovement(to.x, from.z, context, false);
    }

    internal static bool IsFilteredDecorativeGroundcover(Thing t, Map? map)
    {
        if (RimSphereMod.Settings.SyncDecorativeWildPlants) return false;
        if (t is not Plant p || p.def?.plant is not { } props) return false;
        bool blocksWindOrLight = p.def.blockWind || p.def.blockLight || p.def.altitudeLayer >= AltitudeLayer.Building;
        bool hasSpecialComp = p.def.HasComp(typeof(CompGlower)) || p.def.HasComp(typeof(CompSpawnSubplant));
        bool hasDesignation = map?.designationManager?.DesignationOn(p) != null;
        bool isBurning = p.HasAttachment(ThingDefOf.Fire);
        return ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(
            isPlant: true,
            isSown: p.sown,
            isTree: props.IsTree,
            harvestable: props.Harvestable,
            hasHarvestThing: props.harvestedThingDef != null,
            warnIfMarkedForCut: props.warnIfMarkedForCut,
            standable: p.def.passability == Traversability.Standable,
            pathCost: p.def.pathCost,
            fillPercent: p.def.fillPercent,
            blocksWindOrLight: blocksWindOrLight,
            hasSpecialComp: hasSpecialComp,
            hasDesignation: hasDesignation,
            isBurning: isBurning);
    }

    private static bool ShouldSkipThing(Thing t)
    {
        if (t.def == null) return true;
        if (ReplicaShotSampler.IsShot(t) || t is Mote or Explosion or Skyfaller or Corpse or MinifiedThing or Blueprint_Install or UnfinishedThing)
            return true;
        // RimWorld sets ThingCategory.Ethereal on all blueprint defs; allow Blueprint_Build through explicitly.
        if (t is Blueprint_Build)
            return false;
        if (t.def.category is ThingCategory.Mote or ThingCategory.Gas or ThingCategory.Projectile or ThingCategory.Ethereal)
            return true;

        return false;
    }

    private static byte BuildThingFlags(Thing t)
    {
        byte flags = 0;
        if (ReplicaForbidState.Read(t)) flags |= 0x01;
        if (t is Blueprint || t is Frame) flags |= 0x04;
        if (t.Faction == Faction.OfPlayer) flags |= 0x08;
        flags = ReplicaItemSync.WithQuality(t, flags);
        return t is Building_Door door ? (byte)(flags | ReplicaDoor.State(door)) : flags;
    }

    private static byte BuildPawnFlags(Pawn p, bool moving)
    {
        byte flags = 0;
        if (Combat.WarClientManager.TryGetDeployedInvader(p, out var inv))
        {
            if (inv.Drafted) flags |= 0x01;
            if (inv.FireAtWill) flags |= 0x20;
        }
        else
        {
            if (p.Drafted) flags |= 0x01;
            if (p.drafter?.FireAtWill == true) flags |= 0x20;
        }
        if (p.Downed) flags |= 0x02;
        if (p.Dead) flags |= 0x04;
        if (moving) flags |= 0x08;
        if (p.HostileTo(Faction.OfPlayer)) flags |= 0x10;
        if (ReplicaQuestionMark.Capture(p)) flags |= CompactPawnDelta.QuestionMark;
        return flags;
    }

    internal static byte ComputeFactionTag(Faction? faction)
    {
        if (faction == null) return 0;
        if (faction == Faction.OfPlayer) return 1;
        if (faction.HostileTo(Faction.OfPlayer)) return 3;
        return 2;
    }
}
