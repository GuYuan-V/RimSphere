using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimSphere.Client.Replica;

// One publisher per streamed map. Selection heartbeats renew the watch, not
// the path. Never consume a node, request a path, or assign a puppet a job.
internal sealed class ReplicaSelectionRoutes
{
    private sealed record Watch(HashSet<int> Ids, long Until);
    private sealed record Sent(PawnPath Path, int Count, IntVec3 First, IntVec3 Last, int Destination, long Refresh);
    private readonly Dictionary<string, Watch> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, Sent> _sent = new();
    private readonly HashSet<int> _wanted = new();
    private long _rebuild = long.MaxValue;

    internal void Select(CoopSelectionPacket packet, long now)
    {
        var ids = new HashSet<int>();
        _watchers.TryGetValue(packet.SenderId, out var old);
        foreach (var target in packet.Targets)
        {
            if (target.Kind != SelectionKind.Thing) continue;
            ids.Add(target.ThingId);
            if (old == null || old.Until <= now || !old.Ids.Contains(target.ThingId))
                _sent.Remove(target.ThingId);
        }
        if (ids.Count > 0) _watchers[packet.SenderId] = new(ids, now + 4500);
        else _watchers.Remove(packet.SenderId);
        _rebuild = 0;
    }

    internal void Forget(string id)
    {
        if (_watchers.Remove(id)) _rebuild = 0;
    }

    internal void Refresh(long now)
    {
        if (_rebuild > now) return;
        _rebuild = long.MaxValue;
        _wanted.Clear();
        foreach (var (id, watch) in _watchers)
        {
            if (watch.Until <= now) { _watchers.Remove(id); continue; }
            _rebuild = Math.Min(_rebuild, watch.Until);
            _wanted.UnionWith(watch.Ids);
        }
        foreach (var id in _sent.Keys)
            if (!_wanted.Contains(id)) _sent.Remove(id);
    }

    internal bool IsSelected(int id) => _wanted.Contains(id);

    internal bool Capture(Pawn pawn, int destination, byte flags, long now, List<MapDeltaEvent> events)
    {
        int id = pawn.thingIDNumber;
        if (_wanted.Count == 0 || !_wanted.Contains(id)) return false;
        try
        {
            if ((flags & 14) == 8 && pawn.IsPlayerControlled &&
                pawn.pather?.curPath is { Found: true, NodesLeftCount: > 0 } path &&
                path.NodesLeftCount <= path.NodesReversed.Count && !pawn.pather.curPathJobIsStale)
            {
                // RimWorld consumes the head of this same reversed list while walking.
                if (_sent.TryGetValue(id, out var old) && old.Path == path &&
                    old.Count == path.NodesReversed.Count && old.First == path.FirstNode &&
                    old.Last == path.LastNode && old.Destination == destination && now < old.Refresh)
                    return false;
                if (Encode(path, id, destination) is { } route)
                {
                    events.Add(route);
                    _sent[id] = new(path, path.NodesReversed.Count, path.FirstNode, path.LastNode,
                        destination, now + 12000);
                    return true;
                }
            }
        }
        catch (Exception)
        {
            // A custom path follower can invalidate its nodes. Retain normal movement.
        }
        if (!_sent.Remove(id)) return false;
        events.Add(new() { Kind = MapDeltaEventKind.PawnSelectionPath, ThingId = id });
        return true;
    }

    private static MapDeltaEvent? Encode(PawnPath path, int id, int destination)
    {
        int count = Math.Min(path.NodesLeftCount, ReplicaSelectionPath.MaxNodes);
        var first = path.Peek(0);
        var previous = first;
        Span<char> steps = stackalloc char[count - 1];
        for (int i = 1; i < count; i++)
        {
            var point = path.Peek(i);
            char step = ReplicaSelectionPath.Step(point.x - previous.x, point.z - previous.z);
            if (step == 0) return null;
            steps[i - 1] = step;
            previous = point;
        }
        return new()
        {
            Kind = MapDeltaEventKind.PawnSelectionPath, ThingId = id, Flags = 1,
            CellX = checked((ushort)first.x), CellZ = checked((ushort)first.z),
            IntValue = destination, Label = new string(steps)
        };
    }
}

// The local job tracker can retain the snapshot's current job indefinitely.
// A positioning mod can also draw a line from a locally queued order even
// when the host has already cancelled it. Only suppress these two native
// line sources for puppets. Leave normal selection and mod overlays intact.
[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.DrawLinesBetweenTargets))]
internal static class Patch_ReplicaLocalJobLines
{
    private static bool Prefix(Pawn ___pawn) =>
        !ReplicaClientManager.TryGetPuppetState(___pawn, out _);
}

[HarmonyPatch(typeof(PawnPath), nameof(PawnPath.DrawPath))]
internal static class Patch_ReplicaLocalPath
{
    private static bool Prefix(Pawn __0) => __0 == null || !ReplicaClientManager.TryGetPuppetState(__0, out _);
}

// Vanilla calls this once per selected pawn. Use the same material, elevation
// and start position as PawnPath.DrawPath, without populating a local pather.
[HarmonyPatch(typeof(Pawn), nameof(Pawn.DrawExtraSelectionOverlays))]
internal static class Patch_ReplicaSelectionPath
{
    public static void Postfix(Pawn __instance)
    {
        if (!ReplicaClientManager.TryGetPuppetState(__instance, out var state) ||
            !__instance.Spawned || __instance.Map != Find.CurrentMap ||
            __instance.Faction != Faction.OfPlayer || (state.Flags & 14) != 8) return;
        Vector3 start = __instance.DrawPos;
        var cells = state.SelectionPath.Remaining(start.x, start.z, RimSphereMod.Settings.ShowSelectedPaths);
        if (cells.IsEmpty) return;
        // A teleport or a delayed reroute must not draw a chord across the map.
        if (Math.Abs(cells[0].X + .5f - start.x) > 2.5f || Math.Abs(cells[0].Z + .5f - start.z) > 2.5f) return;
        float y = AltitudeLayer.Item.AltitudeFor();
        start.y = y;
        var screen = Find.CameraDriver.CurrentViewRect.ExpandedBy(1);
        foreach (var point in cells)
        {
            var cell = new IntVec3(point.X, 0, point.Z);
            if (!cell.InBounds(__instance.Map)) break;
            Vector3 end = cell.ToVector3Shifted();
            end.y = y;
            if (screen.Contains(cell) && (start - end).sqrMagnitude > .01f) GenDraw.DrawLineBetween(start, end);
            start = end;
        }
    }
}
