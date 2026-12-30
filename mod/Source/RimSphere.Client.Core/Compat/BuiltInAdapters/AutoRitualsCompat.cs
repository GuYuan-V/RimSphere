using System.Collections;
using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Compat.Api;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Compat.BuiltInAdapters;

/// <summary>
/// Synchronizes "Do The Rituals Yourselves" (WorldComponent_AutoRituals) extra ritual data
/// (autoStart, policyID, ritualSpot Thing) via SyncGlobal with zero hard dependency.
/// </summary>
internal sealed class AutoRitualsCompatModule : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.builtin.autorituals";
    public string TargetModPackageId => "";

    public sealed record EntryDto(int RitualId, bool AutoStart, int PolicyId, int SpotThingId);
    public sealed record SnapshotDto(int NextRitualTick, List<EntryDto> Entries);

    private static Type? _wcType;
    private static PropertyInfo? _instanceProp;
    private static FieldInfo? _extraDatasField;
    private static FieldInfo? _nextTickField;
    private static FieldInfo? _autoStartField;
    private static FieldInfo? _policyField;
    private static FieldInfo? _spotField;
    private static IGlobalModRequest<SnapshotDto>? _request;
    private static ulong _lastAppliedHash;
    private static float _nextPushAt;
    private static bool _active;

    public void Initialize(IRimSphereCompatHost host)
    {
        _wcType = AccessTools.TypeByName("DoTheRitualsYourselves.WorldComponents.WorldComponent_AutoRituals");
        if (_wcType == null) return;
        _instanceProp = _wcType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
        _extraDatasField = _wcType.GetField("extraDatas", BindingFlags.NonPublic | BindingFlags.Instance);
        _nextTickField = _wcType.GetField("nextRitualTick", BindingFlags.NonPublic | BindingFlags.Instance);
        var extraType = AccessTools.TypeByName("DoTheRitualsYourselves.Extra.RitualExtraData");
        _autoStartField = extraType?.GetField("autoStart", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        _policyField = extraType?.GetField("policyID", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        _spotField = extraType?.GetField("ritualSpot", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (_instanceProp == null || _extraDatasField == null) return;
        _active = true;

        _request = host.SyncGlobal<SnapshotDto>("state", Read, Apply, valid: Validate, trySet: TrySet, version: 2);
    }

    private static bool Validate(SnapshotDto s) => s.Entries != null && s.Entries.Count <= 256;

    private static ulong Hash(SnapshotDto s)
    {
        ulong h = 14695981039346656037UL;
        h = (h ^ (ulong)s.NextRitualTick) * 1099511628211UL;
        foreach (var e in s.Entries)
        {
            h = (h ^ (ulong)e.RitualId) * 1099511628211UL;
            h = (h ^ (ulong)(e.AutoStart ? 1 : 0)) * 1099511628211UL;
            h = (h ^ (ulong)e.PolicyId) * 1099511628211UL;
            h = (h ^ (ulong)e.SpotThingId) * 1099511628211UL;
        }
        return h;
    }

    internal static SnapshotDto Read()
    {
        var result = new SnapshotDto(0, []);
        if (!_active || Find.World == null) return result;
        object? wc = _instanceProp?.GetValue(null);
        if (wc == null) return result;
        bool isReplica = ReplicaClientManager.IsReplicaMap(Find.CurrentMap);
        int nextTick = _nextTickField?.GetValue(wc) is int t ? t : 0;
        var list = new List<EntryDto>();
        if (_extraDatasField?.GetValue(wc) is IDictionary dict)
        {
            foreach (DictionaryEntry de in dict)
            {
                if (list.Count >= 256 || de.Key is not int id || de.Value == null) continue;
                bool auto = _autoStartField?.GetValue(de.Value) is true;
                int policy = _policyField?.GetValue(de.Value) is int p ? p : 1;
                int spotId = 0;
                if (_spotField?.GetValue(de.Value) is Thing spot)
                {
                    spotId = isReplica
                        ? (ReplicaClientManager.TryGetRemoteId(spot, out int rid) ? rid : 0)
                        : spot.thingIDNumber;
                }
                list.Add(new EntryDto(id, auto, policy, spotId));
            }
        }
        list.Sort((a, b) => a.RitualId.CompareTo(b.RitualId));
        return new SnapshotDto(nextTick, list);
    }

    private static void Apply(SnapshotDto snap)
    {
        if (!_active || Find.World == null || snap.Entries == null) return;
        object? wc = _instanceProp?.GetValue(null);
        if (wc == null) return;
        var map = Find.CurrentMap ?? Current.Game?.AnyPlayerHomeMap;
        bool isReplica = ReplicaClientManager.IsReplicaMap(map);
        _nextTickField?.SetValue(wc, snap.NextRitualTick);
        var getMethod = _wcType?.GetMethod("GetRitualExtraData", [typeof(int)]);
        if (getMethod == null) return;
        foreach (var e in snap.Entries)
        {
            object? data = getMethod.Invoke(wc, [e.RitualId]);
            if (data == null) continue;
            if (_autoStartField != null) _autoStartField.SetValue(data, e.AutoStart);
            if (_policyField != null && e.PolicyId >= 0) _policyField.SetValue(data, e.PolicyId);
            if (_spotField != null)
            {
                Thing? spot = null;
                if (e.SpotThingId > 0)
                {
                    if (isReplica)
                    {
                        if (ReplicaClientManager.TryResolveRemoteThing(e.SpotThingId, out var t)) spot = t;
                    }
                    else if (map != null)
                    {
                        spot = map.listerThings?.AllThings?.FirstOrDefault(t => t.thingIDNumber == e.SpotThingId);
                    }
                }
                _spotField.SetValue(data, spot);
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

    [HarmonyPatch]
    private static class AutoRitualsWindowHook
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("DoTheRitualsYourselves.Windows.MainTabWindow_AutoRituals")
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
