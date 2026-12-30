using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Synchronizes colony wealth breakdown and HistoryAutoRecorder curves from Host to replica
/// on a low-frequency cadence (~10s) with change deduplication.
/// </summary>
internal static class ReplicaHistorySync
{
    private static readonly AccessTools.FieldRef<WealthWatcher, float> ItemsRef =
        AccessTools.FieldRefAccess<WealthWatcher, float>("wealthItems");
    private static readonly AccessTools.FieldRef<WealthWatcher, float> BuildingsRef =
        AccessTools.FieldRefAccess<WealthWatcher, float>("wealthBuildings");
    private static readonly AccessTools.FieldRef<WealthWatcher, float> PawnsRef =
        AccessTools.FieldRefAccess<WealthWatcher, float>("wealthPawns");
    private static readonly AccessTools.FieldRef<WealthWatcher, float> FloorsRef =
        AccessTools.FieldRefAccess<WealthWatcher, float>("wealthFloorsOnly");
    private static readonly AccessTools.FieldRef<WealthWatcher, float> LastCountTickRef =
        AccessTools.FieldRefAccess<WealthWatcher, float>("lastCountTick");
    private static readonly AccessTools.FieldRef<History, List<HistoryAutoRecorderGroup>> RecorderGroupsRef =
        AccessTools.FieldRefAccess<History, List<HistoryAutoRecorderGroup>>("autoRecorderGroups");

    private sealed class HostState
    {
        public ulong LastSig;
        public float NextCheckAt;
    }

    private static readonly ConditionalWeakTable<Map, HostState> HostStates = new();
    private static bool _hasSyncedWealth;

    internal static void Clear() => _hasSyncedWealth = false;

    internal static void ResetHostMap(Map? map)
    {
        if (map != null) HostStates.Remove(map);
    }

    internal static ReplicaHistoryData? Capture(Map map, bool initial)
    {
        if (map == null || map.Disposed || ReplicaClientManager.IsReplicaMap(map) ||
            ReplicaClientManager.ShouldIsolatePureCoopReplica || !map.IsPlayerHome ||
            map.wealthWatcher == null)
            return null;

        var state = HostStates.GetValue(map, static _ => new HostState());
        float now = UnityEngine.Time.realtimeSinceStartup;
        if (!initial && now < state.NextCheckAt) return null;
        state.NextCheckAt = now + 10.0f;

        var ww = map.wealthWatcher;
        var data = new ReplicaHistoryData
        {
            WealthTotal = ww.WealthTotal,
            WealthItems = ww.WealthItems,
            WealthBuildings = ww.WealthBuildings,
            WealthPawns = ww.WealthPawns,
            WealthFloorsOnly = ww.WealthFloorsOnly
        };

        ulong sig = 14695981039346656037UL;
        sig = Mix(sig, (long)MathF.Round(data.WealthTotal));
        sig = Mix(sig, (long)MathF.Round(data.WealthItems));
        sig = Mix(sig, (long)MathF.Round(data.WealthBuildings));
        sig = Mix(sig, (long)MathF.Round(data.WealthPawns));

        if (Find.History != null && RecorderGroupsRef(Find.History) is { } groups)
        {
            foreach (var grp in groups)
            {
                if (grp?.recorders == null) continue;
                foreach (var rec in grp.recorders)
                {
                    if (rec?.def == null || rec.records == null || rec.records.Count == 0) continue;
                    if (data.Curves.Count >= ReplicaColonyExtras.MaxCurves) break;
                    float[] samples = Downsample(rec.records, ReplicaColonyExtras.MaxSamplesPerCurve);
                    data.Curves.Add(new ReplicaHistoryCurve(rec.def.defName, samples));
                    sig = Mix(sig, samples.Length);
                    sig = Mix(sig, (long)MathF.Round(samples[^1]));
                }
                if (data.Curves.Count >= ReplicaColonyExtras.MaxCurves) break;
            }
        }

        if (!initial && sig == state.LastSig) return null;
        state.LastSig = sig;
        return data;
    }

    internal static void Apply(Map map, ReplicaHistoryData? data)
    {
        if (data == null || map == null || map.Disposed ||
            !ReplicaClientManager.IsReplicaMap(map) || map.wealthWatcher == null)
            return;

        try
        {
            var ww = map.wealthWatcher;
            ItemsRef(ww) = data.WealthItems;
            BuildingsRef(ww) = data.WealthBuildings;
            PawnsRef(ww) = data.WealthPawns;
            FloorsRef(ww) = data.WealthFloorsOnly;
            LastCountTickRef(ww) = Find.TickManager?.TicksGame ?? 0;
            _hasSyncedWealth = true;
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 同步财富统计失败：{ex.Message}", 508221);
        }

        if (Find.History == null || RecorderGroupsRef(Find.History) is not { } groupsApply || data.Curves.Count == 0) return;
        try
        {
            var lookup = new Dictionary<string, float[]>(data.Curves.Count, StringComparer.Ordinal);
            foreach (var c in data.Curves) lookup[c.DefName] = c.Samples;
            foreach (var grp in groupsApply)
            {
                if (grp?.recorders == null) continue;
                foreach (var rec in grp.recorders)
                {
                    if (rec?.def == null || !lookup.TryGetValue(rec.def.defName, out var samples)) continue;
                    rec.records.Clear();
                    rec.records.AddRange(samples);
                }
            }
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 同步历史曲线失败：{ex.Message}", 508222);
        }
    }

    private static float[] Downsample(List<float> source, int maxSamples)
    {
        int n = source.Count;
        if (n <= maxSamples) return [.. source];
        float[] result = new float[maxSamples];
        double step = (double)(n - 1) / (maxSamples - 1);
        for (int i = 0; i < maxSamples; i++)
        {
            int idx = Math.Clamp((int)Math.Round(i * step), 0, n - 1);
            result[i] = source[idx];
        }
        return result;
    }

    private static ulong Mix(ulong h, long v)
    {
        h ^= (ulong)v;
        return h * 1099511628211UL;
    }

    [HarmonyPatch(typeof(WealthWatcher), nameof(WealthWatcher.ForceRecount))]
    private static class Patch_ReplicaWealthForceRecount
    {
        private static readonly AccessTools.FieldRef<WealthWatcher, Map> MapRef =
            AccessTools.FieldRefAccess<WealthWatcher, Map>("map");

        private static bool Prefix(WealthWatcher __instance)
        {
            if (!_hasSyncedWealth) return true;
            var map = MapRef(__instance);
            return map == null || !ReplicaClientManager.IsReplicaMap(map);
        }
    }
}
