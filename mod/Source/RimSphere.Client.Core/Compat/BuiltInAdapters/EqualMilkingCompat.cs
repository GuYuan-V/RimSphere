using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Compat.Api;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Compat.BuiltInAdapters;

/// <summary>
/// Synchronizes "Equal Milking" (CompEquallyMilkable.MilkSettings) per-pawn settings
/// across Host and replica maps via SyncGlobal with zero hard dependency and UI write-back.
/// </summary>
internal sealed class EqualMilkingCompatModule : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.builtin.equalmilking";
    public string TargetModPackageId => "";

    public sealed record RowDto(int PawnId, bool AllowMilking, bool AllowSelf, bool AllowBreast, bool AllowBreastAdult, bool CanBeFed, ushort FullnessBp = 0);
    public sealed record SnapshotDto(List<RowDto> Rows);

    private static Type? _compType;
    private static FieldInfo? _settingsField;
    private static FieldInfo? _allowMilking;
    private static FieldInfo? _allowSelf;
    private static FieldInfo? _allowBreast;
    private static FieldInfo? _allowBreastAdult;
    private static FieldInfo? _canBeFed;
    private static readonly AccessTools.FieldRef<CompHasGatherableBodyResource, float> FullnessRef =
        AccessTools.FieldRefAccess<CompHasGatherableBodyResource, float>("fullness");
    private static IGlobalModRequest<SnapshotDto>? _request;
    private static ulong _lastAppliedSettingsHash;
    private static float _nextPushAt;
    private static bool _active;

    public void Initialize(IRimSphereCompatHost host)
    {
        _compType = AccessTools.TypeByName("EqualMilking.CompEquallyMilkable");
        var settingsType = AccessTools.TypeByName("EqualMilking.Data.MilkSettings");
        if (_compType == null || settingsType == null) return;
        _settingsField = _compType.GetField("milkSettings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? _compType.GetField("MilkSettings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        _allowMilking = settingsType.GetField("allowMilking", BindingFlags.Public | BindingFlags.Instance);
        _allowSelf = settingsType.GetField("allowMilkingSelf", BindingFlags.Public | BindingFlags.Instance);
        _allowBreast = settingsType.GetField("allowBreastFeeding", BindingFlags.Public | BindingFlags.Instance);
        _allowBreastAdult = settingsType.GetField("allowBreastFeedingAdult", BindingFlags.Public | BindingFlags.Instance);
        _canBeFed = settingsType.GetField("canBeFed", BindingFlags.Public | BindingFlags.Instance);
        if (_allowMilking == null) return;
        _active = true;

        _request = host.SyncGlobal<SnapshotDto>("settings", Read, Apply, valid: Validate, trySet: TrySet, version: 1);
    }

    private static Map? ResolveMap()
    {
        var cur = Find.CurrentMap;
        if (cur != null && !cur.Disposed) return cur;
        return Current.Game?.AnyPlayerHomeMap;
    }

    private static object? GetComp(Pawn p) =>
        p.AllComps?.FirstOrDefault(c => c != null && _compType!.IsInstanceOfType(c));

    private static object? GetSettings(object? comp)
    {
        if (comp == null) return null;
        return _settingsField?.GetValue(comp)
               ?? _compType!.GetProperty("MilkSettings", BindingFlags.Public | BindingFlags.Instance)?.GetValue(comp);
    }

    private static bool Validate(SnapshotDto s) => s.Rows != null && s.Rows.Count <= 256;

    private static ulong SettingsHash(SnapshotDto s)
    {
        ulong h = 14695981039346656037UL;
        foreach (var r in s.Rows)
        {
            h = (h ^ (ulong)r.PawnId) * 1099511628211UL;
            int bits = (r.AllowMilking ? 1 : 0) | (r.AllowSelf ? 2 : 0) | (r.AllowBreast ? 4 : 0) |
                       (r.AllowBreastAdult ? 8 : 0) | (r.CanBeFed ? 16 : 0);
            h = (h ^ (ulong)bits) * 1099511628211UL;
        }
        return h;
    }

    internal static SnapshotDto Read()
    {
        var list = new List<RowDto>();
        var map = ResolveMap();
        if (!_active || map == null || map.Disposed) return new SnapshotDto(list);
        bool isReplica = ReplicaClientManager.IsReplicaMap(map);
        foreach (var p in map.mapPawns.SpawnedPawnsInFaction(RimWorld.Faction.OfPlayer))
        {
            if (p == null) continue;
            int id = isReplica ? (ReplicaClientManager.TryGetRemoteId(p, out int rid) ? rid : 0) : p.thingIDNumber;
            if (id <= 0) continue;
            var comp = GetComp(p);
            var s = GetSettings(comp);
            if (s == null) continue;
            ushort fullnessBp = 0;
            if (comp is CompHasGatherableBodyResource gather)
                fullnessBp = (ushort)Math.Clamp((int)MathF.Round(FullnessRef(gather) * 10000f), 0, 10000);
            list.Add(new RowDto(
                id,
                _allowMilking?.GetValue(s) is true,
                _allowSelf?.GetValue(s) is true,
                _allowBreast?.GetValue(s) is true,
                _allowBreastAdult?.GetValue(s) is true,
                _canBeFed?.GetValue(s) is true,
                fullnessBp));
            if (list.Count >= 256) break;
        }
        list.Sort((a, b) => a.PawnId.CompareTo(b.PawnId));
        return new SnapshotDto(list);
    }

    private static void Apply(SnapshotDto snap)
    {
        var map = ResolveMap();
        if (!_active || map == null || map.Disposed || snap.Rows == null) return;
        bool isReplica = ReplicaClientManager.IsReplicaMap(map);
        foreach (var r in snap.Rows)
        {
            Pawn? pawn = null;
            if (isReplica)
            {
                if (ReplicaClientManager.TryResolveRemoteThing(r.PawnId, out var t)) pawn = t as Pawn;
            }
            else
            {
                pawn = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == r.PawnId);
            }
            if (pawn == null) continue;
            var comp = GetComp(pawn);
            var s = GetSettings(comp);
            if (s == null) continue;
            _allowMilking?.SetValue(s, r.AllowMilking);
            _allowSelf?.SetValue(s, r.AllowSelf);
            _allowBreast?.SetValue(s, r.AllowBreast);
            _allowBreastAdult?.SetValue(s, r.AllowBreastAdult);
            _canBeFed?.SetValue(s, r.CanBeFed);
            // Only mirror resource fullness onto replicas; never let a guest overwrite Host fullness.
            if (isReplica && comp is CompHasGatherableBodyResource gather)
                FullnessRef(gather) = Math.Clamp(r.FullnessBp / 10000f, 0f, 1f);
        }
        _lastAppliedSettingsHash = SettingsHash(snap);
    }

    private static bool TrySet(SnapshotDto snap)
    {
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica) return false;
        Apply(snap);
        return true;
    }

    internal static bool PushIfChanged() => PushIfChanged(forceImmediate: false);

    internal static bool PushIfChanged(bool forceImmediate)
    {
        if (!_active || _request == null || !ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !ReplicaClientManager.CurrentReplica(Find.CurrentMap))
            return false;
        float now = Time.realtimeSinceStartup;
        if (!forceImmediate && now < _nextPushAt) return false;
        var cur = Read();
        ulong hash = SettingsHash(cur);
        if (hash == _lastAppliedSettingsHash) return false;
        _nextPushAt = now + 0.15f;
        _lastAppliedSettingsHash = hash;
        return _request.TryRequest(cur);
    }

    [HarmonyPatch]
    private static class MilkColumnSetValueHook
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("EqualMilking.PawnColumnWorker_MilkAllow")
                ?.GetMethod("SetValue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, [typeof(Pawn), typeof(bool), typeof(PawnTable)], null);

        private static bool Prepare() => TargetMethod() != null;

        private static void Postfix()
        {
            if (ReplicaClientManager.ShouldIsolatePureCoopReplica)
                PushIfChanged(forceImmediate: true);
        }
    }

    [HarmonyPatch]
    private static class MilkWindowHook
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("EqualMilking.MainTabWindow_Milk")
                ?.GetMethod("DoWindowContents", BindingFlags.Public | BindingFlags.Instance, null, [typeof(Rect)], null);

        private static bool Prepare() => TargetMethod() != null;

        private static void Postfix()
        {
            var ev = Event.current;
            if (ev != null && ev.rawType is EventType.MouseDown or EventType.MouseUp or EventType.KeyDown or EventType.ScrollWheel)
                PushIfChanged();
        }
    }
}
