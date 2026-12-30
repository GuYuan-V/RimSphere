using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Client.Transfer;
using RimSphere.Compat.Api;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Compat.BuiltInAdapters;

/// <summary>
/// Full runtime-reflection adapter for "Vanilla Factions Expanded - Empire" and "ModernEmpireTab":
/// 1. Hierarchy ("nobles" v3 + "looks" v1 + on-demand full Scribe "hydrate" for [i] InfoCard all 4 tabs + "invite").
/// 2. Permits ("permits" + "permit_op" Add/Refund).
/// 3. Vassals ("vassals" + "vassal_op" Set/ReleaseAll + UI diff forwarding).
/// 4. Honors ("honors" + "honor_op" Add/Remove/RemoveAll + safe Label/Description cache).
/// Zero compile-time dependency on VFEEmpire or ModernEmpireTab.
/// </summary>
internal sealed class VFEEmpireCompatModule : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.builtin.vfeempire";
    public string TargetModPackageId => "";

    // --- 1. Hierarchy DTOs ---
    // N holds a single name or tab-separated first, nick and last names.
    // I is the host pawn ID, K the pawn kind. Flag bits 0–2 mean invitable, downed and dead.
    public sealed record NobleDto(string N, string T, int F, string D, int P = 0, int I = 0, string K = "", byte Fl = 0);
    public sealed record SnapshotDto(List<NobleDto> Nobles);

    // Compact string-table-interned appearance payload (16 KB cap) for instant portrait rendering before Scribe hydration.
    public sealed record NobleLookDto(int I, string N, int[] V, int[] A);
    public sealed record LooksSnapshotDto(List<string> S, List<NobleLookDto> L);

    public sealed record HydrateRequestDto(List<int> Ids);
    public sealed record InviteReqDto(int NobleHostId, int ColonistHostId, int HonorCost);

    // --- 2. Permits DTOs ---
    public sealed record PermitEntryDto(string P, string T, int L);
    public sealed record ColonistPermitDto(int C, string T, int F, List<PermitEntryDto> P);
    public sealed record PermitsSnapshotDto(List<ColonistPermitDto> Rows);
    public sealed record PermitOpDto(string Op, int ColonistId, string PermitDef, int FavorCost);

    // --- 3. Vassals DTOs ---
    public sealed record VassalDto(int Tile, int Layer, string Type, int Speed, int Setting, int Days, int LordId);
    public sealed record VassalsSnapshotDto(List<VassalDto> Rows);
    public sealed record VassalOpDto(string Op, int Tile, int Layer, int LordId, int Setting);

    // --- 4. Honors DTOs ---
    public sealed record HonorEntryDto(int Id, string Def, string Label, string Desc, bool Pending, int OwnerId);
    public sealed record HonorsSnapshotDto(List<HonorEntryDto> Rows);
    public sealed record HonorOpDto(string Op, int HonorId, int ColonistId);

    // --- Reflected VFEEmpire / ModernEmpireTab / RimWorld members ---
    private static Type? _hierarchyType;
    private static FieldInfo? _hierarchyInstanceField;
    private static FieldInfo? _holdersField;
    private static FieldInfo? _initializedField;
    private static FieldInfo? _genQueueField;
    private static FieldInfo? _wornApparelField;
    private static FieldInfo? _factionPermitsField;
    private static FieldInfo? _permitLastUsedTickField;
    private static FieldInfo? _infoThingField;
    private static FieldInfo? _infoPawnField;

    private static Type? _vassalsType;
    private static FieldInfo? _vassalsInstanceField;
    private static FieldInfo? _titheInfoField;
    private static Type? _titheInfoType;
    private static FieldInfo? _titheTypeField;
    private static FieldInfo? _titheSpeedField;
    private static FieldInfo? _titheSettingField;
    private static FieldInfo? _titheDaysField;
    private static FieldInfo? _titheLordField;
    private static FieldInfo? _titheSettlementField;

    private static Type? _honorsCompType;
    private static FieldInfo? _honorsInstanceField;
    private static FieldInfo? _honorsAvailField;
    private static Type? _honorType;
    private static FieldInfo? _honorDefField;
    private static FieldInfo? _honorPawnField;
    private static FieldInfo? _honorPendingField;
    private static FieldInfo? _honorIdField;
    private static MethodInfo? _honorsAccessorMethod;
    private static FieldInfo? _trackerHonorsField;
    private static FieldInfo? _trackerPendingField;
    private static Type? _honorDefType;

    private static Type? _modernWorkerType;
    private static FieldInfo? _modernTiersDirty;
    private static FieldInfo? _modernCachedCount;
    private static FieldInfo? _modernNextCacheClearFrame;
    private static FieldInfo? _modernWarmedPortraits;
    private static FieldInfo? _modernInvitableCache;
    private static FieldInfo? _modernFavorCache;

    private static Type? _empireUtilityType;
    private static MethodInfo? _notifyTitlesChangedMethod;
    private static MethodInfo? _notifyColonistsChangedMethod;
    private static MethodInfo? _allColonistsWithTitleMethod;
    private static Type? _modernVassalsWorkerType;
    private static FieldInfo? _modernVassalsDirty;
    private static Type? _modernHonorsWorkerType;
    private static FieldInfo? _modernHonorsDirty;

    // --- Global requests ---
    private static IGlobalModRequest<HydrateRequestDto>? _hydrateRequest;
    private static IGlobalModRequest<InviteReqDto>? _inviteRequest;
    private static IGlobalModRequest<PermitOpDto>? _permitOpRequest;
    private static IGlobalModRequest<VassalOpDto>? _vassalOpRequest;
    private static IGlobalModRequest<HonorOpDto>? _honorOpRequest;

    // --- Per-world caches ---
    private static System.WeakReference<RimWorld.Planet.World>? _lastWorld;
    private static bool _active;
    private static bool _suppressForward;
    private static ulong _lastAppliedHash;
    private static ulong _lastAppliedLooksHash;
    private static ulong _lastAppliedPermitsHash;
    private static ulong _lastAppliedVassalsHash;
    private static ulong _lastAppliedHonorsHash;
    private static LooksSnapshotDto? _lastLooks;
    private static PermitsSnapshotDto? _lastPermitsSnap;
    private static bool _hasUnresolvedPermits;
    private static VassalsSnapshotDto? _lastVassalsSnap;
    private static bool _hasUnresolvedVassals;
    private static HonorsSnapshotDto? _lastHonorsSnap;
    private static bool _hasUnresolvedHonors;
    private static bool _hasUnresolvedNobles;

    private static readonly Dictionary<int, Pawn> HostToLocalNoble = new();
    private static readonly ConditionalWeakTable<Pawn, StrongBox<int>> LocalToHostNoble = new();
    private static readonly HashSet<int> HydratedHostIds = new();
    private static readonly HashSet<int> RequestedHydrateHostIds = new();
    private static readonly Dictionary<int, bool> InvitableByHostId = new();
    private static readonly Dictionary<int, NobleDto> SyncedNobleByHostId = new();

    private static readonly Dictionary<int, (int LordId, int Setting)> LastSyncedVassalState = new();
    private static readonly ConditionalWeakTable<object, HonorTextOverride> HonorTextOverrides = new();
    private static readonly Dictionary<int, object> LocalHonorById = new();

    private sealed class HonorTextOverride(string label, string desc)
    {
        public string Label = label;
        public string Desc = desc;
    }

    internal static List<NobleDto> SyncedNobles { get; private set; } = [];
    internal static LooksSnapshotDto? SyncedLooks => _lastLooks;
    internal static bool IsNobleHydrated(int hostId) => HydratedHostIds.Contains(hostId);
    internal static bool TryGetHostNobleId(Pawn? p, out int hostId)
    {
        hostId = 0;
        if (p == null || !LocalToHostNoble.TryGetValue(p, out var box)) return false;
        hostId = box.Value;
        return hostId > 0;
    }

    // Register the imperial court and title channels.
    public void Initialize(IRimSphereCompatHost host)
    {
        _hierarchyType = AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy");
        if (_hierarchyType == null) return;
        _hierarchyInstanceField = _hierarchyType.GetField("Instance", BindingFlags.Public | BindingFlags.Static);
        _holdersField = _hierarchyType.GetField("TitleHolders", BindingFlags.Public | BindingFlags.Instance);
        _initializedField = _hierarchyType.GetField("initialized", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        _genQueueField = _hierarchyType.GetField("generationQueue", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        _wornApparelField = AccessTools.Field(typeof(Pawn_ApparelTracker), "wornApparel");
        _factionPermitsField = AccessTools.Field(typeof(Pawn_RoyaltyTracker), "factionPermits");
        _permitLastUsedTickField = AccessTools.Field(typeof(FactionPermit), "lastUsedTick");
        _infoThingField = AccessTools.Field(typeof(Dialog_InfoCard), "thing");
        _infoPawnField = AccessTools.Field(typeof(Dialog_InfoCard), "pawn");

        _vassalsType = AccessTools.TypeByName("VFEEmpire.WorldComponent_Vassals");
        if (_vassalsType != null)
        {
            _vassalsInstanceField = _vassalsType.GetField("Instance", BindingFlags.Public | BindingFlags.Static);
            _titheInfoField = _vassalsType.GetField("titheInfo", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        }
        _titheInfoType = AccessTools.TypeByName("VFEEmpire.TitheInfo");
        if (_titheInfoType != null)
        {
            _titheTypeField = _titheInfoType.GetField("Type", BindingFlags.Public | BindingFlags.Instance);
            _titheSpeedField = _titheInfoType.GetField("Speed", BindingFlags.Public | BindingFlags.Instance);
            _titheSettingField = _titheInfoType.GetField("Setting", BindingFlags.Public | BindingFlags.Instance);
            _titheDaysField = _titheInfoType.GetField("DaysSinceDelivery", BindingFlags.Public | BindingFlags.Instance);
            _titheLordField = _titheInfoType.GetField("Lord", BindingFlags.Public | BindingFlags.Instance);
            _titheSettlementField = _titheInfoType.GetField("Settlement", BindingFlags.Public | BindingFlags.Instance);
        }

        _honorsCompType = AccessTools.TypeByName("VFEEmpire.GameComponent_Honors");
        if (_honorsCompType != null)
        {
            _honorsInstanceField = _honorsCompType.GetField("Instance", BindingFlags.Public | BindingFlags.Static);
            _honorsAvailField = _honorsCompType.GetField("honors", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        }
        _honorType = AccessTools.TypeByName("VFEEmpire.Honor");
        if (_honorType != null)
        {
            _honorDefField = _honorType.GetField("def", BindingFlags.Public | BindingFlags.Instance);
            _honorPawnField = _honorType.GetField("pawn", BindingFlags.Public | BindingFlags.Instance);
            _honorPendingField = _honorType.GetField("Pending", BindingFlags.Public | BindingFlags.Instance);
            _honorIdField = _honorType.GetField("idNumber", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        }
        _honorDefType = AccessTools.TypeByName("VFEEmpire.HonorDef");
        var honorUtilType = AccessTools.TypeByName("VFEEmpire.HonorUtility");
        if (honorUtilType != null)
        {
            foreach (var m in honorUtilType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name != "Honors") continue;
                var ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(Pawn))
                {
                    _honorsAccessorMethod = m;
                    break;
                }
            }
        }
        var trackerType = AccessTools.TypeByName("VFEEmpire.HonorsTracker");
        if (trackerType != null)
        {
            _trackerHonorsField = trackerType.GetField("honors", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            _trackerPendingField = trackerType.GetField("pendingHonors", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        }

        _empireUtilityType = AccessTools.TypeByName("VFEEmpire.EmpireUtility");
        if (_empireUtilityType != null)
        {
            _notifyTitlesChangedMethod = _empireUtilityType.GetMethod("Notify_TitlesChanged", BindingFlags.Public | BindingFlags.Static, null, [typeof(Pawn)], null);
            _notifyColonistsChangedMethod = _empireUtilityType.GetMethod("Notify_ColonistsChanged", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            _allColonistsWithTitleMethod = _empireUtilityType.GetMethod("AllColonistsWithTitle", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
        }
        _modernVassalsWorkerType = AccessTools.TypeByName("ModernEmpireTab.RoyaltyTabWorker_ModernVassals");
        _modernVassalsDirty = _modernVassalsWorkerType?.GetField("vassalsDirty", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        _modernHonorsWorkerType = AccessTools.TypeByName("ModernEmpireTab.RoyaltyTabWorker_ModernHonors");
        _modernHonorsDirty = _modernHonorsWorkerType?.GetField("honorsDirty", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);

        _modernWorkerType = AccessTools.TypeByName("ModernEmpireTab.RoyaltyTabWorker_ModernHierarchy");
        if (_modernWorkerType != null)
        {
            _modernTiersDirty = _modernWorkerType.GetField("tiersDirty", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            _modernCachedCount = _modernWorkerType.GetField("cachedHolderCount", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            _modernNextCacheClearFrame = _modernWorkerType.GetField("nextCacheClearFrame", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            _modernWarmedPortraits = _modernWorkerType.GetField("warmedPortraits", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            _modernInvitableCache = _modernWorkerType.GetField("invitableCache", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            _modernFavorCache = _modernWorkerType.GetField("favorCache", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        }

        _active = _hierarchyInstanceField != null && _holdersField != null;
        if (!_active) return;

        host.MirrorGlobal<SnapshotDto>("nobles", Read, Apply, version: 3);
        host.MirrorGlobal<LooksSnapshotDto>("looks", ReadLooks, ApplyLooks, version: 1);
        _hydrateRequest = host.OnGlobal<HydrateRequestDto>("hydrate", ExecuteHydrateRequest,
            valid: r => r.Ids is { Count: > 0 and <= 12 }, version: 1);
        _inviteRequest = host.OnGlobal<InviteReqDto>("invite", ExecuteInviteRequest,
            valid: r => r.NobleHostId > 0 && r.ColonistHostId > 0 && r.HonorCost >= 0, version: 1);

        host.MirrorGlobal<PermitsSnapshotDto>("permits", ReadPermits, ApplyPermits, version: 1);
        _permitOpRequest = host.OnGlobal<PermitOpDto>("permit_op", ExecutePermitOp,
            valid: r => r.ColonistId > 0 && r.Op is "Add" or "Refund", version: 1);

        if (_vassalsInstanceField != null && _titheInfoField != null && _titheInfoType != null)
        {
            host.MirrorGlobal<VassalsSnapshotDto>("vassals", ReadVassals, ApplyVassals, version: 1);
            _vassalOpRequest = host.OnGlobal<VassalOpDto>("vassal_op", ExecuteVassalOp,
                valid: r => r.Op is "Set" or "ReleaseAll", version: 1);
        }

        if (_honorsInstanceField != null && _honorsAvailField != null && _honorType != null)
        {
            host.MirrorGlobal<HonorsSnapshotDto>("honors", ReadHonors, ApplyHonors, version: 1);
            _honorOpRequest = host.OnGlobal<HonorOpDto>("honor_op", ExecuteHonorOp,
                valid: r => r.Op is "Add" or "Remove" or "RemoveAll", version: 1);
        }
    }

    private static void ResetCachesIfWorldChanged()
    {
        var cur = Current.Game?.World;
        if (cur == null) return;
        if (_lastWorld == null || !_lastWorld.TryGetTarget(out var prev) || !ReferenceEquals(prev, cur))
        {
            _lastWorld = new System.WeakReference<RimWorld.Planet.World>(cur);
            _lastAppliedHash = 0;
            _lastAppliedLooksHash = 0;
            _lastAppliedPermitsHash = 0;
            _lastAppliedVassalsHash = 0;
            _lastAppliedHonorsHash = 0;
            _lastLooks = null;
            _lastPermitsSnap = null;
            _hasUnresolvedPermits = false;
            _lastVassalsSnap = null;
            _hasUnresolvedVassals = false;
            _lastHonorsSnap = null;
            _hasUnresolvedHonors = false;
            _hasUnresolvedNobles = false;
            HostToLocalNoble.Clear();
            HydratedHostIds.Clear();
            RequestedHydrateHostIds.Clear();
            InvitableByHostId.Clear();
            SyncedNobleByHostId.Clear();
            LastSyncedVassalState.Clear();
            LocalHonorById.Clear();
        }
    }

    private static string EncodeName(Name? name, string fallback)
    {
        if (name is NameTriple nt)
            return $"{nt.First}\t{nt.Nick}\t{nt.Last}";
        if (name is NameSingle ns && !string.IsNullOrEmpty(ns.Name))
            return ns.Name;
        return name?.ToStringShort ?? fallback;
    }

    private static Name DecodeName(string encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded)) return new NameSingle("Noble");
        if (encoded.Contains('\t'))
        {
            var parts = encoded.Split('\t');
            string first = parts.Length > 0 ? parts[0] : "";
            string nick = parts.Length > 1 ? parts[1] : "";
            string last = parts.Length > 2 ? parts[2] : "";
            return new NameTriple(first, nick, last);
        }
        return new NameSingle(encoded);
    }

    private static string GetNameKey(string encoded)
    {
        if (encoded.Contains('\t'))
        {
            var parts = encoded.Split('\t');
            if (parts.Length > 1 && !string.IsNullOrEmpty(parts[1])) return parts[1];
            return parts[0];
        }
        return encoded;
    }

    private static bool ComputeHostInvitable(Pawn p, RoyalTitleDef? title)
    {
        if (title == null || p.Dead || p.Downed || p.Faction.IsPlayerSafe()) return false;
        try
        {
            if (!WorldPawnsUtility.IsWorldPawn(p) || (int)Find.WorldPawns.GetSituation(p) == 9)
                return false;
            var ext = title.GetModExtension<DefModExtension>();
            var canInviteM = AccessTools.Method(AccessTools.TypeByName("VFEEmpire.EmpireTitleUtility"), "CanInvite", [typeof(RoyalTitleDef)]);
            bool canInvite = canInviteM?.Invoke(null, [title]) is bool b ? b : title.seniority > 0;
            if (!canInvite) return false;
            var visitDef = DefDatabase<QuestScriptDef>.GetNamedSilentFail("VFEE_NobleVisit");
            return visitDef == null || visitDef.CanRun(35f, Find.World);
        }
        catch { return false; }
    }

    private static List<(Pawn Pawn, int Seniority, int Favor, string EncodedName, RoyalTitleDef? Title)> CollectSortedCandidates()
    {
        var candidates = new List<(Pawn Pawn, int Seniority, int Favor, string EncodedName, RoyalTitleDef? Title)>();
        object? wc = _hierarchyInstanceField?.GetValue(null);
        if (!_active || wc == null || _holdersField?.GetValue(wc) is not List<Pawn> holders)
            return candidates;

        var empire = Find.FactionManager?.OfEmpire;
        var seen = new HashSet<int>();

        void Consider(Pawn? p)
        {
            if (p == null || !seen.Add(p.thingIDNumber)) return;
            var title = empire != null ? p.royalty?.GetCurrentTitle(empire) : null;
            int favor = empire != null ? p.royalty?.GetFavor(empire) ?? 0 : 0;
            string encName = EncodeName(p.Name, p.LabelShortCap);
            candidates.Add((p, title?.seniority ?? -1, favor, encName, title));
        }

        for (int i = 0; i < holders.Count; i++) Consider(holders[i]);
        if (empire != null && Find.Maps != null)
        {
            foreach (var map in Find.Maps)
            {
                if (!map.IsPlayerHome) continue;
                foreach (var cp in map.mapPawns.FreeColonistsSpawned)
                    if (cp?.royalty?.HasAnyTitleIn(empire) == true) Consider(cp);
            }
        }

        candidates.Sort(static (a, b) =>
        {
            int cmp = b.Seniority.CompareTo(a.Seniority);
            if (cmp != 0) return cmp;
            cmp = b.Favor.CompareTo(a.Favor);
            if (cmp != 0) return cmp;
            return string.Compare(a.EncodedName, b.EncodedName, StringComparison.Ordinal);
        });
        return candidates;
    }

    private static ulong FnvHash(string text)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < text.Length; i++) h = (h ^ text[i]) * 1099511628211UL;
        return h;
    }

    private static SnapshotDto Read()
    {
        var list = new List<NobleDto>();
        var candidates = CollectSortedCandidates();
        int maxCount = Math.Min(candidates.Count, 192);
        for (int i = 0; i < maxCount; i++)
        {
            var c = candidates[i];
            int colonistId = c.Pawn.Faction == Faction.OfPlayer ? c.Pawn.thingIDNumber : 0;
            byte fl = 0;
            if (ComputeHostInvitable(c.Pawn, c.Title)) fl |= 1;
            if (c.Pawn.Downed) fl |= 2;
            if (c.Pawn.Dead) fl |= 4;
            list.Add(new NobleDto(
                c.EncodedName,
                c.Title?.defName ?? string.Empty,
                c.Favor,
                c.Pawn.Faction?.def?.defName ?? string.Empty,
                colonistId,
                c.Pawn.thingIDNumber,
                c.Pawn.kindDef?.defName ?? string.Empty,
                fl));
        }

        int maxBytes = ReplicaColonyExtras.MaxGlobalModBytes - 256;
        while (list.Count > 1 && Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new SnapshotDto(list))) > maxBytes)
        {
            int drop = Math.Max(1, list.Count / 8);
            list.RemoveRange(Math.Max(1, list.Count - drop), Math.Min(list.Count - 1, drop));
        }
        return new SnapshotDto(list);
    }

    private static int PackRgb24(Color c)
    {
        int r = Mathf.Clamp(Mathf.RoundToInt(c.r * 255f), 0, 255);
        int g = Mathf.Clamp(Mathf.RoundToInt(c.g * 255f), 0, 255);
        int b = Mathf.Clamp(Mathf.RoundToInt(c.b * 255f), 0, 255);
        return (r << 16) | (g << 8) | b;
    }

    private static Color UnpackRgb24(int rgb) =>
        new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);

    private static LooksSnapshotDto ReadLooks()
    {
        var table = new List<string>();
        var lookup = new Dictionary<string, int>(StringComparer.Ordinal);
        int Intern(string? s)
        {
            if (string.IsNullOrEmpty(s)) return -1;
            if (lookup.TryGetValue(s, out int idx)) return idx;
            idx = table.Count;
            table.Add(s);
            lookup[s] = idx;
            return idx;
        }

        var looks = new List<NobleLookDto>();
        var candidates = CollectSortedCandidates();
        int maxCount = Math.Min(candidates.Count, 192);
        for (int i = 0; i < maxCount; i++)
        {
            var c = candidates[i];
            var p = c.Pawn;
            if (p.Faction == Faction.OfPlayer) continue;
            int hairRgb = p.story != null ? PackRgb24(p.story.HairColor) : -1;
            int skinRgb = p.story != null ? PackRgb24(p.story.SkinColor) : -1;
            int xenoIdx = ModsConfig.BiotechActive && p.genes?.Xenotype != null ? Intern(p.genes.Xenotype.defName) : -1;
            int[] v =
            [
                (int)p.gender,
                p.ageTracker != null ? p.ageTracker.AgeBiologicalYears : 30,
                Intern(p.story?.bodyType?.defName),
                Intern(p.story?.headType?.defName),
                Intern(p.story?.hairDef?.defName),
                Intern(p.style?.beardDef?.defName),
                xenoIdx,
                Intern(p.kindDef?.defName),
                hairRgb,
                skinRgb
            ];

            var apparelList = new List<int>();
            var worn = p.apparel?.WornApparel;
            if (worn != null)
            {
                for (int j = 0; j < worn.Count; j++)
                {
                    var app = worn[j];
                    if (app?.def == null) continue;
                    var cc = app.TryGetComp<CompColorable>();
                    apparelList.Add(Intern(app.def.defName));
                    apparelList.Add(Intern(app.Stuff?.defName));
                    apparelList.Add(cc is { Active: true } ? PackRgb24(cc.Color) : -1);
                    apparelList.Add(Intern(app.StyleDef?.defName));
                }
            }
            looks.Add(new NobleLookDto(p.thingIDNumber, GetNameKey(c.EncodedName), v, apparelList.ToArray()));
        }

        int maxBytes = ReplicaColonyExtras.MaxGlobalModBytes - 256;
        while (looks.Count > 1 && Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new LooksSnapshotDto(table, looks))) > maxBytes)
        {
            int remove = Math.Max(1, looks.Count / 8);
            looks.RemoveRange(Math.Max(1, looks.Count - remove), Math.Min(looks.Count - 1, remove));
        }
        return new LooksSnapshotDto(table, looks);
    }

    private static void ApplyNobleTitleAndFavor(Pawn pawn, Faction? empire, string titleDefName, int favor)
    {
        if (empire == null || pawn.royalty == null) return;
        if (!string.IsNullOrEmpty(titleDefName) &&
            DefDatabase<RoyalTitleDef>.GetNamedSilentFail(titleDefName) is { } tdef &&
            pawn.royalty.GetCurrentTitle(empire) != tdef)
        {
            pawn.royalty.SetTitle(empire, tdef, grantRewards: false, sendLetter: false);
        }
        if (pawn.royalty.GetFavor(empire) != favor)
            pawn.royalty.SetFavor(empire, favor, notifyOnFavorChanged: false);
    }

    private static void Apply(SnapshotDto snap)
    {
        if (!_active || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        ResetCachesIfWorldChanged();
        SyncedNobles = snap.Nobles ?? [];
        object? wc = _hierarchyInstanceField?.GetValue(null);
        if (wc == null || _holdersField?.GetValue(wc) is not List<Pawn> holders) return;

        _initializedField?.SetValue(wc, true);
        if (_genQueueField?.GetValue(wc) is IList queue) queue.Clear();

        ulong hash = FnvHash(JsonSerializer.Serialize(SyncedNobles));
        if (hash == _lastAppliedHash && holders.Count == SyncedNobles.Count)
        {
            if (_lastLooks != null) ApplyLooksToHolders(holders, _lastLooks, force: false);
            return;
        }

        SyncedNobleByHostId.Clear();
        InvitableByHostId.Clear();
        var empire = Find.FactionManager?.OfEmpire;
        var nextHolders = new List<Pawn>(SyncedNobles.Count);
        bool anyUnresolvedColonist = false;

        foreach (var dto in SyncedNobles)
        {
            if (dto.I > 0)
            {
                SyncedNobleByHostId[dto.I] = dto;
                InvitableByHostId[dto.I] = (dto.Fl & 1) != 0;
            }
            try
            {
                Pawn? pawn = null;
                if (dto.P > 0)
                {
                    if (ReplicaClientManager.TryResolveRemoteThing(dto.P, out var rt) && rt is Pawn cp)
                    {
                        pawn = cp;
                    }
                    else
                    {
                        anyUnresolvedColonist = true;
                        continue;
                    }
                }
                else if (dto.I > 0 && HostToLocalNoble.TryGetValue(dto.I, out var cached) && cached != null && !cached.Destroyed)
                {
                    pawn = cached;
                }
                else
                {
                    var kind = (!string.IsNullOrEmpty(dto.K) ? DefDatabase<PawnKindDef>.GetNamedSilentFail(dto.K) : null)
                        ?? PawnKindDefOf.Colonist;
                    pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                        kind, empire, PawnGenerationContext.NonPlayer,
                        forceGenerateNewPawn: true, canGeneratePawnRelations: false,
                        allowFood: false, allowAddictions: false, forceNoGear: true));
                    if (pawn != null)
                    {
                        ReplicaWorldIsolation.Mark(pawn);
                        pawn.Name = DecodeName(dto.N);
                        if (dto.I > 0)
                        {
                            HostToLocalNoble[dto.I] = pawn;
                            LocalToHostNoble.Remove(pawn);
                            LocalToHostNoble.Add(pawn, new StrongBox<int>(dto.I));
                        }
                    }
                }
                if (pawn == null) continue;
                ApplyNobleTitleAndFavor(pawn, empire, dto.T, dto.F);
                nextHolders.Add(pawn);
            }
            catch { }
        }

        holders.Clear();
        holders.AddRange(nextHolders);
        _hasUnresolvedNobles = anyUnresolvedColonist;
        _lastAppliedHash = anyUnresolvedColonist ? 0UL : hash;
        _lastAppliedLooksHash = 0;
        if (_lastLooks != null)
            ApplyLooksToHolders(holders, _lastLooks, force: true);
        InvalidateModernEmpireTab(clearWarmed: false);

        if (IsRoyaltyTabOpen())
            RequestTopNoblesHydrate(12);
    }

    private static void ApplyLooks(LooksSnapshotDto snap)
    {
        if (!_active || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        ResetCachesIfWorldChanged();
        _lastLooks = snap;
        object? wc = _hierarchyInstanceField?.GetValue(null);
        if (wc == null || _holdersField?.GetValue(wc) is not List<Pawn> holders || holders.Count == 0)
            return;
        ApplyLooksToHolders(holders, snap, force: false);
    }

    private static string? GetStr(List<string>? table, int idx) =>
        table != null && idx >= 0 && idx < table.Count ? table[idx] : null;

    private static void ApplyLooksToHolders(List<Pawn> holders, LooksSnapshotDto snap, bool force)
    {
        if (snap.L == null || snap.L.Count == 0) return;
        ulong hash = FnvHash(JsonSerializer.Serialize(snap));
        if (!force && hash == _lastAppliedLooksHash) return;

        var byHostId = new Dictionary<int, NobleLookDto>();
        var byName = new Dictionary<string, Queue<NobleLookDto>>(StringComparer.Ordinal);
        foreach (var dto in snap.L)
        {
            if (dto.I > 0) byHostId[dto.I] = dto;
            if (!string.IsNullOrEmpty(dto.N))
            {
                if (!byName.TryGetValue(dto.N, out var q)) byName[dto.N] = q = new();
                q.Enqueue(dto);
            }
        }

        bool anyChanged = false;
        for (int i = 0; i < holders.Count; i++)
        {
            var pawn = holders[i];
            if (pawn == null || pawn.Faction == Faction.OfPlayer) continue;
            // Already hydrated with full Scribe data — never downgrade or overwrite.
            if (TryGetHostNobleId(pawn, out int hostId) && HydratedHostIds.Contains(hostId)) continue;

            NobleLookDto? look = null;
            if (hostId > 0) byHostId.TryGetValue(hostId, out look);
            if (look == null)
            {
                string shortKey = pawn.Name is NameSingle ns ? ns.Name : (pawn.Name?.ToStringShort ?? pawn.LabelShortCap);
                if (byName.TryGetValue(shortKey, out var q) && q.Count > 0) look = q.Dequeue();
            }
            if (look == null) continue;

            if (ApplySingleLook(pawn, snap.S, look))
            {
                anyChanged = true;
                try
                {
                    pawn.Drawer?.renderer?.SetAllGraphicsDirty();
                    PortraitsCache.SetDirty(pawn);
                }
                catch { }
            }
        }

        _lastAppliedLooksHash = hash;
        if (anyChanged)
        {
            try { PortraitsCache.Clear(); } catch { }
            InvalidateModernEmpireTab(clearWarmed: false);
        }
    }

    private static bool ApplySingleLook(Pawn pawn, List<string>? table, NobleLookDto look)
    {
        bool changed = false;
        var v = look.V;
        if (v != null && v.Length >= 10)
        {
            var gender = (Gender)v[0];
            if (Enum.IsDefined(typeof(Gender), gender) && pawn.gender != gender)
            {
                pawn.gender = gender;
                changed = true;
            }
            int ageYears = v[1];
            if (ageYears > 0 && pawn.ageTracker != null && Math.Abs(pawn.ageTracker.AgeBiologicalYears - ageYears) > 1)
            {
                try { pawn.ageTracker.AgeBiologicalTicks = (long)ageYears * GenDate.TicksPerYear; changed = true; }
                catch { }
            }
            if (pawn.story != null)
            {
                if (GetStr(table, v[2]) is { } bodyName && DefDatabase<BodyTypeDef>.GetNamedSilentFail(bodyName) is { } bodyDef && pawn.story.bodyType != bodyDef)
                { pawn.story.bodyType = bodyDef; changed = true; }
                if (GetStr(table, v[3]) is { } headName && DefDatabase<HeadTypeDef>.GetNamedSilentFail(headName) is { } headDef && pawn.story.headType != headDef)
                { pawn.story.headType = headDef; changed = true; }
                if (GetStr(table, v[4]) is { } hairName && DefDatabase<HairDef>.GetNamedSilentFail(hairName) is { } hairDef && pawn.story.hairDef != hairDef)
                { pawn.story.hairDef = hairDef; changed = true; }
                if (v[8] >= 0 && PackRgb24(pawn.story.HairColor) != v[8])
                { pawn.story.HairColor = UnpackRgb24(v[8]); changed = true; }
                if (v[9] >= 0 && (!pawn.story.skinColorOverride.HasValue || PackRgb24(pawn.story.skinColorOverride.Value) != v[9]))
                { pawn.story.skinColorOverride = UnpackRgb24(v[9]); changed = true; }
            }
            if (pawn.style != null && GetStr(table, v[5]) is { } beardName && DefDatabase<BeardDef>.GetNamedSilentFail(beardName) is { } beardDef && pawn.style.beardDef != beardDef)
            { pawn.style.beardDef = beardDef; changed = true; }
            if (ModsConfig.BiotechActive && pawn.genes != null && GetStr(table, v[6]) is { } xenoName && DefDatabase<XenotypeDef>.GetNamedSilentFail(xenoName) is { } xenoDef && pawn.genes.Xenotype != xenoDef)
            {
                try { pawn.genes.SetXenotype(xenoDef); changed = true; }
                catch { }
            }
        }
        if (pawn.apparel != null && look.A != null && ApplyApparel(pawn, table, look.A))
            changed = true;
        return changed;
    }

    private static bool ApplyApparel(Pawn pawn, List<string>? table, int[] flat)
    {
        var worn = pawn.apparel.WornApparel;
        int targetCount = flat.Length / 4;
        if (worn.Count == targetCount)
        {
            bool same = true;
            for (int i = 0; i < targetCount; i++)
            {
                int o = i * 4;
                var cur = worn[i];
                int curColor = cur.TryGetComp<CompColorable>() is { Active: true } cc ? PackRgb24(cc.Color) : -1;
                if (cur.def?.defName != GetStr(table, flat[o]) || cur.Stuff?.defName != GetStr(table, flat[o + 1]) ||
                    curColor != flat[o + 2] || cur.StyleDef?.defName != GetStr(table, flat[o + 3]))
                { same = false; break; }
            }
            if (same) return false;
        }
        var wornOwner = _wornApparelField?.GetValue(pawn.apparel) as ThingOwner<Apparel>
            ?? _wornApparelField?.GetValue(pawn.apparel) as ThingOwner;
        foreach (var oldItem in worn.ToList())
        {
            try { wornOwner?.Remove(oldItem); oldItem.Destroy(DestroyMode.Vanish); }
            catch { }
        }
        for (int i = 0; i < targetCount; i++)
        {
            int o = i * 4;
            string? defName = GetStr(table, flat[o]);
            if (string.IsNullOrEmpty(defName)) continue;
            var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            if (def == null || !def.IsApparel) continue;
            ThingDef? stuff = GetStr(table, flat[o + 1]) is { } sn ? DefDatabase<ThingDef>.GetNamedSilentFail(sn) : null;
            if (def.MadeFromStuff && stuff == null) stuff = GenStuff.DefaultStuffFor(def);
            try
            {
                if (ThingMaker.MakeThing(def, stuff) is not Apparel app) continue;
                if (flat[o + 2] >= 0) app.TryGetComp<CompColorable>()?.SetColor(UnpackRgb24(flat[o + 2]));
                if (GetStr(table, flat[o + 3]) is { } stn && DefDatabase<ThingStyleDef>.GetNamedSilentFail(stn) is { } stDef)
                { try { app.StyleDef = stDef; } catch { } }
                bool equipped = false;
                try
                {
                    if (pawn.apparel.CanWearWithoutDroppingAnything(def))
                    {
                        pawn.apparel.Wear(app, dropReplacedApparel: false, locked: false);
                        equipped = pawn.apparel.WornApparel.Contains(app);
                    }
                }
                catch { }
                if (!equipped && wornOwner != null) wornOwner.TryAdd(app, canMergeWithExistingStacks: false);
            }
            catch { }
        }
        return true;
    }

    // --- On-demand full Scribe hydration for [i] InfoCard & top-tier portraits ---
    internal static void RequestTopNoblesHydrate(int maxCount)
    {
        if (!_active || _hydrateRequest == null || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        var ids = new List<int>();
        for (int i = 0; i < SyncedNobles.Count && ids.Count < Math.Min(maxCount, 12); i++)
        {
            var n = SyncedNobles[i];
            if (n.P > 0 || n.I <= 0) continue;
            if (HydratedHostIds.Contains(n.I) || !RequestedHydrateHostIds.Add(n.I)) continue;
            ids.Add(n.I);
        }
        if (ids.Count > 0)
            _hydrateRequest.TryRequest(new HydrateRequestDto(ids));
    }

    internal static void RequestNobleHydrate(int hostId, bool force = false)
    {
        if (!_active || _hydrateRequest == null || hostId <= 0 || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        if (HydratedHostIds.Contains(hostId)) return;
        if (!force && !RequestedHydrateHostIds.Add(hostId)) return;
        RequestedHydrateHostIds.Add(hostId);
        _hydrateRequest.TryRequest(new HydrateRequestDto([hostId]));
    }

    private static bool ExecuteHydrateRequest(HydrateRequestDto req)
    {
        if (!_active || ReplicaClientManager.ShouldIsolatePureCoopReplica || req.Ids == null || req.Ids.Count == 0)
            return false;
        object? wc = _hierarchyInstanceField?.GetValue(null);
        if (wc == null || _holdersField?.GetValue(wc) is not List<Pawn> holders) return false;
        var hostMap = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome) ?? Find.CurrentMap;
        int queued = 0;
        for (int i = 0; i < Math.Min(req.Ids.Count, 12); i++)
        {
            int targetId = req.Ids[i];
            var noble = holders.FirstOrDefault(p => p != null && p.thingIDNumber == targetId);
            if (noble == null || noble.Faction == Faction.OfPlayer) continue;
            if (ReplicaHostSampler.QueueWorldPawnHydrate(hostMap, noble)) queued++;
        }
        return queued > 0;
    }

    // Resolve noble details against the current character.
    internal static void ReceiveHydratedNoble(int hostId, byte[] blob)
    {
        if (!_active || !ReplicaClientManager.ShouldIsolatePureCoopReplica || hostId <= 0 || blob.Length == 0) return;
        ResetCachesIfWorldChanged();
        try
        {
            var empire = Find.FactionManager?.OfEmpire;
            var unpacked = ScribeTransferPacker.UnpackReplicaPawns(blob, empire!);
            if (unpacked.Count != 1 || unpacked[0] is not { } exact) return;

            ReplicaWorldIsolation.Mark(exact);
            if (ModsConfig.IdeologyActive && exact.ideo != null && exact.ideo.Ideo == null &&
                empire?.ideos?.PrimaryIdeo is { } empIdeo)
            {
                try { exact.ideo.SetIdeo(empIdeo); } catch { }
            }
            if (SyncedNobleByHostId.TryGetValue(hostId, out var dto))
            {
                ApplyNobleTitleAndFavor(exact, empire, dto.T, dto.F);
            }

            HostToLocalNoble.TryGetValue(hostId, out var oldPawn);
            HostToLocalNoble[hostId] = exact;
            LocalToHostNoble.Remove(exact);
            LocalToHostNoble.Add(exact, new StrongBox<int>(hostId));
            HydratedHostIds.Add(hostId);

            if (_hierarchyInstanceField?.GetValue(null) is { } wc && _holdersField?.GetValue(wc) is List<Pawn> holders)
            {
                int idx = oldPawn != null ? holders.IndexOf(oldPawn) : -1;
                if (idx >= 0) holders[idx] = exact;
                else if (holders.All(p => !TryGetHostNobleId(p, out var hid) || hid != hostId))
                    holders.Add(exact);
            }

            // Hot-swap any open Dialog_InfoCard displaying the placeholder noble!
            if (Find.WindowStack != null)
            {
                foreach (var win in Find.WindowStack.Windows)
                {
                    if (win is not Dialog_InfoCard card) continue;
                    bool swapped = false;
                    if (oldPawn != null && ReferenceEquals(_infoThingField?.GetValue(card), oldPawn))
                    {
                        _infoThingField!.SetValue(card, exact);
                        swapped = true;
                    }
                    if (oldPawn != null && ReferenceEquals(_infoPawnField?.GetValue(card), oldPawn))
                    {
                        _infoPawnField!.SetValue(card, exact);
                        swapped = true;
                    }
                    if (swapped)
                    {
                        try { StatsReportUtility.Reset(); } catch { }
                    }
                }
            }

            try
            {
                exact.Drawer?.renderer?.SetAllGraphicsDirty();
                PortraitsCache.SetDirty(exact);
                PortraitsCache.Clear();
            }
            catch { }

            if (oldPawn != null && !ReferenceEquals(oldPawn, exact) && !oldPawn.Destroyed)
            {
                try { oldPawn.Destroy(DestroyMode.Vanish); } catch { }
            }
            InvalidateModernEmpireTab(clearWarmed: true);
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("COMPAT", $"水合贵族 #{hostId} 完整 Scribe 数据失败：{ex.Message}");
        }
    }

    private static bool ExecuteInviteRequest(InviteReqDto req)
    {
        if (!_active || ReplicaClientManager.ShouldIsolatePureCoopReplica) return false;
        var empire = Find.FactionManager?.OfEmpire;
        if (empire == null) return false;
        if (_hierarchyInstanceField?.GetValue(null) is not { } wc || _holdersField?.GetValue(wc) is not List<Pawn> holders)
            return false;
        var noble = holders.FirstOrDefault(p => p != null && p.thingIDNumber == req.NobleHostId);
        var colonist = Find.Maps?.SelectMany(m => m.mapPawns.FreeColonistsSpawned)
            .FirstOrDefault(p => p != null && p.thingIDNumber == req.ColonistHostId);
        if (noble == null || colonist?.royalty == null) return false;
        var visitDef = DefDatabase<QuestScriptDef>.GetNamedSilentFail("VFEE_NobleVisit");
        if (visitDef == null) return false;
        if (!colonist.royalty.TryRemoveFavor(empire, req.HonorCost)) return false;
        var slate = new Slate();
        slate.Set("noble", noble);
        slate.Set("honorCost", req.HonorCost);
        var quest = QuestUtility.GenerateQuestAndMakeAvailable(visitDef, slate);
        QuestUtility.SendLetterQuestAvailable(quest);
        return true;
    }

    // --- 2. Permits sync & write-back ---
    private static PermitsSnapshotDto ReadPermits()
    {
        var rows = new List<ColonistPermitDto>();
        var empire = Find.FactionManager?.OfEmpire;
        if (empire == null || Find.Maps == null) return new PermitsSnapshotDto(rows);
        foreach (var map in Find.Maps)
        {
            if (!map.IsPlayerHome) continue;
            foreach (var p in map.mapPawns.FreeColonistsSpawned)
            {
                if (p?.royalty == null) continue;
                var title = p.royalty.GetCurrentTitle(empire);
                var permits = p.royalty.AllFactionPermits
                    .Where(fp => fp.Faction == empire && fp.Permit != null)
                    .Select(fp => new PermitEntryDto(fp.Permit.defName, fp.Title?.defName ?? "", fp.LastUsedTick))
                    .ToList();
                if (title == null && permits.Count == 0 && p.royalty.GetFavor(empire) == 0) continue;
                rows.Add(new ColonistPermitDto(p.thingIDNumber, title?.defName ?? "", p.royalty.GetFavor(empire), permits));
            }
        }
        return new PermitsSnapshotDto(rows);
    }

    private static void ApplyPermits(PermitsSnapshotDto snap)
    {
        if (!_active || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        _lastPermitsSnap = snap;
        var empire = Find.FactionManager?.OfEmpire;
        if (empire == null || snap.Rows == null)
        {
            _hasUnresolvedPermits = snap.Rows is { Count: > 0 };
            return;
        }
        ulong hash = FnvHash(JsonSerializer.Serialize(snap));
        if (!_hasUnresolvedPermits && hash == _lastAppliedPermitsHash) return;
        _suppressForward = true;
        bool anyUnresolved = false;
        bool anyApplied = false;
        try
        {
            foreach (var row in snap.Rows)
            {
                if (!ReplicaClientManager.TryResolveRemoteThing(row.C, out var t) || t is not Pawn p || p.royalty == null)
                {
                    anyUnresolved = true;
                    continue;
                }
                ApplyNobleTitleAndFavor(p, empire, row.T, row.F);
                if (_factionPermitsField?.GetValue(p.royalty) is List<FactionPermit> list)
                {
                    list.RemoveAll(fp => fp.Faction == empire);
                    foreach (var pe in row.P)
                    {
                        var pDef = DefDatabase<RoyalTitlePermitDef>.GetNamedSilentFail(pe.P);
                        if (pDef == null) continue;
                        var tDef = !string.IsNullOrEmpty(pe.T) ? DefDatabase<RoyalTitleDef>.GetNamedSilentFail(pe.T) : p.royalty.GetCurrentTitle(empire);
                        var fp = new FactionPermit(empire, tDef, pDef);
                        _permitLastUsedTickField?.SetValue(fp, pe.L);
                        list.Add(fp);
                    }
                }
                try { _notifyTitlesChangedMethod?.Invoke(null, [p]); } catch { }
                anyApplied = true;
            }
            _hasUnresolvedPermits = anyUnresolved;
            _lastAppliedPermitsHash = anyUnresolved ? 0UL : hash;
            if (anyApplied)
            {
                try { _notifyColonistsChangedMethod?.Invoke(null, null); } catch { }
                InvalidateModernEmpireTab(clearWarmed: false);
            }
        }
        finally { _suppressForward = false; }
    }

    private static bool ExecutePermitOp(PermitOpDto op)
    {
        if (!_active || ReplicaClientManager.ShouldIsolatePureCoopReplica) return false;
        var empire = Find.FactionManager?.OfEmpire;
        var colonist = Find.Maps?.SelectMany(m => m.mapPawns.FreeColonistsSpawned)
            .FirstOrDefault(p => p != null && p.thingIDNumber == op.ColonistId);
        if (empire == null || colonist?.royalty == null) return false;
        if (op.Op == "Add")
        {
            var pDef = DefDatabase<RoyalTitlePermitDef>.GetNamedSilentFail(op.PermitDef);
            if (pDef == null || !pDef.AvailableForPawn(colonist, empire) || colonist.royalty.HasPermit(pDef, empire)) return false;
            colonist.royalty.AddPermit(pDef, empire);
            return true;
        }
        if (op.Op == "Refund")
        {
            int cost = Math.Max(0, op.FavorCost);
            if (colonist.royalty.GetFavor(empire) < cost) return false;
            colonist.royalty.RefundPermits(cost, empire);
            return true;
        }
        return false;
    }

    // --- 3. Vassals sync & write-back ---
    private static VassalsSnapshotDto ReadVassals()
    {
        var rows = new List<VassalDto>();
        object? wc = _vassalsInstanceField?.GetValue(null);
        if (wc == null || _titheInfoField?.GetValue(wc) is not IDictionary dict) return new VassalsSnapshotDto(rows);
        // Ensure all empire settlements have entries generated on host.
        if (Find.World?.worldObjects?.Settlements != null && Find.FactionManager?.OfEmpire is { } empire)
        {
            var getM = _vassalsType?.GetMethod("GetTitheInfo", BindingFlags.Public | BindingFlags.Instance);
            foreach (var stl in Find.World.worldObjects.Settlements)
                if (stl != null && stl.Faction == empire) getM?.Invoke(wc, [stl]);
        }
        foreach (DictionaryEntry de in dict)
        {
            if (de.Key is not Settlement stl || de.Value == null || !stl.Tile.Valid) continue;
            var typeDef = _titheTypeField?.GetValue(de.Value) as Def;
            int speed = _titheSpeedField?.GetValue(de.Value) is Enum spE ? Convert.ToInt32(spE) : 0;
            int setting = _titheSettingField?.GetValue(de.Value) is Enum stE ? Convert.ToInt32(stE) : 0;
            int days = _titheDaysField?.GetValue(de.Value) is int d ? d : 0;
            var lord = _titheLordField?.GetValue(de.Value) as Pawn;
            int lordId = lord != null && lord.Faction == Faction.OfPlayer ? lord.thingIDNumber : 0;
            rows.Add(new VassalDto(stl.Tile.tileId, stl.Tile.Layer?.LayerID ?? 0, typeDef?.defName ?? "", speed, setting, days, lordId));
        }
        rows.Sort(static (a, b) => a.Layer != b.Layer ? a.Layer.CompareTo(b.Layer) : a.Tile.CompareTo(b.Tile));
        return new VassalsSnapshotDto(rows);
    }

    // Apply the vassal records for this court.
    private static void ApplyVassals(VassalsSnapshotDto snap)
    {
        if (!_active || !ReplicaClientManager.ShouldIsolatePureCoopReplica || snap.Rows == null) return;
        _lastVassalsSnap = snap;
        object? wc = _vassalsInstanceField?.GetValue(null);
        if (wc == null || _titheInfoField?.GetValue(wc) is not IDictionary dict || _titheInfoType == null)
        {
            _hasUnresolvedVassals = snap.Rows.Count > 0;
            return;
        }
        ulong hash = FnvHash(JsonSerializer.Serialize(snap));
        if (!_hasUnresolvedVassals && hash == _lastAppliedVassalsHash && dict.Count >= snap.Rows.Count) return;

        var stlsByTile = Find.World?.worldObjects?.Settlements?
            .Where(s => s != null && s.Tile.Valid)
            .ToDictionary(s => (s.Tile.tileId, s.Tile.Layer?.LayerID ?? 0)) ?? new();
        var titheDefType = _titheTypeField?.FieldType;
        var speedEnumType = _titheSpeedField?.FieldType;
        var settingEnumType = _titheSettingField?.FieldType;

        bool anyUnresolved = false;
        LastSyncedVassalState.Clear();
        dict.Clear();
        foreach (var row in snap.Rows)
        {
            if (!stlsByTile.TryGetValue((row.Tile, row.Layer), out var stl))
            {
                anyUnresolved = true;
                continue;
            }
            try
            {
                var info = Activator.CreateInstance(_titheInfoType);
                if (info == null) continue;
                _titheSettlementField?.SetValue(info, stl);
                if (titheDefType != null && !string.IsNullOrEmpty(row.Type))
                    _titheTypeField?.SetValue(info, GenDefDatabase.GetDefSilentFail(titheDefType, row.Type, false));
                if (speedEnumType != null) _titheSpeedField?.SetValue(info, Enum.ToObject(speedEnumType, row.Speed));
                if (settingEnumType != null) _titheSettingField?.SetValue(info, Enum.ToObject(settingEnumType, row.Setting));
                _titheDaysField?.SetValue(info, row.Days);
                Pawn? lord = null;
                if (row.LordId > 0)
                {
                    if (ReplicaClientManager.TryResolveRemoteThing(row.LordId, out var lt) && lt is Pawn lp)
                        lord = lp;
                    else
                        anyUnresolved = true;
                }
                _titheLordField?.SetValue(info, lord);
                dict[stl] = info;
                int actualLordId = lord != null ? row.LordId : 0;
                LastSyncedVassalState[row.Tile] = (actualLordId, row.Setting);
            }
            catch { }
        }
        _hasUnresolvedVassals = anyUnresolved;
        _lastAppliedVassalsHash = anyUnresolved ? 0UL : hash;
        InvalidateModernEmpireTab(clearWarmed: false);
    }

    internal static void PollReplicaVassalEdits()
    {
        if (!_active || _vassalOpRequest == null || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        object? wc = _vassalsInstanceField?.GetValue(null);
        if (wc == null || _titheInfoField?.GetValue(wc) is not IDictionary dict) return;
        foreach (DictionaryEntry de in dict)
        {
            if (de.Key is not Settlement stl || de.Value == null || !stl.Tile.Valid) continue;
            if (!LastSyncedVassalState.TryGetValue(stl.Tile.tileId, out var prev)) continue;
            var curLord = _titheLordField?.GetValue(de.Value) as Pawn;
            int curLordId = curLord != null && ReplicaClientManager.TryGetRemoteId(curLord, out var rid) ? rid : 0;
            int curSetting = _titheSettingField?.GetValue(de.Value) is Enum stE ? Convert.ToInt32(stE) : 0;
            if (curLordId != prev.LordId || curSetting != prev.Setting)
            {
                _vassalOpRequest.TryRequest(new VassalOpDto("Set", stl.Tile.tileId, stl.Tile.Layer?.LayerID ?? 0, curLordId, curSetting));
                // Optimistically track to avoid spamming requests every frame until Host echoes back.
                LastSyncedVassalState[stl.Tile.tileId] = (curLordId, curSetting);
            }
        }
    }

    private static bool ExecuteVassalOp(VassalOpDto op)
    {
        if (!_active || ReplicaClientManager.ShouldIsolatePureCoopReplica) return false;
        object? wc = _vassalsInstanceField?.GetValue(null);
        if (wc == null || _titheInfoField?.GetValue(wc) is not IDictionary dict) return false;
        if (op.Op == "ReleaseAll")
        {
            var col = Find.Maps?.SelectMany(m => m.mapPawns.FreeColonistsSpawned)
                .FirstOrDefault(p => p != null && p.thingIDNumber == op.LordId);
            if (col == null) return false;
            _vassalsType?.GetMethod("ReleaseAllVassalsOf", BindingFlags.Public | BindingFlags.Instance)?.Invoke(wc, [col]);
            return true;
        }
        var stl = Find.World?.worldObjects?.Settlements?.FirstOrDefault(s => s != null && s.Tile.tileId == op.Tile && (s.Tile.Layer?.LayerID ?? 0) == op.Layer);
        if (stl == null) return false;
        var info = _vassalsType?.GetMethod("GetTitheInfo", BindingFlags.Public | BindingFlags.Instance)?.Invoke(wc, [stl]);
        if (info == null) return false;
        var lord = op.LordId > 0
            ? Find.Maps?.SelectMany(m => m.mapPawns.FreeColonistsSpawned).FirstOrDefault(p => p != null && p.thingIDNumber == op.LordId)
            : null;
        _titheLordField?.SetValue(info, lord);
        if (_titheSettingField?.FieldType is { } stType)
            _titheSettingField.SetValue(info, Enum.ToObject(stType, op.Setting));
        return true;
    }

    // --- 4. Honors sync & write-back ---
    private static string SafeReadTagged(object obj, string propName)
    {
        try
        {
            object? val = obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj);
            return val is TaggedString ts ? ts.Resolve() : (val?.ToString() ?? string.Empty);
        }
        catch { return string.Empty; }
    }

    private static HonorsSnapshotDto ReadHonors()
    {
        var rows = new List<HonorEntryDto>();
        void Append(object? h, int ownerId, bool pending)
        {
            if (h == null || rows.Count >= 96) return;
            var def = _honorDefField?.GetValue(h) as Def;
            int id = _honorIdField?.GetValue(h) is int hid ? hid : 0;
            rows.Add(new HonorEntryDto(id, def?.defName ?? "", SafeReadTagged(h, "Label"), SafeReadTagged(h, "Description"), pending, ownerId));
        }

        if (_honorsInstanceField?.GetValue(null) is { } comp && _honorsAvailField?.GetValue(comp) is IEnumerable avail)
            foreach (var h in avail) Append(h, 0, false);

        if (_honorsAccessorMethod != null && Find.Maps != null)
        {
            foreach (var map in Find.Maps)
            {
                if (!map.IsPlayerHome) continue;
                foreach (var p in map.mapPawns.FreeColonistsSpawned)
                {
                    object? tr = null;
                    try { tr = _honorsAccessorMethod.Invoke(null, [p]); } catch { }
                    if (tr == null) continue;
                    if (_trackerHonorsField?.GetValue(tr) is IEnumerable active)
                        foreach (var h in active) Append(h, p.thingIDNumber, false);
                    if (_trackerPendingField?.GetValue(tr) is IEnumerable pend)
                        foreach (var h in pend) Append(h, p.thingIDNumber, true);
                }
            }
        }
        return new HonorsSnapshotDto(rows);
    }

    // Restore the honor records for the selected pawn.
    private static void ApplyHonors(HonorsSnapshotDto snap)
    {
        if (!_active || !ReplicaClientManager.ShouldIsolatePureCoopReplica || snap.Rows == null) return;
        _lastHonorsSnap = snap;
        object? comp = _honorsInstanceField?.GetValue(null);
        if (comp == null || _honorsAvailField?.GetValue(comp) is not IList avail || _honorType == null)
        {
            _hasUnresolvedHonors = snap.Rows.Count > 0;
            return;
        }
        ulong hash = FnvHash(JsonSerializer.Serialize(snap));
        if (!_hasUnresolvedHonors && hash == _lastAppliedHonorsHash) return;

        avail.Clear();
        LocalHonorById.Clear();
        var byOwnerActive = new Dictionary<int, List<object>>();
        var byOwnerPending = new Dictionary<int, List<object>>();

        foreach (var e in snap.Rows)
        {
            try
            {
                var h = Activator.CreateInstance(_honorType);
                if (h == null) continue;
                if (_honorDefType != null && !string.IsNullOrEmpty(e.Def))
                    _honorDefField?.SetValue(h, GenDefDatabase.GetDefSilentFail(_honorDefType, e.Def, false));
                _honorIdField?.SetValue(h, e.Id);
                _honorPendingField?.SetValue(h, e.Pending);
                HonorTextOverrides.AddOrUpdate(h, new HonorTextOverride(e.Label, e.Desc));
                LocalHonorById[e.Id] = h;

                if (e.OwnerId <= 0)
                {
                    avail.Add(h);
                }
                else
                {
                    if (ReplicaClientManager.TryResolveRemoteThing(e.OwnerId, out var rt) && rt is Pawn rp)
                        _honorPawnField?.SetValue(h, rp);
                    var dict = e.Pending ? byOwnerPending : byOwnerActive;
                    if (!dict.TryGetValue(e.OwnerId, out var list)) dict[e.OwnerId] = list = [];
                    list.Add(h);
                }
            }
            catch { }
        }

        var expectedOwnerIds = new HashSet<int>(byOwnerActive.Keys);
        expectedOwnerIds.UnionWith(byOwnerPending.Keys);
        int resolvedOwners = 0;

        if (_honorsAccessorMethod != null && Find.CurrentMap is { } map)
        {
            foreach (var p in map.mapPawns.FreeColonistsSpawned)
            {
                if (!ReplicaClientManager.TryGetRemoteId(p, out int rid)) continue;
                object? tr = null;
                try { tr = _honorsAccessorMethod.Invoke(null, [p]); } catch { }
                if (tr == null) continue;
                bool matched = false;
                if (_trackerHonorsField?.GetValue(tr) is IList actList)
                {
                    actList.Clear();
                    if (byOwnerActive.TryGetValue(rid, out var al))
                    {
                        foreach (var item in al) actList.Add(item);
                        matched = true;
                    }
                }
                if (_trackerPendingField?.GetValue(tr) is IList pendList)
                {
                    pendList.Clear();
                    if (byOwnerPending.TryGetValue(rid, out var pl))
                    {
                        foreach (var item in pl) pendList.Add(item);
                        matched = true;
                    }
                }
                if (matched && expectedOwnerIds.Contains(rid)) resolvedOwners++;
            }
        }
        bool anyUnresolved = expectedOwnerIds.Count > 0 && resolvedOwners < expectedOwnerIds.Count;
        _hasUnresolvedHonors = anyUnresolved;
        _lastAppliedHonorsHash = anyUnresolved ? 0UL : hash;
        InvalidateModernEmpireTab(clearWarmed: false);
    }

    internal static void RetryPendingColonistLinks()
    {
        if (!_active || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        if (!_hasUnresolvedPermits && !_hasUnresolvedVassals && !_hasUnresolvedHonors && !_hasUnresolvedNobles) return;
        if (Find.CurrentMap is not { } map || map.mapPawns.FreeColonistsSpawnedCount == 0) return;

        if (_hasUnresolvedPermits && _lastPermitsSnap != null)
            ApplyPermits(_lastPermitsSnap);
        if (_hasUnresolvedVassals && _lastVassalsSnap != null)
            ApplyVassals(_lastVassalsSnap);
        if (_hasUnresolvedHonors && _lastHonorsSnap != null)
            ApplyHonors(_lastHonorsSnap);
        if (_hasUnresolvedNobles && SyncedNobles.Count > 0)
            Apply(new SnapshotDto(SyncedNobles));
    }

    private static bool ExecuteHonorOp(HonorOpDto op)
    {
        if (!_active || ReplicaClientManager.ShouldIsolatePureCoopReplica) return false;
        var col = Find.Maps?.SelectMany(m => m.mapPawns.FreeColonistsSpawned)
            .FirstOrDefault(p => p != null && p.thingIDNumber == op.ColonistId);
        if (col == null) return false;
        object? tr = null;
        try { tr = _honorsAccessorMethod?.Invoke(null, [col]); } catch { }
        if (tr == null) return false;
        object? comp = _honorsInstanceField?.GetValue(null);
        if (op.Op == "RemoveAll")
        {
            if (comp != null)
            {
                var moved = new List<object>();
                if (_trackerHonorsField?.GetValue(tr) is IEnumerable actAll)
                    foreach (var h in actAll) if (h != null) moved.Add(h);
                if (_trackerPendingField?.GetValue(tr) is IEnumerable pendAll)
                    foreach (var h in pendAll) if (h != null) moved.Add(h);
                tr.GetType().GetMethod("RemoveAllHonors", BindingFlags.Public | BindingFlags.Instance)?.Invoke(tr, null);
                var addToComp = _honorsCompType?.GetMethod("AddHonor", BindingFlags.Public | BindingFlags.Instance);
                foreach (var h in moved) addToComp?.Invoke(comp, [h]);
            }
            return true;
        }
        object? targetHonor = null;
        if (comp != null && _honorsAvailField?.GetValue(comp) is IEnumerable avail)
            foreach (var h in avail)
                if (_honorIdField?.GetValue(h) is int id && id == op.HonorId) { targetHonor = h; break; }
        if (targetHonor == null)
        {
            if (_trackerHonorsField?.GetValue(tr) is IEnumerable act)
                foreach (var h in act)
                    if (_honorIdField?.GetValue(h) is int id && id == op.HonorId) { targetHonor = h; break; }
            if (targetHonor == null && _trackerPendingField?.GetValue(tr) is IEnumerable pend)
                foreach (var h in pend)
                    if (_honorIdField?.GetValue(h) is int id && id == op.HonorId) { targetHonor = h; break; }
        }
        if (targetHonor == null) return false;
        if (op.Op == "Add")
        {
            tr.GetType().GetMethod("AddHonor", BindingFlags.Public | BindingFlags.Instance)?.Invoke(tr, [targetHonor]);
            _honorsCompType?.GetMethod("RemoveHonor", BindingFlags.Public | BindingFlags.Instance)?.Invoke(comp, [targetHonor]);
        }
        else if (op.Op == "Remove")
        {
            tr.GetType().GetMethod("RemoveHonor", BindingFlags.Public | BindingFlags.Instance)?.Invoke(tr, [targetHonor]);
            _honorsCompType?.GetMethod("AddHonor", BindingFlags.Public | BindingFlags.Instance)?.Invoke(comp, [targetHonor]);
        }
        return true;
    }

    internal static bool RequestPermitOp(string op, int colonistHostId, string permitDef = "", int favorCost = 0) =>
        _active && _permitOpRequest != null && _permitOpRequest.TryRequest(new PermitOpDto(op, colonistHostId, permitDef, favorCost));

    internal static bool RequestVassalOp(string op, int tile, int layer, int lordHostId, int setting) =>
        _active && _vassalOpRequest != null && _vassalOpRequest.TryRequest(new VassalOpDto(op, tile, layer, lordHostId, setting));

    internal static bool RequestHonorOp(string op, int honorId, int colonistHostId) =>
        _active && _honorOpRequest != null && _honorOpRequest.TryRequest(new HonorOpDto(op, honorId, colonistHostId));

    private static bool IsRoyaltyTabOpen() =>
        Find.WindowStack?.Windows?.Any(w => w != null && w.GetType().Name.Contains("MainTabWindow_Royalty", StringComparison.Ordinal)) == true ||
        Find.WindowStack?.Windows?.Any(w => w != null && w.GetType().Name.Contains("MainTabWindow_ModernHierarchy", StringComparison.Ordinal)) == true;

    private static void InvalidateModernEmpireTab(bool clearWarmed)
    {
        if (Find.WindowStack == null) return;
        var modernHierType = _modernWorkerType;
        var modernVasType = _modernVassalsWorkerType;
        var modernHonType = _modernHonorsWorkerType;
        Pawn? fallbackTitled = null;

        foreach (var win in Find.WindowStack.Windows)
        {
            if (win == null) continue;
            string tName = win.GetType().Name;
            if (tName != "MainTabWindow_Royalty" && tName != "MainTabWindow_ModernHierarchy") continue;
            try
            {
                void InvalidateWorker(object? w)
                {
                    if (w == null) return;
                    if (modernHierType != null && modernHierType.IsInstanceOfType(w))
                    {
                        _modernTiersDirty?.SetValue(w, true);
                        _modernCachedCount?.SetValue(w, -1);
                        _modernNextCacheClearFrame?.SetValue(w, 0);
                        if (clearWarmed && _modernWarmedPortraits?.GetValue(w) is IList wl) wl.Clear();
                        else if (clearWarmed && _modernWarmedPortraits?.GetValue(w) is { } hs)
                            hs.GetType().GetMethod("Clear")?.Invoke(hs, null);
                        (_modernInvitableCache?.GetValue(w) as IDictionary)?.Clear();
                        (_modernFavorCache?.GetValue(w) as IDictionary)?.Clear();
                    }
                    if (modernVasType != null && modernVasType.IsInstanceOfType(w))
                        _modernVassalsDirty?.SetValue(w, true);
                    if (modernHonType != null && modernHonType.IsInstanceOfType(w))
                        _modernHonorsDirty?.SetValue(w, true);
                }

                if (AccessTools.Field(win.GetType(), "modernWorkers")?.GetValue(win) is IDictionary modDict)
                    foreach (var w in modDict.Values) InvalidateWorker(w);
                if (AccessTools.Field(win.GetType(), "tabWorkers")?.GetValue(win) is IEnumerable workers)
                    foreach (var w in workers) InvalidateWorker(w);

                var curCharField = AccessTools.Field(win.GetType(), "CurCharacter")
                    ?? (win.GetType().BaseType != null ? AccessTools.Field(win.GetType().BaseType, "CurCharacter") : null);
                if (curCharField != null && curCharField.GetValue(win) == null)
                {
                    fallbackTitled ??= (_allColonistsWithTitleMethod?.Invoke(null, null) as IEnumerable<Pawn>)?.FirstOrDefault();
                    if (fallbackTitled != null) curCharField.SetValue(win, fallbackTitled);
                }
            }
            catch { }
        }
    }

    // --- Harmony patches ---
    [HarmonyPatch]
    private static class RefreshPawnsGuard
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy")
                ?.GetMethod("RefreshPawns", BindingFlags.Public | BindingFlags.Instance, null, [typeof(bool)], null);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix() => !ReplicaClientManager.ShouldIsolatePureCoopReplica;
    }

    [HarmonyPatch]
    private static class WorldComponentTickGuard
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy")
                ?.GetMethod("WorldComponentTick", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix() => !ReplicaClientManager.ShouldIsolatePureCoopReplica;
    }

    [HarmonyPatch]
    private static class GenerateNextQueuedGuard
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy")
                ?.GetMethod("GenerateNextQueued", BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix() => !ReplicaClientManager.ShouldIsolatePureCoopReplica;
    }

    [HarmonyPatch]
    private static class VassalsTickGuard
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.WorldComponent_Vassals")
                ?.GetMethod("WorldComponentTick", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix() => !ReplicaClientManager.ShouldIsolatePureCoopReplica;
    }

    [HarmonyPatch]
    private static class HonorsTickGuard
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.GameComponent_Honors")
                ?.GetMethod("GameComponentTick", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix() => !ReplicaClientManager.ShouldIsolatePureCoopReplica;
    }

    [HarmonyPatch]
    private static class HonorLabelPatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.Honor")?.GetProperty("Label", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix(object __instance, ref TaggedString __result)
        {
            if (ReplicaClientManager.ShouldIsolatePureCoopReplica && HonorTextOverrides.TryGetValue(__instance, out var ov))
            {
                __result = ov.Label;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch]
    private static class HonorDescPatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.Honor")?.GetProperty("Description", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix(object __instance, ref TaggedString __result)
        {
            if (ReplicaClientManager.ShouldIsolatePureCoopReplica && HonorTextOverrides.TryGetValue(__instance, out var ov))
            {
                __result = ov.Desc;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch]
    private static class ModernNotifyOpenPatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("ModernEmpireTab.RoyaltyTabWorker_ModernHierarchy")
                ?.GetMethod("Notify_Open", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        private static bool Prepare() => TargetMethod() != null;
        private static void Postfix()
        {
            if (ReplicaClientManager.ShouldIsolatePureCoopReplica)
                RequestTopNoblesHydrate(12);
        }
    }

    [HarmonyPatch]
    private static class ModernIsInvitablePatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("ModernEmpireTab.RoyaltyTabWorker_ModernHierarchy")
                ?.GetMethod("IsInvitable", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix(Pawn pawn, ref bool __result)
        {
            if (!ReplicaClientManager.ShouldIsolatePureCoopReplica) return true;
            __result = TryGetHostNobleId(pawn, out int hostId) && InvitableByHostId.TryGetValue(hostId, out bool ok) && ok;
            return false;
        }
    }

    [HarmonyPatch]
    private static class ModernOpenInvitePatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("ModernEmpireTab.RoyaltyTabWorker_ModernHierarchy")
                ?.GetMethod("OpenInviteMenu", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix(Pawn noble, RoyalTitleDef title, Faction empire)
        {
            if (!ReplicaClientManager.ShouldIsolatePureCoopReplica || _inviteRequest == null) return true;
            if (!TryGetHostNobleId(noble, out int nobleHostId)) return false;
            var opts = new List<FloatMenuOption>();
            var titleIdxMethod = AccessTools.Method(AccessTools.TypeByName("VFEEmpire.EmpireTitleUtility"), "TitleIndex", [typeof(RoyalTitleDef)]);
            int targetIdx = titleIdxMethod?.Invoke(null, [title]) is int ti ? ti : 0;
            foreach (var col in Find.CurrentMap?.mapPawns.FreeColonistsSpawned ?? [])
            {
                if (col?.royalty == null || !col.royalty.HasAnyTitleIn(empire)) continue;
                if (!ReplicaClientManager.TryGetRemoteId(col, out int colHostId)) continue;
                var curTitle = col.royalty.GetCurrentTitle(empire);
                int curIdx = titleIdxMethod?.Invoke(null, [curTitle]) is int ci ? ci : 0;
                int diff = targetIdx - curIdx;
                int cost = diff <= 0 ? 1 : diff * 2;
                opts.Add(new FloatMenuOption(string.Format(RimText.Get("以 {0} 身份邀请（消耗 {1} 荣誉）"), col.Name.ToStringShort, cost), () =>
                {
                    _inviteRequest.TryRequest(new InviteReqDto(nobleHostId, colHostId, cost));
                }));
            }
            if (opts.Count == 0) opts.Add(new FloatMenuOption(RimText.Get("没有拥有帝国头衔的殖民者"), null));
            Find.WindowStack?.Add(new FloatMenu(opts));
            return false;
        }
    }

    [HarmonyPatch]
    private static class RoyaltyPreOpenPatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.MainTabWindow_Royalty")
                ?.GetMethod("PreOpen", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        private static bool Prepare() => TargetMethod() != null;
        private static void Prefix()
        {
            if (ReplicaClientManager.ShouldIsolatePureCoopReplica)
                RetryPendingColonistLinks();
        }
    }

    [HarmonyPatch]
    private static class ModernPreOpenPatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("ModernEmpireTab.MainTabWindow_ModernHierarchy")
                ?.GetMethod("PreOpen", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        private static bool Prepare() => TargetMethod() != null;
        private static void Prefix()
        {
            if (ReplicaClientManager.ShouldIsolatePureCoopReplica)
                RetryPendingColonistLinks();
        }
    }

    [HarmonyPatch]
    private static class ModernVassalsDoMainPollPatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("ModernEmpireTab.MainTabWindow_ModernHierarchy")
                ?.GetMethod("DoWindowContents", BindingFlags.Public | BindingFlags.Instance, null, [typeof(Rect)], null);
        private static bool Prepare() => TargetMethod() != null;
        private static void Postfix()
        {
            if (ReplicaClientManager.ShouldIsolatePureCoopReplica)
            {
                RetryPendingColonistLinks();
                PollReplicaVassalEdits();
            }
        }
    }

    [HarmonyPatch]
    private static class VassalsDoMainPollPatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.MainTabWindow_Royalty")
                ?.GetMethod("DoWindowContents", BindingFlags.Public | BindingFlags.Instance, null, [typeof(Rect)], null);
        private static bool Prepare() => TargetMethod() != null;
        private static void Postfix()
        {
            if (ReplicaClientManager.ShouldIsolatePureCoopReplica)
            {
                RetryPendingColonistLinks();
                PollReplicaVassalEdits();
            }
        }
    }

    [HarmonyPatch(typeof(Dialog_InfoCard), nameof(Dialog_InfoCard.PreOpen))]
    private static class InfoCardPreOpenHydratePatch
    {
        private static void Postfix(Dialog_InfoCard __instance)
        {
            if (!ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
            var pawn = (_infoThingField?.GetValue(__instance) as Pawn) ?? (_infoPawnField?.GetValue(__instance) as Pawn);
            if (pawn != null && TryGetHostNobleId(pawn, out int hostId) && !HydratedHostIds.Contains(hostId))
                RequestNobleHydrate(hostId, force: true);
        }
    }

    [HarmonyPatch(typeof(Pawn_RoyaltyTracker), nameof(Pawn_RoyaltyTracker.AddPermit))]
    private static class AddPermitForwardPatch
    {
        private static bool Prefix(Pawn_RoyaltyTracker __instance, RoyalTitlePermitDef permit, Faction faction)
        {
            if (_suppressForward || !ReplicaClientManager.ShouldIsolatePureCoopReplica || faction != Find.FactionManager?.OfEmpire)
                return true;
            if (__instance.pawn != null && ReplicaClientManager.TryGetRemoteId(__instance.pawn, out int colId) && permit != null)
            {
                RequestPermitOp("Add", colId, permit.defName);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Pawn_RoyaltyTracker), nameof(Pawn_RoyaltyTracker.RefundPermits))]
    private static class RefundPermitsForwardPatch
    {
        private static bool Prefix(Pawn_RoyaltyTracker __instance, int favorCost, Faction faction)
        {
            if (_suppressForward || !ReplicaClientManager.ShouldIsolatePureCoopReplica || faction != Find.FactionManager?.OfEmpire)
                return true;
            if (__instance.pawn != null && ReplicaClientManager.TryGetRemoteId(__instance.pawn, out int colId))
            {
                RequestPermitOp("Refund", colId, "", favorCost);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch]
    private static class ReleaseAllVassalsForwardPatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.WorldComponent_Vassals")
                ?.GetMethod("ReleaseAllVassalsOf", BindingFlags.Public | BindingFlags.Instance, null, [typeof(Pawn)], null);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix(Pawn pawn)
        {
            if (!ReplicaClientManager.ShouldIsolatePureCoopReplica) return true;
            if (pawn != null && ReplicaClientManager.TryGetRemoteId(pawn, out int colId))
                RequestVassalOp("ReleaseAll", 0, 0, colId, 0);
            return false;
        }
    }

    [HarmonyPatch]
    private static class AddHonorForwardPatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.HonorsTracker")
                ?.GetMethod("AddHonor", BindingFlags.Public | BindingFlags.Instance);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix(object __instance, object honor)
        {
            if (!ReplicaClientManager.ShouldIsolatePureCoopReplica) return true;
            var pawn = AccessTools.Field(__instance.GetType(), "pawn")?.GetValue(__instance) as Pawn;
            if (pawn != null && honor != null && ReplicaClientManager.TryGetRemoteId(pawn, out int colId) &&
                _honorIdField?.GetValue(honor) is int hid)
                RequestHonorOp("Add", hid, colId);
            return false;
        }
    }

    [HarmonyPatch]
    private static class RemoveHonorForwardPatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.HonorsTracker")
                ?.GetMethod("RemoveHonor", BindingFlags.Public | BindingFlags.Instance);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix(object __instance, object honor)
        {
            if (!ReplicaClientManager.ShouldIsolatePureCoopReplica) return true;
            var pawn = AccessTools.Field(__instance.GetType(), "pawn")?.GetValue(__instance) as Pawn;
            if (pawn != null && honor != null && ReplicaClientManager.TryGetRemoteId(pawn, out int colId) &&
                _honorIdField?.GetValue(honor) is int hid)
                RequestHonorOp("Remove", hid, colId);
            return false;
        }
    }

    [HarmonyPatch]
    private static class RemoveAllHonorsForwardPatch
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.HonorsTracker")
                ?.GetMethod("RemoveAllHonors", BindingFlags.Public | BindingFlags.Instance);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix(object __instance)
        {
            if (!ReplicaClientManager.ShouldIsolatePureCoopReplica) return true;
            var pawn = AccessTools.Field(__instance.GetType(), "pawn")?.GetValue(__instance) as Pawn;
            if (pawn != null && ReplicaClientManager.TryGetRemoteId(pawn, out int colId))
                RequestHonorOp("RemoveAll", 0, colId);
            return false;
        }
    }

    [HarmonyPatch]
    private static class CompHonorsAddGuard
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.GameComponent_Honors")
                ?.GetMethod("AddHonor", BindingFlags.Public | BindingFlags.Instance);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix() => !ReplicaClientManager.ShouldIsolatePureCoopReplica;
    }

    [HarmonyPatch]
    private static class CompHonorsRemoveGuard
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("VFEEmpire.GameComponent_Honors")
                ?.GetMethod("RemoveHonor", BindingFlags.Public | BindingFlags.Instance);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix() => !ReplicaClientManager.ShouldIsolatePureCoopReplica;
    }
}
