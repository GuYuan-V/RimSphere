using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Synchronizes RimWorld 1.7 visual environment grids (GasGrid: BlindSmoke/ToxGas/RotStink/DeadlifeDust,
/// SnowGrid, SandGrid, PollutionGrid) and active GameConditions (ToxicFallout, Eclipse, VolcanicWinter, etc.)
/// using quantized diffs, fast ~0.25s gas probes, and direct client writes (no sim tick or gameplay side effects).
/// </summary>
internal static class ReplicaEnvironmentSync
{
    private static readonly AccessTools.FieldRef<GasGrid, uint[]> GasDensityRef =
        AccessTools.FieldRefAccess<GasGrid, uint[]>("gasDensity");
    private static readonly AccessTools.FieldRef<GasGrid, bool> AnyGasEverAddedRef =
        AccessTools.FieldRefAccess<GasGrid, bool>("anyGasEverAdded");
    private static readonly AccessTools.FieldRef<GameConditionManager, List<GameCondition>> ActiveConditionsRef =
        AccessTools.FieldRefAccess<GameConditionManager, List<GameCondition>>("activeConditions");
    private static readonly System.Reflection.MethodInfo? RecalcAlwaysDarkMethod =
        AccessTools.Method(typeof(GameConditionManager), "RecalcAlwaysDark");

    private sealed class HostState
    {
        public bool Initialized;
        public uint[] SentGas = [];
        public byte[] SentSnow = [];
        public byte[] SentSand = [];
        public byte[] SentPollution = [];
        public List<ReplicaGameCondition> SentConditions = [];
        public bool HadGas;
        public bool HadSnow;
        public bool HadSand;
        public bool HadPollution;
        public float NextFastGasProbe;
        public float NextSlowCheck;
    }

    private static readonly ConditionalWeakTable<Map, HostState> HostStates = new();
    private static readonly List<GameCondition> TempConditions = [];

    /// <summary>
    /// Quantize each 8-bit gas channel into 16 visual levels (0 stays 0) so diffusion ticks don't churn
    /// every second while new gas clouds and full dissipations propagate cleanly.
    /// </summary>
    internal static uint QuantizeGas(uint packed)
    {
        if (packed == 0) return 0;
        uint r = 0;
        for (int shift = 0; shift < 32; shift += 8)
        {
            uint b = (packed >> shift) & 0xFFu;
            if (b != 0) r |= ((b & 0xF0u) | 0x0Fu) << shift;
        }
        return r;
    }

    private static byte QuantizeDepth(float depth) =>
        depth <= 0.001f ? (byte)0 : (byte)Math.Clamp((int)MathF.Ceiling(depth * 15f), 1, 15);

    public static void Clear()
    {
        TempConditions.Clear();
    }

    public static void ResetHostMap(Map? map)
    {
        if (map != null)
            HostStates.Remove(map);
    }

    public static bool HasPendingGasChange(Map map, float now)
    {
        if (map == null || map.Disposed || ReplicaClientManager.IsReplicaMap(map) || map.gasGrid == null)
            return false;
        if (!HostStates.TryGetValue(map, out var state) || !state.Initialized)
            return false;
        if (now < state.NextFastGasProbe)
            return false;
        state.NextFastGasProbe = now + 0.25f;

        if (!AnyGasEverAddedRef(map.gasGrid) && !state.HadGas)
            return false;

        uint[] raw = GasDensityRef(map.gasGrid);
        int n = Math.Min(raw.Length, state.SentGas.Length);
        for (int i = 0; i < n; i++)
        {
            if (QuantizeGas(raw[i]) != state.SentGas[i])
                return true;
        }
        return false;
    }

    public static ReplicaEnvironment? Capture(Map map, bool initial)
    {
        if (map == null || map.Disposed || ReplicaClientManager.IsReplicaMap(map))
            return null;

        int n = map.cellIndices.NumGridCells;
        if (n <= 0 || n > ReplicaEnvironment.MaxCells)
            return null;

        var state = HostStates.GetValue(map, static _ => new HostState());
        float now = Time.realtimeSinceStartup;

        if (initial)
        {
            bool seedState = !state.Initialized;
            if (seedState)
            {
                state.SentGas = new uint[n];
                state.SentSnow = new byte[n];
                state.SentSand = new byte[n];
                state.SentPollution = new byte[(n + 7) >> 3];
                state.NextSlowCheck = now + 2.0f;
                state.NextFastGasProbe = now + 0.25f;
            }

            var env = new ReplicaEnvironment();

            // Gas
            if (map.gasGrid != null && AnyGasEverAddedRef(map.gasGrid))
            {
                uint[] raw = GasDensityRef(map.gasGrid);
                int count = Math.Min(raw.Length, n);
                bool any = false;
                for (int i = 0; i < count && env.GasCells.Count < ReplicaEnvironment.MaxGasFull; i++)
                {
                    uint q = QuantizeGas(raw[i]);
                    if (q != 0)
                    {
                        env.GasCells.Add(new GasCell(i, q));
                        if (seedState) state.SentGas[i] = q;
                        any = true;
                    }
                }
                if (any)
                {
                    env.Flags |= ReplicaEnvironmentFlags.GasFull;
                    if (seedState) state.HadGas = true;
                }
            }

            // Snow
            if (map.snowGrid != null && map.snowGrid.TotalDepth > 0.01f)
            {
                byte[] grid = new byte[n];
                bool any = false;
                for (int i = 0; i < n; i++)
                {
                    byte q = QuantizeDepth(map.snowGrid.GetDepth(map.cellIndices.IndexToCell(i)));
                    if (q != 0) { grid[i] = q; any = true; }
                    if (seedState) state.SentSnow[i] = q;
                }
                if (any)
                {
                    env.SnowFullGrid = grid;
                    env.Flags |= ReplicaEnvironmentFlags.SnowFull;
                    if (seedState) state.HadSnow = true;
                }
            }

            // Sand (Odyssey)
            if (ModsConfig.OdysseyActive && map.sandGrid != null && map.sandGrid.TotalDepth > 0.01f)
            {
                byte[] grid = new byte[n];
                bool any = false;
                for (int i = 0; i < n; i++)
                {
                    byte q = QuantizeDepth(map.sandGrid.GetDepth(map.cellIndices.IndexToCell(i)));
                    if (q != 0) { grid[i] = q; any = true; }
                    if (seedState) state.SentSand[i] = q;
                }
                if (any)
                {
                    env.SandFullGrid = grid;
                    env.Flags |= ReplicaEnvironmentFlags.SandFull;
                    if (seedState) state.HadSand = true;
                }
            }

            // Pollution
            if (ModsConfig.BiotechActive && map.pollutionGrid != null && map.pollutionGrid.TotalPollution > 0)
            {
                byte[] mask = new byte[(n + 7) >> 3];
                bool any = false;
                for (int i = 0; i < n; i++)
                {
                    if (!map.pollutionGrid.IsPolluted(map.cellIndices.IndexToCell(i))) continue;
                    byte bit = (byte)(1 << (i & 7));
                    mask[i >> 3] |= bit;
                    if (seedState) state.SentPollution[i >> 3] |= bit;
                    any = true;
                }
                if (any)
                {
                    env.PollutionFullMask = mask;
                    env.Flags |= ReplicaEnvironmentFlags.PollutionFull;
                    if (seedState) state.HadPollution = true;
                }
            }

            // GameConditions
            var conds = ReadConditions(map);
            if (conds.Count > 0)
            {
                env.Conditions.AddRange(conds);
                env.Flags2 |= ReplicaEnvironmentFlags2.HasConditions;
            }
            if (seedState)
            {
                state.SentConditions = conds;
                state.Initialized = true;
            }

            return env.IsEmpty ? null : env;
        }

        // Live delta capture
        if (!state.Initialized || state.SentGas.Length != n)
        {
            state.SentGas = new uint[n];
            state.SentSnow = new byte[n];
            state.SentSand = new byte[n];
            state.SentPollution = new byte[(n + 7) >> 3];
            state.SentConditions = [];
            state.HadGas = state.HadSnow = state.HadSand = state.HadPollution = false;
            state.NextSlowCheck = 0f;
            state.Initialized = true;
        }

        var delta = new ReplicaEnvironment();

        // 1. Gas (always diffed on env sync; fast 0.25s probe accelerates gas arrival)
        if (map.gasGrid != null && (AnyGasEverAddedRef(map.gasGrid) || state.HadGas))
        {
            uint[] raw = GasDensityRef(map.gasGrid);
            int count = Math.Min(raw.Length, n);
            bool anyRemaining = false;
            bool overflow = false;
            for (int i = 0; i < count; i++)
            {
                uint q = QuantizeGas(raw[i]);
                if (q != 0) anyRemaining = true;
                if (q == state.SentGas[i]) continue;
                if (delta.GasCells.Count < ReplicaEnvironment.MaxGasDelta)
                {
                    delta.GasCells.Add(new GasCell(i, q));
                    state.SentGas[i] = q;
                }
                else
                {
                    overflow = true;
                    anyRemaining = true;
                }
            }
            if (delta.GasCells.Count > 0)
                delta.Flags |= ReplicaEnvironmentFlags.GasDelta;
            state.HadGas = anyRemaining || overflow;
        }

        // 2. GameConditions (tiny list, checked every pulse)
        var curConds = ReadConditions(map);
        if (!SameConditions(state.SentConditions, curConds))
        {
            delta.Conditions.AddRange(curConds);
            delta.Flags2 |= ReplicaEnvironmentFlags2.HasConditions;
            state.SentConditions = curConds;
        }

        // 3. Slow-changing grids every 2.0s
        if (now >= state.NextSlowCheck)
        {
            state.NextSlowCheck = now + 2.0f;

            if (map.snowGrid != null && (map.snowGrid.TotalDepth > 0.01f || state.HadSnow))
            {
                bool any = false, overflow = false;
                for (int i = 0; i < n; i++)
                {
                    byte q = QuantizeDepth(map.snowGrid.GetDepth(map.cellIndices.IndexToCell(i)));
                    if (q != 0) any = true;
                    if (q == state.SentSnow[i]) continue;
                    if (delta.SnowDeltas.Count < ReplicaEnvironment.MaxDepthDelta)
                    {
                        delta.SnowDeltas.Add(new DepthCell(i, q));
                        state.SentSnow[i] = q;
                    }
                    else { overflow = true; any = true; }
                }
                if (delta.SnowDeltas.Count > 0)
                    delta.Flags |= ReplicaEnvironmentFlags.SnowDelta;
                state.HadSnow = any || overflow;
            }

            if (ModsConfig.OdysseyActive && map.sandGrid != null && (map.sandGrid.TotalDepth > 0.01f || state.HadSand))
            {
                bool any = false, overflow = false;
                for (int i = 0; i < n; i++)
                {
                    byte q = QuantizeDepth(map.sandGrid.GetDepth(map.cellIndices.IndexToCell(i)));
                    if (q != 0) any = true;
                    if (q == state.SentSand[i]) continue;
                    if (delta.SandDeltas.Count < ReplicaEnvironment.MaxDepthDelta)
                    {
                        delta.SandDeltas.Add(new DepthCell(i, q));
                        state.SentSand[i] = q;
                    }
                    else { overflow = true; any = true; }
                }
                if (delta.SandDeltas.Count > 0)
                    delta.Flags |= ReplicaEnvironmentFlags.SandDelta;
                state.HadSand = any || overflow;
            }

            if (ModsConfig.BiotechActive && map.pollutionGrid != null && (map.pollutionGrid.TotalPollution > 0 || state.HadPollution))
            {
                bool any = false, overflow = false;
                for (int i = 0; i < n; i++)
                {
                    bool pol = map.pollutionGrid.IsPolluted(map.cellIndices.IndexToCell(i));
                    if (pol) any = true;
                    byte bit = (byte)(1 << (i & 7));
                    bool prev = (state.SentPollution[i >> 3] & bit) != 0;
                    if (pol == prev) continue;
                    if (delta.PollutionDeltas.Count < ReplicaEnvironment.MaxPollutionDelta)
                    {
                        delta.PollutionDeltas.Add(new PollutionCell(i, pol));
                        if (pol) state.SentPollution[i >> 3] |= bit;
                        else state.SentPollution[i >> 3] &= (byte)~bit;
                    }
                    else { overflow = true; any = true; }
                }
                if (delta.PollutionDeltas.Count > 0)
                    delta.Flags |= ReplicaEnvironmentFlags.PollutionDelta;
                state.HadPollution = any || overflow;
            }
        }

        return delta.IsEmpty ? null : delta;
    }

    public static void Apply(Map map, ReplicaEnvironment? env)
    {
        if (env == null || env.IsEmpty || map == null || map.Disposed || !ReplicaClientManager.IsReplicaMap(map))
            return;

        int n = map.cellIndices.NumGridCells;

        // 1. Gas
        bool gasFull = (env.Flags & ReplicaEnvironmentFlags.GasFull) != 0;
        bool gasDelta = (env.Flags & ReplicaEnvironmentFlags.GasDelta) != 0;
        if ((gasFull || gasDelta) && map.gasGrid != null)
        {
            if (gasFull && AnyGasEverAddedRef(map.gasGrid))
            {
                uint[] existing = GasDensityRef(map.gasGrid);
                int count = Math.Min(existing.Length, n);
                for (int i = 0; i < count; i++)
                {
                    if (existing[i] == 0) continue;
                    map.gasGrid.SetDirect(i, 0u);
                    map.mapDrawer.MapMeshDirty(map.cellIndices.IndexToCell(i), MapMeshFlagDefOf.Gas);
                }
            }

            bool anyNonZero = false;
            foreach (var gc in env.GasCells)
            {
                if ((uint)gc.Cell >= (uint)n) continue;
                uint prev = map.gasGrid.GetDirect(gc.Cell);
                if (prev != gc.Packed)
                {
                    map.gasGrid.SetDirect(gc.Cell, gc.Packed);
                    map.mapDrawer.MapMeshDirty(map.cellIndices.IndexToCell(gc.Cell), MapMeshFlagDefOf.Gas);
                }
                if (gc.Packed != 0) anyNonZero = true;
            }
            if (anyNonZero)
                AnyGasEverAddedRef(map.gasGrid) = true;
        }

        // 2. Snow
        if ((env.Flags & ReplicaEnvironmentFlags.SnowFull) != 0 && map.snowGrid != null && env.SnowFullGrid.Length == n)
        {
            for (int i = 0; i < n; i++)
            {
                IntVec3 c = map.cellIndices.IndexToCell(i);
                float target = env.SnowFullGrid[i] / 15f;
                if (MathF.Abs(map.snowGrid.GetDepth(c) - target) > 0.02f)
                    map.snowGrid.SetDepth(c, target);
            }
        }
        else if ((env.Flags & ReplicaEnvironmentFlags.SnowDelta) != 0 && map.snowGrid != null)
        {
            foreach (var dc in env.SnowDeltas)
            {
                if ((uint)dc.Cell >= (uint)n) continue;
                IntVec3 c = map.cellIndices.IndexToCell(dc.Cell);
                map.snowGrid.SetDepth(c, dc.Level / 15f);
            }
        }

        // 3. Sand (Odyssey)
        if (ModsConfig.OdysseyActive && map.sandGrid != null)
        {
            if ((env.Flags & ReplicaEnvironmentFlags.SandFull) != 0 && env.SandFullGrid.Length == n)
            {
                for (int i = 0; i < n; i++)
                {
                    IntVec3 c = map.cellIndices.IndexToCell(i);
                    float target = env.SandFullGrid[i] / 15f;
                    if (MathF.Abs(map.sandGrid.GetDepth(c) - target) > 0.02f)
                        map.sandGrid.SetDepth(c, target);
                }
            }
            else if ((env.Flags & ReplicaEnvironmentFlags.SandDelta) != 0)
            {
                foreach (var dc in env.SandDeltas)
                {
                    if ((uint)dc.Cell >= (uint)n) continue;
                    IntVec3 c = map.cellIndices.IndexToCell(dc.Cell);
                    map.sandGrid.SetDepth(c, dc.Level / 15f);
                }
            }
        }

        // 4. Pollution
        if (ModsConfig.BiotechActive && map.pollutionGrid != null)
        {
            if ((env.Flags & ReplicaEnvironmentFlags.PollutionFull) != 0 && env.PollutionFullMask.Length == ((n + 7) >> 3))
            {
                for (int i = 0; i < n; i++)
                {
                    bool target = (env.PollutionFullMask[i >> 3] & (1 << (i & 7))) != 0;
                    IntVec3 c = map.cellIndices.IndexToCell(i);
                    if (map.pollutionGrid.IsPolluted(c) != target)
                        map.pollutionGrid.SetPolluted(c, target, silent: true);
                }
            }
            else if ((env.Flags & ReplicaEnvironmentFlags.PollutionDelta) != 0)
            {
                foreach (var pc in env.PollutionDeltas)
                {
                    if ((uint)pc.Cell >= (uint)n) continue;
                    IntVec3 c = map.cellIndices.IndexToCell(pc.Cell);
                    if (map.pollutionGrid.IsPolluted(c) != pc.Polluted)
                        map.pollutionGrid.SetPolluted(c, pc.Polluted, silent: true);
                }
            }
        }

        // 5. GameConditions (direct activeConditions reconciliation — never call Init() or End())
        if ((env.Flags2 & ReplicaEnvironmentFlags2.HasConditions) != 0 && map.gameConditionManager != null)
        {
            ApplyConditions(map, env.Conditions);
        }
    }

    private static List<ReplicaGameCondition> ReadConditions(Map map)
    {
        var list = new List<ReplicaGameCondition>();
        if (map.gameConditionManager == null) return list;
        TempConditions.Clear();
        map.gameConditionManager.GetAllGameConditionsAffectingMap(map, TempConditions);
        foreach (var gc in TempConditions)
        {
            if (gc?.def == null || string.IsNullOrEmpty(gc.def.defName)) continue;
            if (list.Count >= ReplicaEnvironment.MaxConditions) break;
            int ticksLeft = gc.Permanent ? 0 : Math.Max(0, gc.TicksLeft);
            // Bucket duration to ~1 in-game hour (2500 ticks) to prevent spam every second.
            int bucketed = gc.Permanent ? 0 : ((ticksLeft + 2499) / 2500) * 2500;
            list.Add(new ReplicaGameCondition(gc.def.defName, bucketed, gc.Permanent));
        }
        TempConditions.Clear();
        list.Sort((a, b) => string.Compare(a.DefName, b.DefName, StringComparison.Ordinal));
        return list;
    }

    private static bool SameConditions(List<ReplicaGameCondition> a, List<ReplicaGameCondition> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private static void ApplyConditions(Map map, List<ReplicaGameCondition> desired)
    {
        var mgr = map.gameConditionManager;
        var active = ActiveConditionsRef(mgr);
        var byDef = new Dictionary<string, ReplicaGameCondition>(StringComparer.Ordinal);
        foreach (var d in desired) byDef[d.DefName] = d;

        active.RemoveAll(c => c?.def == null || !byDef.ContainsKey(c.def.defName));

        int nowTick = Find.TickManager?.TicksGame ?? 0;
        var existingByDef = new Dictionary<string, GameCondition>(StringComparer.Ordinal);
        foreach (var c in active)
            if (c?.def != null) existingByDef[c.def.defName] = c;

        foreach (var target in desired)
        {
            if (existingByDef.TryGetValue(target.DefName, out var existing))
            {
                existing.Permanent = target.Permanent;
                existing.startTick = nowTick;
                existing.Duration = Math.Max(1, target.TicksLeft);
                existing.suppressEndMessage = true;
                continue;
            }

            var def = DefDatabase<GameConditionDef>.GetNamedSilentFail(target.DefName);
            if (def == null) continue;
            try
            {
                var created = GameConditionMaker.MakeCondition(def, Math.Max(1, target.TicksLeft));
                created.gameConditionManager = mgr;
                created.Permanent = target.Permanent;
                created.suppressEndMessage = true;
                created.startTick = nowTick;
                active.Add(created);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 无法在镜像地图同步天象 {target.DefName}：{ex.Message}", 509611 + target.DefName.GetHashCode());
            }
        }

        try { RecalcAlwaysDarkMethod?.Invoke(mgr, null); } catch { }
        try { map.skyManager?.SkyManagerUpdate(); } catch { }
    }
}
