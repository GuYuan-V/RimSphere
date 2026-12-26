using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;
using static RimSphere.Protocol.ReplicaWorkSchedule;

namespace RimSphere.Client.Replica;

/// <summary>Mirror data into the native Work and Schedule tables. Only UI edits travel upstream.</summary>
[HarmonyPatch]
internal static class ReplicaWorkScheduleSync
{
    // GetPriority masks all nonzero priorities as 3 in checkbox mode. Preserve the underlying values.
    private static readonly AccessTools.FieldRef<Pawn_WorkSettings, DefMap<WorkTypeDef, int>> RawPriorities =
        AccessTools.FieldRefAccess<Pawn_WorkSettings, DefMap<WorkTypeDef, int>>("priorities");
    private static readonly Dictionary<int, Row> RowsByPawn = new();
    private static WorkTypeDef?[] _work = [];
    private static TimeAssignmentDef?[] _times = [];
    private static bool _manual;
    private static Map? _map;

    public static ReplicaWorkSchedule Capture(Map map)
    {
        var snapshot = new ReplicaWorkSchedule { ManualPriorities = Current.Game.playSettings.useWorkPriorities };
        var work = DefDatabase<WorkTypeDef>.AllDefsListForReading.Where(w => w.visible).Take(MaxWorkTypes).ToArray();
        snapshot.WorkDefs.AddRange(work.Select(w => w.defName));
        var times = DefDatabase<TimeAssignmentDef>.AllDefsListForReading.Take(Unavailable).ToArray();
        snapshot.TimeDefs.AddRange(times.Select(t => t.defName));
        foreach (Pawn pawn in map.mapPawns.FreeColonistsSpawned)
        {
            if (pawn.DevelopmentalStage.Baby()) continue;
            var priorities = new byte[work.Length];
            var raw = pawn.workSettings?.EverWork == true ? RawPriorities(pawn.workSettings) : null;
            for (int i = 0; i < work.Length; i++)
                priorities[i] = raw == null || pawn.WorkTypeIsDisabled(work[i])
                    ? Unavailable : (byte)Math.Clamp(raw[work[i]], 0, Unavailable - 1);
            var hours = new byte[HoursPerDay];
            for (int h = 0; h < hours.Length; h++)
            {
                int id = pawn.timetable?.times?.Count == HoursPerDay ? Array.IndexOf(times, pawn.timetable.times[h]) : -1;
                hours[h] = id < 0 ? Unavailable : (byte)id;
            }
            snapshot.Rows.Add(new(pawn.thingIDNumber, RemoteControlHost.IsPawnLockedToHost(pawn.thingIDNumber),
                priorities, hours));
            if (snapshot.Rows.Count == MaxPawns) break;
        }
        return snapshot;
    }

    public static void Apply(Map map, ReplicaWorkSchedule? state)
    {
        if (state == null || !ReplicaClientManager.IsReplicaMap(map)) return;
        _map = map;
        _manual = state.ManualPriorities;
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica) Current.Game.playSettings.useWorkPriorities = _manual;
        _work = state.WorkDefs.Select(name => DefDatabase<WorkTypeDef>.GetNamedSilentFail(name)).ToArray();
        _times = state.TimeDefs.Select(name => DefDatabase<TimeAssignmentDef>.GetNamedSilentFail(name)).ToArray();
        RowsByPawn.Clear();
        foreach (var row in state.Rows) RowsByPawn[row.PawnId] = row;
        foreach (Pawn pawn in map.mapPawns.FreeColonistsSpawned)
            if (ReplicaClientManager.TryGetPuppetState(pawn, out var puppet)) Bind(puppet);
    }

    public static void Bind(ReplicaClientManager.PuppetVisualState state)
    {
        Pawn pawn = state.LocalPawn;
        if (pawn.Map != _map || !RowsByPawn.TryGetValue(state.RemoteThingId, out var row)) return;
        state.LockedToHost = row.Locked;
        if (row.Priorities.Any(p => p != Unavailable))
        {
            pawn.workSettings ??= new Pawn_WorkSettings(pawn);
            // Avoid SetPriority's job cancellation side effects on the frozen replica.
            ref var raw = ref RawPriorities(pawn.workSettings);
            raw ??= new DefMap<WorkTypeDef, int>();
            for (int i = 0; i < _work.Length; i++)
                if (_work[i] is { } def) raw[def] = row.Priorities[i] == Unavailable ? 0 : row.Priorities[i];
        }
        if (row.Hours.Any(t => t != Unavailable))
        {
            if (pawn.timetable?.times?.Count != HoursPerDay) pawn.timetable = new Pawn_TimetableTracker(pawn);
            for (int h = 0; h < HoursPerDay; h++)
                if (row.Hours[h] != Unavailable && _times[row.Hours[h]] is { } def)
                    pawn.timetable.times[h] = def;
        }
    }

    public static void Clear()
    {
        _map = null;
        _manual = false;
        RowsByPawn.Clear();
        _work = [];
        _times = [];
    }

    // Clipboard paste writes timetable.times directly. Inspect the finished native UI operation
    // instead of hooking tracker setters, which would also fire during load and reconciliation.
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.DeclaredMethod(typeof(MainTabWindow_Work), nameof(MainTabWindow_Work.DoWindowContents));
        yield return AccessTools.DeclaredMethod(typeof(MainTabWindow_Schedule), nameof(MainTabWindow_Schedule.DoWindowContents));
    }

    private readonly record struct PanelScope(bool CheckInput, bool IsWork, bool Restore, bool SavedMode);

    private static void Prefix(MainTabWindow_PawnTable __instance, out PanelScope __state)
    {
        __state = default;
        if (_map == null || _map != Find.CurrentMap || _map != ReplicaClientManager.ActiveMap) return;
        bool work = __instance is MainTabWindow_Work;
        bool input = Event.current.rawType is EventType.MouseDown or EventType.MouseUp or EventType.MouseDrag
            or EventType.KeyDown || (!work && Input.GetMouseButton(0));
        // A player visiting a replica from an independent save keeps their own global preference.
        __state = new(input, work, work && !ReplicaClientManager.ShouldIsolatePureCoopReplica,
            Current.Game.playSettings.useWorkPriorities);
        if (work) Current.Game.playSettings.useWorkPriorities = _manual;
    }

    private static void Finalizer(PanelScope __state)
    {
        if (__state.Restore && Current.Game != null) Current.Game.playSettings.useWorkPriorities = __state.SavedMode;
    }

    private static void Postfix(PanelScope __state)
    {
        if (!__state.CheckInput || _map == null || _map != ReplicaClientManager.ActiveMap) return;
        bool allowed = RimSphereRuntime.IsConnected && !string.IsNullOrEmpty(ReplicaClientManager.ActiveSettlementKey)
            && (ReplicaClientManager.CurrentPermissions & ColonyPermissionFlags.ManageLogistics) != 0;
        if (__state.IsWork && _manual != Current.Game.playSettings.useWorkPriorities)
        {
            if (allowed)
            {
                _manual = Current.Game.playSettings.useWorkPriorities;
                Send(ChangeMode, 0, string.Empty, 0, _manual);
            }
            else Current.Game.playSettings.useWorkPriorities = _manual;
        }
        foreach (Pawn pawn in _map.mapPawns.FreeColonistsSpawned)
        {
            if (!ReplicaClientManager.TryGetPuppetState(pawn, out var puppet) ||
                !RowsByPawn.TryGetValue(puppet.RemoteThingId, out var row)) continue;
            bool edit = allowed && !row.Locked && !puppet.LockedToHost;
            if (__state.IsWork)
            {
                if (pawn.workSettings?.EverWork != true) continue;
                var raw = RawPriorities(pawn.workSettings);
                for (int i = 0; i < _work.Length; i++)
                {
                    if (_work[i] is not { } def || row.Priorities[i] == Unavailable) continue;
                    int next = raw[def];
                    if (next == row.Priorities[i]) continue;
                    if (!edit || next is < 0 or > Pawn_WorkSettings.LowestPriority)
                    {
                        raw[def] = row.Priorities[i];
                        continue;
                    }
                    Send(ChangePriority, row.PawnId, def.defName, next);
                    row.Priorities[i] = (byte)next;
                }
            }
            else if (pawn.timetable?.times?.Count == HoursPerDay)
            {
                Dictionary<byte, int>? changed = null;
                for (int h = 0; h < HoursPerDay; h++)
                {
                    byte old = row.Hours[h];
                    if (old == Unavailable || _times[old] is not { } original || pawn.timetable.times[h] == original)
                        continue;
                    int next = Array.IndexOf(_times, pawn.timetable.times[h]);
                    if (!edit || next < 0 || _times[next] == null)
                    {
                        pawn.timetable.times[h] = original;
                        continue;
                    }
                    changed ??= new();
                    row.Hours[h] = (byte)next;
                    changed[(byte)next] = changed.GetValueOrDefault((byte)next) | (1 << h);
                }
                if (changed != null)
                    foreach (var (index, mask) in changed) Send(ChangeHours, row.PawnId, _times[index]!.defName, mask);
            }
        }
    }

    private static void Send(string action, int pawnId, string def, int value, bool flag = false) =>
        RimSphereRuntime.Transport.Send(new RemoteLogisticsMutatePacket
        {
            SettlementKey = ReplicaClientManager.ActiveSettlementKey, Kind = LogisticsKind.WorkPriorities,
            Action = action, PawnId = pawnId, DefName = def, IntValue = value, BoolFlag = flag
        });

    // The server checks ManageLogistics / ControlHostPawns and stamps the sender before forwarding.
    public static bool TryHandleHostMutation(RemoteLogisticsMutatePacket mut)
    {
        if (mut.Kind != LogisticsKind.WorkPriorities ||
            mut.Action is not (ChangeMode or ChangePriority or ChangeHours)) return false;
        try
        {
            if (Current.Game == null || ReplicaClientManager.ShouldIsolatePureCoopReplica ||
                string.IsNullOrEmpty(mut.SenderPlayerId) || string.IsNullOrEmpty(mut.SettlementKey) ||
                !string.Equals(Current.Game.GetComponent<RimSphereGameComponent>()?.SettlementKey,
                    mut.SettlementKey, StringComparison.OrdinalIgnoreCase)) return true;
            var map = ReplicaHostSampler.ResolveHostedMap(mut.SettlementKey);
            if (map == null || map.Disposed || !map.IsPlayerHome || ReplicaClientManager.IsReplicaMap(map)) return true;
            ReplicaHostSampler.RequestPanelRefresh(map);
            if (mut.Action == ChangeMode)
            {
                if (Current.Game.playSettings.useWorkPriorities == mut.BoolFlag) return true;
                Current.Game.playSettings.useWorkPriorities = mut.BoolFlag;
                foreach (Pawn p in PawnsFinder.AllMapsWorldAndTemporary_Alive)
                    if (p.Faction == Faction.OfPlayer) p.workSettings?.Notify_UseWorkPrioritiesChanged();
                return true;
            }
            if (RemoteControlHost.IsPawnLockedToHost(mut.PawnId) || string.IsNullOrEmpty(mut.DefName)) return true;
            Pawn? pawn = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.thingIDNumber == mut.PawnId);
            if (pawn == null || pawn.DevelopmentalStage.Baby()) return true;
            if (mut.Action == ChangePriority)
            {
                var work = DefDatabase<WorkTypeDef>.GetNamedSilentFail(mut.DefName);
                if (work?.visible == true && pawn.workSettings?.EverWork == true && !pawn.WorkTypeIsDisabled(work)
                    && mut.IntValue is >= 0 and <= Pawn_WorkSettings.LowestPriority)
                    pawn.workSettings.SetPriority(work, mut.IntValue);
            }
            else if (mut.IntValue > 0 && mut.IntValue < (1 << HoursPerDay) &&
                     pawn.timetable?.times?.Count == HoursPerDay &&
                     DefDatabase<TimeAssignmentDef>.GetNamedSilentFail(mut.DefName) is { } assignment)
            {
                for (int h = 0; h < HoursPerDay; h++)
                    if ((mut.IntValue & (1 << h)) != 0) pawn.timetable.SetAssignment(h, assignment);
            }
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 工作和作息修改失败：{ex}", 507720); }
        return true;
    }
}
