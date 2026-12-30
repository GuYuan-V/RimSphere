using System.Collections;
using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Compat.Api;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Compat.BuiltInAdapters;

/// <summary>
/// Synchronizes "Hospitality" map-level guest policies and per-guest flags/PresentGuests list
/// via SyncGlobal with zero hard dependency, RemoteThingId mapping, and UI write-back.
/// </summary>
internal sealed class HospitalityCompatModule : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.builtin.hospitality";
    public string TargetModPackageId => "";

    public sealed record GuestDto(int PawnId, bool Arrived, bool Entertain, bool MakeFriends, string GuestArea, string ShoppingArea);
    public sealed record SnapshotDto(
        bool GuestsAreWelcome,
        bool RefuseUntilBeds,
        bool DefaultEntertain,
        bool DefaultMakeFriends,
        bool TakeFoodFree,
        bool AskForSafety,
        string DefaultArea,
        string DefaultShoppingArea,
        List<GuestDto> Guests);

    private static Type? _mapCompType;
    private static Type? _guestCompType;
    private static IGlobalModRequest<SnapshotDto>? _request;
    private static SnapshotDto? _lastAppliedSnap;
    private static bool _hasUnresolvedGuests;
    private static ulong _lastAppliedHash;
    private static float _nextPushAt;
    private static bool _active;

    public void Initialize(IRimSphereCompatHost host)
    {
        _mapCompType = AccessTools.TypeByName("Hospitality.Hospitality_MapComponent");
        _guestCompType = AccessTools.TypeByName("Hospitality.CompGuest");
        if (_mapCompType == null || _guestCompType == null) return;
        _active = true;

        _request = host.SyncGlobal<SnapshotDto>("visitors", Read, Apply, valid: Validate, trySet: TrySet, version: 1);
    }

    private static Map? ResolveMap()
    {
        var cur = Find.CurrentMap;
        if (cur != null && !cur.Disposed) return cur;
        return Current.Game?.AnyPlayerHomeMap;
    }

    private static object? GetMapComp(Map? map) =>
        map?.components?.FirstOrDefault(c => c != null && _mapCompType!.IsInstanceOfType(c));

    private static bool Validate(SnapshotDto s) => s.Guests != null && s.Guests.Count <= 128;

    private static ulong Hash(SnapshotDto s)
    {
        ulong h = 14695981039346656037UL;
        int bits = (s.GuestsAreWelcome ? 1 : 0) | (s.RefuseUntilBeds ? 2 : 0) | (s.DefaultEntertain ? 4 : 0) |
                   (s.DefaultMakeFriends ? 8 : 0) | (s.TakeFoodFree ? 16 : 0) | (s.AskForSafety ? 32 : 0);
        h = (h ^ (ulong)bits) * 1099511628211UL;
        h = MixStr(h, s.DefaultArea);
        h = MixStr(h, s.DefaultShoppingArea);
        foreach (var g in s.Guests)
        {
            h = (h ^ (ulong)g.PawnId) * 1099511628211UL;
            int gb = (g.Arrived ? 1 : 0) | (g.Entertain ? 2 : 0) | (g.MakeFriends ? 4 : 0);
            h = (h ^ (ulong)gb) * 1099511628211UL;
            h = MixStr(h, g.GuestArea);
            h = MixStr(h, g.ShoppingArea);
        }
        return h;
    }

    private static ulong MixStr(ulong h, string? s)
    {
        if (string.IsNullOrEmpty(s)) return h * 1099511628211UL;
        for (int i = 0; i < s.Length; i++) h = (h ^ s[i]) * 1099511628211UL;
        return h;
    }

    internal static SnapshotDto Read()
    {
        var map = ResolveMap();
        var comp = GetMapComp(map);
        if (!_active || map == null || comp == null)
            return new SnapshotDto(true, false, false, false, false, true, "", "", []);

        bool isReplica = ReplicaClientManager.IsReplicaMap(map);
        var guests = new List<GuestDto>();
        var present = _mapCompType!.GetProperty("PresentGuests")?.GetValue(comp) as IEnumerable;
        if (present != null)
        {
            foreach (var obj in present)
            {
                if (obj is not Pawn p || p.Position.Fogged(map)) continue;
                int id = isReplica ? (ReplicaClientManager.TryGetRemoteId(p, out int rid) ? rid : 0) : p.thingIDNumber;
                if (id <= 0) continue;
                var gc = p.AllComps?.FirstOrDefault(c => c != null && _guestCompType!.IsInstanceOfType(c));
                if (gc == null) continue;
                guests.Add(new GuestDto(
                    id,
                    GetBool(gc, "arrived"),
                    GetBool(gc, "entertain"),
                    GetBool(gc, "makeFriends"),
                    (GetField(gc, "guestArea_int") as Area)?.Label ?? string.Empty,
                    (GetField(gc, "shoppingArea_int") as Area)?.Label ?? string.Empty));
                if (guests.Count >= 128) break;
            }
        }
        guests.Sort((a, b) => a.PawnId.CompareTo(b.PawnId));

        return new SnapshotDto(
            GetBool(comp, "guestsAreWelcome"),
            GetBool(comp, "refuseGuestsUntilWeHaveBeds"),
            GetBool(comp, "defaultEntertain"),
            GetBool(comp, "defaultMakeFriends"),
            GetBool(comp, "guestsCanTakeFoodForFree"),
            GetBool(comp, "askForSafety"),
            (GetField(comp, "defaultAreaRestriction") as Area)?.Label ?? string.Empty,
            (GetField(comp, "defaultAreaShopping") as Area)?.Label ?? string.Empty,
            guests);
    }

    // Restore guest data for the current colony.
    private static void Apply(SnapshotDto snap)
    {
        var map = ResolveMap();
        var comp = GetMapComp(map);
        if (!_active || map == null || comp == null) return;

        SetBool(comp, "guestsAreWelcome", snap.GuestsAreWelcome);
        SetBool(comp, "refuseGuestsUntilWeHaveBeds", snap.RefuseUntilBeds);
        SetBool(comp, "defaultEntertain", snap.DefaultEntertain);
        SetBool(comp, "defaultMakeFriends", snap.DefaultMakeFriends);
        SetBool(comp, "guestsCanTakeFoodForFree", snap.TakeFoodFree);
        SetBool(comp, "askForSafety", snap.AskForSafety);
        SetField(comp, "defaultAreaRestriction", FindArea(map, snap.DefaultArea));
        SetField(comp, "defaultAreaShopping", FindArea(map, snap.DefaultShoppingArea));

        _lastAppliedSnap = snap;
        _hasUnresolvedGuests = false;

        if (snap.Guests != null)
        {
            bool isReplica = ReplicaClientManager.IsReplicaMap(map);
            var present = _mapCompType!.GetProperty("PresentGuests")?.GetValue(comp) as HashSet<Pawn>;
            bool changed = false;
            var desired = new HashSet<Pawn>();
            foreach (var g in snap.Guests)
            {
                Pawn? pawn = null;
                if (isReplica)
                {
                    if (ReplicaClientManager.TryResolveRemoteThing(g.PawnId, out var t)) pawn = t as Pawn;
                }
                else
                {
                    pawn = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == g.PawnId);
                }
                if (pawn == null)
                {
                    _hasUnresolvedGuests = true;
                    continue;
                }
                desired.Add(pawn);
                var gc = pawn.AllComps?.FirstOrDefault(c => c != null && _guestCompType!.IsInstanceOfType(c));
                if (gc == null) continue;
                SetBool(gc, "arrived", g.Arrived);
                SetBool(gc, "entertain", g.Entertain);
                SetBool(gc, "makeFriends", g.MakeFriends);
                SetField(gc, "guestArea_int", FindArea(map, g.GuestArea));
                SetField(gc, "shoppingArea_int", FindArea(map, g.ShoppingArea));
            }
            if (present != null)
            {
                if (present.Count != desired.Count || !present.SetEquals(desired))
                {
                    present.Clear();
                    foreach (var p in desired) present.Add(p);
                    changed = true;
                }
            }
            if (changed) RimWorld.MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged();
        }
        _lastAppliedHash = Hash(snap);
    }

    internal static void RetryPendingGuests()
    {
        if (_active && _hasUnresolvedGuests && _lastAppliedSnap != null &&
            ReplicaClientManager.CurrentReplica(Find.CurrentMap))
            Apply(_lastAppliedSnap);
    }

    private static bool TrySet(SnapshotDto snap)
    {
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica) return false;
        Apply(snap);
        return true;
    }

    internal static bool PushIfChanged()
    {
        if (!_active || _request == null || !ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !ReplicaClientManager.CurrentReplica(Find.CurrentMap))
            return false;
        float now = Time.realtimeSinceStartup;
        if (now < _nextPushAt) return false;
        var cur = Read();
        ulong hash = Hash(cur);
        if (hash == _lastAppliedHash) return false;
        _nextPushAt = now + 0.2f;
        _lastAppliedHash = hash;
        return _request.TryRequest(cur);
    }

    private static Area? FindArea(Map map, string label) =>
        string.IsNullOrEmpty(label) ? null : map.areaManager?.AllAreas?.FirstOrDefault(a => a.Label == label);

    private static bool GetBool(object target, string field) =>
        target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(target) is true;

    private static void SetBool(object target, string field, bool val) =>
        target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(target, val);

    private static object? GetField(object target, string field) =>
        target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(target);

    private static void SetField(object target, string field, object? val) =>
        target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(target, val);

    [HarmonyPatch]
    private static class HospitalityWindowHook
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var name in new[] { "Hospitality.MainTab.MainTabWindow_Hospitality", "Hospitality.MainTab.Dialog_MapSettings" })
            {
                var m = AccessTools.TypeByName(name)
                    ?.GetMethod("DoWindowContents", BindingFlags.Public | BindingFlags.Instance, null, [typeof(Rect)], null);
                if (m != null) yield return m;
            }
        }

        private static bool Prepare() => TargetMethods().Any();

        private static void Postfix()
        {
            RetryPendingGuests();
            var ev = Event.current;
            if (ev != null && ev.rawType is EventType.MouseDown or EventType.MouseUp or EventType.KeyDown or EventType.ScrollWheel)
                PushIfChanged();
        }
    }
}
