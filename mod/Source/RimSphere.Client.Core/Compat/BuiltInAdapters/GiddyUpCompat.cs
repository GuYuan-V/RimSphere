using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Compat.Api;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Compat.BuiltInAdapters;

/// <summary>
/// Synchronizes "Giddy-Up 2" per-pawn ride/automount toggles and live rider-to-mount
/// visual binding across Host and replica maps with zero hard dependency and UI write-back.
/// </summary>
internal sealed class GiddyUpCompatModule : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.builtin.giddyup";
    public string TargetModPackageId => "";

    public sealed record PawnMountDto(int PawnId, bool CanRide, int Automount, int MountPawnId, float DrawOffset);
    public sealed record SnapshotDto(List<PawnMountDto> Rows);

    private static Type? _storageType;
    private static MethodInfo? _getDataMethod;
    private static FieldInfo? _canRideField;
    private static FieldInfo? _automountField;
    private static FieldInfo? _drawOffsetField;
    private static FieldInfo? _isMountedField;
    private static PropertyInfo? _mountProp;
    private static PropertyInfo? _riderProp;
    private static IGlobalModRequest<SnapshotDto>? _request;
    private static SnapshotDto? _lastAppliedSnap;
    private static bool _hasUnresolved;
    private static ulong _lastAppliedHash;
    private static float _nextPushAt;
    private static bool _active;

    public void Initialize(IRimSphereCompatHost host)
    {
        _storageType = AccessTools.TypeByName("GiddyUp.ExtendedDataStorage");
        var dataType = AccessTools.TypeByName("GiddyUp.ExtendedPawnData");
        if (_storageType == null || dataType == null) return;
        _getDataMethod = _storageType.GetMethod("GetExtendedPawnData", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static, null, [typeof(Pawn)], null);
        _canRideField = dataType.GetField("canRide", BindingFlags.Public | BindingFlags.Instance);
        _automountField = dataType.GetField("automount", BindingFlags.Public | BindingFlags.Instance);
        _drawOffsetField = dataType.GetField("drawOffset", BindingFlags.Public | BindingFlags.Instance);
        _isMountedField = _storageType.GetField("isMounted", BindingFlags.Public | BindingFlags.Static);
        _mountProp = dataType.GetProperty("Mount", BindingFlags.Public | BindingFlags.Instance);
        _riderProp = dataType.GetProperty("Rider", BindingFlags.Public | BindingFlags.Instance);
        if (_getDataMethod == null || _canRideField == null || _automountField == null) return;
        _active = true;

        _request = host.SyncGlobal<SnapshotDto>("mounts", Read, Apply, valid: Validate, trySet: TrySet, version: 1);
    }

    private static Map? ResolveMap()
    {
        var cur = Find.CurrentMap;
        if (cur != null && !cur.Disposed) return cur;
        return Current.Game?.AnyPlayerHomeMap;
    }

    private static object? GetStorage()
    {
        if (_storageType == null || Current.Game == null) return null;
        var baseType = AccessTools.TypeByName("GiddyUp.Base");
        var instance = baseType?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        return instance?.GetType().GetMethod("GetExtendedDataStorage", BindingFlags.Public | BindingFlags.Instance)?.Invoke(instance, null)
               ?? Current.Game.World?.components?.FirstOrDefault(c => c != null && _storageType.IsInstanceOfType(c));
    }

    private static object? GetData(object? storage, Pawn pawn)
    {
        if (_getDataMethod == null || pawn == null) return null;
        if (_getDataMethod.IsStatic) return _getDataMethod.Invoke(null, [pawn]);
        return storage != null ? _getDataMethod.Invoke(storage, [pawn]) : null;
    }

    private static bool Validate(SnapshotDto s) => s.Rows != null && s.Rows.Count <= 256;

    private static ulong Hash(SnapshotDto s)
    {
        ulong h = 14695981039346656037UL;
        foreach (var r in s.Rows)
        {
            h = (h ^ (ulong)r.PawnId) * 1099511628211UL;
            h = (h ^ (ulong)(r.CanRide ? 1 : 0)) * 1099511628211UL;
            h = (h ^ (ulong)r.Automount) * 1099511628211UL;
            h = (h ^ (ulong)r.MountPawnId) * 1099511628211UL;
        }
        return h;
    }

    internal static SnapshotDto Read()
    {
        var list = new List<PawnMountDto>();
        var map = ResolveMap();
        if (!_active || map == null || map.Disposed) return new SnapshotDto(list);
        bool isReplica = ReplicaClientManager.IsReplicaMap(map);
        object? storage = GetStorage();
        foreach (var p in map.mapPawns.AllPawnsSpawned)
        {
            if (p == null || p.Position.Fogged(map)) continue;
            if (!p.RaceProps.Humanlike && p.Faction != Faction.OfPlayer) continue;
            int id = isReplica ? (ReplicaClientManager.TryGetRemoteId(p, out int rid) ? rid : 0) : p.thingIDNumber;
            if (id <= 0) continue;
            object? data = GetData(storage, p);
            if (data == null) continue;
            bool canRide = _canRideField?.GetValue(data) is true;
            int auto = _automountField?.GetValue(data) is Enum e ? Convert.ToInt32(e) : 0;
            Pawn? mount = _mountProp?.GetValue(data) as Pawn;
            int mountId = 0;
            if (mount != null)
                mountId = isReplica ? (ReplicaClientManager.TryGetRemoteId(mount, out int mrid) ? mrid : 0) : mount.thingIDNumber;
            float offset = _drawOffsetField?.GetValue(data) is float f ? f : 0f;
            if (mountId == 0 && canRide && auto == 1 && p.Faction != Faction.OfPlayer) continue;
            list.Add(new PawnMountDto(id, canRide, auto, mountId, offset));
            if (list.Count >= 256) break;
        }
        list.Sort((a, b) => a.PawnId.CompareTo(b.PawnId));
        return new SnapshotDto(list);
    }

    // Reconnect riders and mounts by their host IDs.
    private static void Apply(SnapshotDto snap)
    {
        var map = ResolveMap();
        if (!_active || map == null || map.Disposed || snap.Rows == null) return;
        bool isReplica = ReplicaClientManager.IsReplicaMap(map);
        object? storage = GetStorage();
        _lastAppliedSnap = snap;
        _hasUnresolved = false;
        foreach (var row in snap.Rows)
        {
            Pawn? rider = null;
            if (isReplica)
            {
                if (ReplicaClientManager.TryResolveRemoteThing(row.PawnId, out var t)) rider = t as Pawn;
            }
            else
            {
                rider = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == row.PawnId);
            }
            if (rider == null)
            {
                _hasUnresolved = true;
                continue;
            }
            object? data = GetData(storage, rider);
            if (data == null) continue;
            _canRideField?.SetValue(data, row.CanRide);
            if (_automountField != null && _automountField.FieldType.IsEnum)
                _automountField.SetValue(data, Enum.ToObject(_automountField.FieldType, Math.Clamp(row.Automount, 0, 3)));
            if (_drawOffsetField != null && float.IsFinite(row.DrawOffset))
                _drawOffsetField.SetValue(data, row.DrawOffset);
            if (_mountProp != null && _mountProp.CanWrite)
            {
                Pawn? oldMount = _mountProp.GetValue(data) as Pawn;
                Pawn? mount = null;
                if (row.MountPawnId > 0)
                {
                    if (isReplica)
                    {
                        if (ReplicaClientManager.TryResolveRemoteThing(row.MountPawnId, out var mt)) mount = mt as Pawn;
                    }
                    else
                    {
                        mount = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == row.MountPawnId);
                    }
                    if (mount == null) _hasUnresolved = true;
                }
                try
                {
                    if (oldMount != null && oldMount != mount && _riderProp is { CanWrite: true })
                    {
                        object? oldMountData = GetData(storage, oldMount);
                        if (oldMountData != null && ReferenceEquals(_riderProp.GetValue(oldMountData), rider))
                            _riderProp.SetValue(oldMountData, null);
                    }
                    _mountProp.SetValue(data, mount);
                    var isMountedSet = _isMountedField?.GetValue(null) as HashSet<int>;
                    if (mount != null)
                    {
                        if (_riderProp is { CanWrite: true })
                        {
                            object? mountData = GetData(storage, mount);
                            if (mountData != null) _riderProp.SetValue(mountData, rider);
                        }
                        isMountedSet?.Add(rider.thingIDNumber);
                    }
                    else
                    {
                        isMountedSet?.Remove(rider.thingIDNumber);
                    }
                }
                catch { }
            }
        }
        _lastAppliedHash = Hash(snap);
    }

    private static bool TrySet(SnapshotDto snap)
    {
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica) return false;
        Apply(snap);
        return true;
    }

    internal static void RetryPendingMounts()
    {
        if (_active && _hasUnresolved && _lastAppliedSnap != null &&
            ReplicaClientManager.CurrentReplica(Find.CurrentMap))
            Apply(_lastAppliedSnap);
    }

    internal static bool PushIfChanged(bool force = false)
    {
        if (!_active || _request == null || !ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !ReplicaClientManager.CurrentReplica(Find.CurrentMap))
            return false;
        float now = Time.realtimeSinceStartup;
        if (!force && now < _nextPushAt) return false;
        var cur = Read();
        ulong hash = Hash(cur);
        if (hash == _lastAppliedHash) return false;
        _nextPushAt = now + 0.2f;
        _lastAppliedHash = hash;
        return _request.TryRequest(cur);
    }

    [HarmonyPatch(typeof(MainTabWindow_Animals), nameof(MainTabWindow_Animals.DoWindowContents))]
    private static class GiddyUpAnimalsWindowHook
    {
        private static bool Prepare() => AccessTools.TypeByName("GiddyUp.ExtendedDataStorage") != null;

        private static void Postfix()
        {
            RetryPendingMounts();
            var ev = Event.current;
            if (ev != null && ev.rawType is EventType.MouseDown or EventType.MouseUp or EventType.KeyDown or EventType.ScrollWheel)
                PushIfChanged();
        }
    }

    [HarmonyPatch]
    private static class GiddyUpColumnHook
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var name in new[]
            {
                "GiddyUpRideAndRoll.PawnColumnWorker_Mountable_Colonists",
                "GiddyUpRideAndRoll.PawnColumnWorker_Mountable_Slaves",
                "GiddyUpRideAndRoll.PawnColumnWorker_AllowedToRide"
            })
            {
                var m = AccessTools.TypeByName(name)
                    ?.GetMethod("SetValue", BindingFlags.Public | BindingFlags.Instance, null, [typeof(Pawn), typeof(bool), typeof(PawnTable)], null);
                if (m != null) yield return m;
            }
        }

        private static bool Prepare() => TargetMethods().Any();

        private static void Postfix() => PushIfChanged(force: true);
    }
}
