using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

// Off-map objects are never projected onto the current colony. The host resolves
// mod-defined culprits, the viewer alone changes their camera and selection.
internal static class ReplicaAlertNavigation
{
    private const int MaxTargets = 32;
    private static readonly Dictionary<int, List<MapDeltaEvent>> Targets = [];
    private static string _lastLabel = "";
    private static int _next;

    internal static void Capture(Map map, Alert alert, int index, List<MapDeltaEvent> events)
    {
        int start = events.Count;
        try
        {
            foreach (var t in alert.GetReport().AllCulprits)
            {
                if (t.IsValid && t.Map == map) Add(t.Thing, t.Cell);
                if (events.Count - start >= MaxTargets) break;
            }
        }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] 警报目标暂不可用 {alert.GetType().Name} {e.Message}", 506320);
        }
        if (events.Count != start) return;
        // Vanilla bed shortage returns just true, without any culprit.
        if (alert is Alert_NeedColonistBeds or Alert_NeedSlaveBeds)
        {
            foreach (Pawn p in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
            {
                if (!p.RaceProps.Humanlike || p.Dead || p.IsPrisoner || p.ownership?.OwnedBed != null ||
                    (alert is Alert_NeedSlaveBeds) != p.IsSlaveOfColony || (!p.IsColonist && !p.IsSlaveOfColony)) continue;
                Add(p, p.Position);
                if (events.Count - start >= MaxTargets) break;
            }
        }

        void Add(Thing? thing, IntVec3 cell)
        {
            if (!cell.InBounds(map)) return;
            events.Add(new MapDeltaEvent
            {
                Kind = MapDeltaEventKind.AlertTarget, IntValue = index, ThingId = thing?.thingIDNumber ?? 0,
                CellX = (ushort)cell.x, CellZ = (ushort)cell.z
            });
        }
    }

    internal static void BeginPanel() => Targets.Clear();
    internal static void Reset() { BeginPanel(); _next = 0; _lastLabel = ""; }

    internal static void Receive(MapDeltaEvent ev)
    {
        if ((uint)ev.IntValue >= ReplicaClientManager.SyncedHostAlerts.Count) return;
        if (!Targets.TryGetValue(ev.IntValue, out var list)) Targets[ev.IntValue] = list = [];
        if (list.Count < MaxTargets) list.Add(ev);
    }

    internal static void Jump(Map map, RemoteAlertDto alert)
    {
        int index = ReplicaClientManager.SyncedHostAlerts.IndexOf(alert);
        if (map != ReplicaClientManager.ActiveMap || !ReplicaClientManager.IsReplicaMap(map)) return;
        if (_lastLabel != alert.Label) { _lastLabel = alert.Label; _next = 0; }
        if (Targets.TryGetValue(index, out var list))
        {
            for (int n = 0; n < list.Count; n++)
            {
                var ev = list[_next % list.Count];
                _next = (_next + 1) % list.Count;
                if (ev.ThingId > 0 && ReplicaClientManager.TryResolveRemoteThing(ev.ThingId, out var t)
                    && t.Spawned && t.Map == map)
                {
                    CameraJumper.TryJumpAndSelect(t);
                    return;
                }
                IntVec3 cell = new(ev.CellX, 0, ev.CellZ);
                if (cell.InBounds(map)) { CameraJumper.TryJump(cell, map); return; }
            }
        }
        Messages.Message(RimText.Get("这条提示在当前地图没有可定位的目标。"), MessageTypeDefOf.RejectInput, false);
    }
}
