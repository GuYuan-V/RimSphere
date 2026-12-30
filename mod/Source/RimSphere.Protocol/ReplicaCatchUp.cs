namespace RimSphere.Protocol;

/// <summary>Coalesce loading-time motion while retaining all ordered changes to the map.</summary>
public static class ReplicaCatchUp
{
    // A replacement snapshot supersedes positions and alerts, but cannot
    // include letters the host has dismissed since the first delivery.
    public static List<RemoteLetterDto> PendingMail(string settlement, MapSnapshotData? waiting,
        IEnumerable<RemoteLetterDto>? interrupted, IEnumerable<ReplicaDeltaBatchPacket> frames)
    {
        var pending = new List<RemoteLetterDto>();
        if (waiting != null && StringComparer.OrdinalIgnoreCase.Equals(waiting.SettlementKey, settlement))
            pending.AddRange(waiting.HostLetters);
        if (interrupted != null) pending.AddRange(interrupted);
        foreach (var frame in frames)
            if (frame.HasRightPanelSync && StringComparer.OrdinalIgnoreCase.Equals(frame.SettlementKey, settlement))
                pending.AddRange(frame.HostLetters);
        return pending.DistinctBy(l => l.Id).ToList();
    }

    public static ReplicaDeltaBatchPacket Merge(IEnumerable<ReplicaDeltaBatchPacket> frames) => Merge(frames, false);

    // Local playback can retain several decoded journal pages. Never encode
    // this aggregate as a single network frame.
    public static ReplicaDeltaBatchPacket MergeForPlayback(IEnumerable<ReplicaDeltaBatchPacket> frames) => Merge(frames, true);

    // Combine pending deltas while retaining ordered events.
    private static ReplicaDeltaBatchPacket Merge(IEnumerable<ReplicaDeltaBatchPacket> frames, bool playback)
    {
        ReplicaDeltaBatchPacket? merged = null;
        var pawns = new Dictionary<int, CompactPawnDelta>();
        var events = new List<MapDeltaEvent>();
        var roster = new List<MapDeltaEvent>();
        var receivedLetters = new HashSet<int>();
        var recent = new Queue<(int Tick, CombatVisualEvent Fx)>();
        foreach (var frame in frames)
        {
            if (merged == null || !StringComparer.OrdinalIgnoreCase.Equals(merged.SettlementKey, frame.SettlementKey) ||
                !StringComparer.OrdinalIgnoreCase.Equals(merged.TargetViewerId, frame.TargetViewerId))
            {
                merged = new() { SettlementKey = frame.SettlementKey, TargetViewerId = frame.TargetViewerId };
                pawns.Clear();
                events.Clear();
                roster.Clear();
                receivedLetters.Clear();
                recent.Clear();
            }
            merged.Sequence = frame.Sequence;
            merged.HostFrameMs = frame.HostFrameMs;
            merged.ReceivedAtMs = frame.ReceivedAtMs;
            merged.HostSimTime = frame.HostSimTime;
            if (frame.HasEnvSync || frame.HostTimeSpeed.HasValue) merged.HostTicksGame = frame.HostTicksGame;
            merged.HostTimeSpeed = frame.HostTimeSpeed ?? merged.HostTimeSpeed;
            if (frame.ColonyStatus is { } status)
            {
                merged.ColonyStatus = merged.ColonyStatus is { } prior ? status.WithPrevious(prior, playback) : status;
            }
            merged.Turrets = MergeTurrets(merged.Turrets, frame.Turrets);
            merged.Suppression = frame.Suppression ?? (frame.ColonyStatus?.Pawns?.Suppression != null ? null : merged.Suppression);
            merged.WorkProgress = frame.WorkProgress ?? merged.WorkProgress;
            if (frame.HasEnvSync)
            {
                merged.HasEnvSync = true;
                merged.HostGameStartAbsTick = frame.HostGameStartAbsTick;
                merged.HostOutdoorTemp = frame.HostOutdoorTemp;
                merged.HostWeatherDefName = frame.HostWeatherDefName;
            }
            if (frame.HasRightPanelSync)
            {
                // Targets use indices in this panel only. Keep all letters separately.
                events.RemoveAll(e => e.Kind == MapDeltaEventKind.AlertTarget);
                merged.HasRightPanelSync = true;
                merged.HostAlerts = frame.HostAlerts;
                // Keep all arrivals while loading. Only the active alert list
                // is a snapshot. The host may already have dismissed a letter.
                foreach (var letter in frame.HostLetters)
                    if (receivedLetters.Add(letter.Id)) merged.HostLetters.Add(letter);
            }
            if (frame.CustomDeltaBlob.Length > 0)
            {
                foreach (var ev in MapDeltaEvent.DecodeList(frame.CustomDeltaBlob))
                {
                    // Loading a map must not replay a backlog of sounds or attacks.
                    // Current sustained effects are refreshed after joining.
                    if (ReplicaCueBudget.IsCue(ev.Kind)) continue;
                    // A later departure invalidates the whole earlier membership
                    // snapshot. Replaying it would resurrect the departed animal.
                    if (ev.Kind == MapDeltaEventKind.AnimalRoster)
                    {
                        if (ev.Flags == 0) roster.Clear();
                        roster.Add(ev);
                        continue;
                    }
                    if (ev.Kind is MapDeltaEventKind.PawnSpawned or MapDeltaEventKind.PawnDespawned)
                    {
                        roster.Clear();
                        pawns.Remove(ev.ThingId);
                    }
                    events.Add(ev);
                }
            }
            foreach (var pawn in frame.PawnDeltas) pawns[pawn.ThingId] = pawn;
            foreach (var fx in frame.CombatVisuals)
            {
                if (recent.Count == CombatVisualEvent.MaxPerBatch) recent.Dequeue();
                recent.Enqueue((merged.HostTicksGame, fx));
            }
        }
        if (merged == null) throw new ArgumentException("No replica frames to merge.", nameof(frames));
        events.AddRange(roster);
        if (events.Count > 0) merged.CustomDeltaBlob = MapDeltaEvent.EncodeList(events);
        merged.PawnDeltas.AddRange(pawns.Values);
        // Preserve recent impacts across an empty movement frame, never replay a whole
        // firefight after loading or age a paused frame by wall clock time.
        foreach (var (tick, fx) in recent)
            if (fx.Aged(merged.HostTicksGame - tick) is { } current) merged.CombatVisuals.Add(current);
        return merged;
    }

    // A later frame can contain only turret B. Keep changes to turret A until
    // an actual full refresh replaces them, including a full empty refresh.
    private static ReplicaTurrets? MergeTurrets(ReplicaTurrets? first, ReplicaTurrets? next)
    {
        if (next == null) return first;
        if (first == null || next.Full) return next;
        var state = new ReplicaTurrets { Full = first.Full };
        var ids = next.Rows.Select(t => t.Id).ToHashSet();
        int chars = ReplicaTurrets.MaxChars - next.Rows.Sum(t => t.Chars);
        state.Rows.AddRange(next.Rows);
        foreach (var row in first.Rows)
        {
            if (ids.Contains(row.Id) || state.Rows.Count == ReplicaTurrets.MaxRows || row.Chars > chars) continue;
            state.Rows.Add(row);
            chars -= row.Chars;
        }
        return state;
    }
}
