using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.World;

internal static partial class TravelSync
{
    private sealed class Feed
    {
        internal long Next;
        internal long RefreshAt;
        internal byte[]? Previous;
    }

    private static readonly Dictionary<string, Feed> Streams = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Reflection.FieldInfo? Landing =
        AccessTools.Field(typeof(TransportersArrivalAction_LandInSpecificCell), "cell");
    private static readonly System.Reflection.FieldInfo? Progress =
        AccessTools.Field(typeof(TravellingTransporters), "traveledPct");
    private static bool _enabled, _ready, _received;
    private static long _retry, _log;

    internal static void Connect(bool enabled)
    {
        Disconnect();
        _enabled = enabled;
    }

    internal static void Disconnect()
    {
        _enabled = _ready = false;
        Streams.Clear();
    }

    internal static void StreamChanged(ReplicaStreamStatePacket p)
    {
        if (!p.ShouldStream || p.ViewerCount < 1) Streams.Remove(p.SettlementKey);
        else if (_enabled && p.RequestSnapshot && !p.IsHostileFoggedViewer)
            Streams[p.SettlementKey] = new Feed();
    }

    internal static void ResetFeed(string key)
    {
        if (Streams.TryGetValue(key, out var feed))
        {
            feed.Previous = null;
            feed.Next = 0;
        }
    }

    internal static void Receive(TravelStatePacket packet)
    {
        if (!_enabled) return;
        if (packet.Subscribe)
        {
            if (Streams.TryGetValue(packet.SettlementKey, out var feed)) feed.Previous = null;
            return;
        }
        if (!ReplicaClientManager.HasActiveReplica ||
            !StringComparer.OrdinalIgnoreCase.Equals(ReplicaClientManager.ActiveSettlementKey, packet.SettlementKey)) return;
        Apply(packet);
        _received = true;
    }

    internal static void Tick()
    {
        if (!_enabled) return;
        if (!_ready)
        {
            _ready = RimSphereRuntime.Transport.Send(new TravelStatePacket { Subscribe = true });
            if (!_ready) return;
        }
        if (Current.ProgramState != ProgramState.Playing || Current.Game?.World?.worldObjects == null) return;
        long now = Environment.TickCount64;
        if (ReplicaClientManager.HasActiveReplica && !_received && now >= _retry &&
            ReplicaClientManager.ShouldIsolatePureCoopReplica)
        {
            _retry = now + 3000;
            RimSphereRuntime.Transport.Send(new TravelStatePacket
                { Subscribe = true, SettlementKey = ReplicaClientManager.ActiveSettlementKey });
        }
        foreach (var (key, feed) in Streams)
        {
            if (now < feed.Next) continue;
            feed.Next = now + 350;
            var map = ReplicaHostSampler.ResolveHostedMap(key);
            if (map == null || map.Disposed || ReplicaHostSampler.FriendlyStreamKey(map) != key) continue;
            try
            {
                var data = Capture(map, key);
                if (data.Groups.Any(g => g.Kind == TravelKind.Flight)) feed.Next = now + 185;
                byte[] payload = PacketRegistry.SerializePayload(data);
                // A local enqueue does not confirm delivery to every viewer. Also
                // repeat empty rosters so a missed landing cannot strand a portrait.
                if (now < feed.RefreshAt && feed.Previous != null && payload.AsSpan().SequenceEqual(feed.Previous)) continue;
                if (payload.Length > ProtocolConstants.MaxControlPayloadBytes)
                    throw new InvalidDataException(RimText.Get("旅途快照超过长度上限"));
                if (RimSphereRuntime.Transport.Send(data))
                {
                    feed.Previous = payload;
                    feed.RefreshAt = now + 12000;
                }
            }
            catch (Exception e)
            {
                if (now >= _log) { _log = now + 10000; Log.Warning($"[RimSphere] 旅途采样失败 {e.Message}"); }
            }
        }
    }

    internal static TravelStatePacket Capture(Map map, string key)
    {
        var snap = new MapSnapshotData();
        var defs = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var result = new TravelStatePacket { SettlementKey = key, DefTable = snap.DefTable };
        var seen = new HashSet<int>();
        void Add(TravelKind kind, int id, string label, PlanetTile tile, IEnumerable<Pawn> pawns,
            Building_PassengerShuttle? ship, PlanetTile destination, string inspect = "",
            TransportersArrivalAction? arrival = null, float progress = 0f, int cell = -1, bool forceLocked = false)
        {
            if (!tile.Valid || result.Groups.Count >= TravelStatePacket.MaxGroups) return;
            var row = new TravelGroupDto
            {
                Kind = kind, Id = id, Label = UI.ChatInbox.PlainText(label, 155),
                TileId = tile.tileId, LayerId = tile.Layer.LayerID,
                Destination = destination.Valid ? destination.tileId : -1,
                DestinationLayer = destination.Valid ? destination.Layer.LayerID : 0,
                ShuttleDef = ship?.def.defName ?? "",
                Fuel = Mathf.FloorToInt(ship?.FuelLevel ?? 0f),
                Capacity = Mathf.FloorToInt(ship?.MaxFuelLevel ?? 0f),
                Inspect = string.Join("\n", inspect.Split('\n').Take(7).Select(line => UI.ChatInbox.PlainText(line, 128))),
                Progress = (byte)Mathf.Clamp(Mathf.RoundToInt(progress * 100), 0, 100), LandingCell = cell
            };
            if (arrival is TransportersArrivalAction_LandInSpecificCell && Landing?.GetValue(arrival) is IntVec3 c &&
                c.IsValid) row.LandingCell = RemoteCommandPacket.PackCell(c.x, c.z);
            // The revision excludes transient mood, clock and path progress. An
            // order cannot silently apply to a different passenger list or ship.
            var stamp = new HashCode();
            stamp.Add(kind); stamp.Add(id); stamp.Add(tile.tileId); stamp.Add(tile.Layer.LayerID);
            stamp.Add(ship?.thingIDNumber ?? 0); stamp.Add(row.Fuel); stamp.Add(row.Destination);
            foreach (var p in pawns)
            {
                if (p == null || p.Dead) continue;
                stamp.Add(p.thingIDNumber);
                row.Locked |= RemoteControlHost.IsPawnLockedToHost(p.thingIDNumber);
                if (p.Faction != Faction.OfPlayer || !p.IsColonist || p.HostFaction != null) continue;
                if (seen.Count >= TravelStatePacket.MaxPawns || snap.DefTable.Count > TravelStatePacket.MaxDefs - 140)
                { row.Locked = true; continue; }
                if (!seen.Add(p.thingIDNumber)) continue;
                var look = TravelPortraits.Capture(p, snap, defs);
                look.DisplayName = UI.ChatInbox.PlainText(look.DisplayName, 150);
                row.Pawns.Add(look);
            }
            if (forceLocked) row.Locked = true;
            stamp.Add(row.Locked);
            row.Version = stamp.ToHashCode();
            result.Groups.Add(row);
        }

        foreach (var c in Find.WorldObjects.Caravans)
        {
            if (!c.IsPlayerControlled || !c.Spawned) continue;
            string info;
            try { info = c.GetInspectString() ?? ""; } catch { info = ""; }
            Add(TravelKind.Caravan, c.ID, c.Label, c.Tile, c.PawnsListForReading,
                c.Shuttle, c.pather.Moving ? c.pather.Destination : PlanetTile.Invalid, info);
        }
        foreach (var flight in Find.WorldObjects.TravellingTransporters)
        {
            if (!flight.IsPlayerControlled || !flight.Spawned || !flight.destinationTile.Valid) continue;
            Add(TravelKind.Flight, flight.ID, flight.Label, flight.Tile, flight.Pawns, null,
                flight.destinationTile, RimText.Get("飞行中"), flight.arrivalAction,
                Progress?.GetValue(flight) is float p ? p : 0f);
        }
        foreach (Thing t in map.listerThings.ThingsInGroup(ThingRequestGroup.Transporter))
        {
            if (t.Faction != Faction.OfPlayer || !t.Spawned || t.TryGetComp<CompTransporter>() is not { } comp) continue;
            if (t is not Building_PassengerShuttle && comp.innerContainer.Count == 0) continue;
            Add(TravelKind.Boarded, t.thingIDNumber, t.Label, map.Tile, comp.innerContainer.OfType<Pawn>(),
                t as Building_PassengerShuttle, PlanetTile.Invalid);
        }
        // On takeoff and final approach the contents are held by a skyfaller.
        // Neither the map pawn list nor the planet's transporter list sees them.
        if (ModsConfig.OdysseyActive)
        {
            foreach (var name in new[] { "PassengerShuttleLeaving", "PassengerShuttleIncoming" })
            {
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(name);
                if (def == null) continue;
                foreach (var item in map.listerThings.ThingsOfDef(def))
                {
                    if (item is PassengerShuttleLeaving leaving && leaving.innerContainer.Count > 0 &&
                        leaving.Contents?.GetShuttle() is Building_PassengerShuttle ship && ship.Faction == Faction.OfPlayer)
                        Add(TravelKind.Flight, int.MaxValue - item.thingIDNumber, ship.Label, map.Tile,
                            leaving.Contents.innerContainer.OfType<Pawn>(), ship, leaving.destinationTile, RimText.Get("起飞中"), leaving.arrivalAction);
                    if (item is PassengerShuttleIncoming incoming && incoming.Shuttle is { } landed &&
                        landed.Faction == Faction.OfPlayer)
                        Add(TravelKind.Flight, int.MaxValue - item.thingIDNumber, landed.Label, map.Tile,
                            landed.TransporterComp.innerContainer.OfType<Pawn>(), landed, map.Tile, RimText.Get("正在降落"),
                            progress: 1, cell: RemoteCommandPacket.PackCell(item.Position.x, item.Position.z));
                }
            }
        }

        // Colonists staying on any other loaded host map (e.g. home base while viewing an attack map)
        // are absent from the streamed map's pawn list. Expose them as read-only off-map portrait groups
        // so the top colonist bar never hides them.
        if (Find.Maps != null)
        {
            foreach (Map otherMap in Find.Maps)
            {
                if (otherMap == null || otherMap == map || otherMap.Disposed || ReplicaClientManager.IsReplicaMap(otherMap))
                    continue;
                var otherPawns = new List<Pawn>();
                if (otherMap.mapPawns?.FreeColonistsSpawned != null)
                {
                    foreach (Pawn p in otherMap.mapPawns.FreeColonistsSpawned)
                        if (p != null && !p.Dead && p.Faction == Faction.OfPlayer && p.IsColonist && p.HostFaction == null)
                            otherPawns.Add(p);
                }
                if (otherMap.listerThings != null)
                {
                    foreach (Thing t in otherMap.listerThings.ThingsInGroup(ThingRequestGroup.Transporter))
                    {
                        if (t.Faction != Faction.OfPlayer || !t.Spawned || t.TryGetComp<CompTransporter>() is not { } comp) continue;
                        foreach (Pawn p in comp.innerContainer.OfType<Pawn>())
                            if (p != null && !p.Dead && p.Faction == Faction.OfPlayer && p.IsColonist && p.HostFaction == null)
                                otherPawns.Add(p);
                    }
                    if (ModsConfig.OdysseyActive)
                    {
                        foreach (var name in new[] { "PassengerShuttleLeaving", "PassengerShuttleIncoming" })
                        {
                            var def = DefDatabase<ThingDef>.GetNamedSilentFail(name);
                            if (def == null) continue;
                            foreach (var item in otherMap.listerThings.ThingsOfDef(def))
                            {
                                if (item is PassengerShuttleLeaving leaving && leaving.Contents?.GetShuttle()?.Faction == Faction.OfPlayer)
                                    foreach (Pawn p in leaving.Contents.innerContainer.OfType<Pawn>())
                                        if (p != null && !p.Dead && p.Faction == Faction.OfPlayer && p.IsColonist && p.HostFaction == null)
                                            otherPawns.Add(p);
                                if (item is PassengerShuttleIncoming incoming && incoming.Shuttle is { } landed && landed.Faction == Faction.OfPlayer)
                                    foreach (Pawn p in landed.TransporterComp.innerContainer.OfType<Pawn>())
                                        if (p != null && !p.Dead && p.Faction == Faction.OfPlayer && p.IsColonist && p.HostFaction == null)
                                            otherPawns.Add(p);
                            }
                        }
                    }
                }
                if (otherPawns.Count == 0) continue;
                string otherLabel = UI.ColonyName.Read(otherMap);
                int offMapId = 1_000_000_000 + (Math.Abs(otherMap.uniqueID) % 1_000_000_000);
                Add(TravelKind.Boarded, offMapId, otherLabel, otherMap.Tile, otherPawns, null, PlanetTile.Invalid,
                    inspect: string.Format(RimText.Get("位于另一张地图「{0}」"), otherLabel), forceLocked: true);
            }
        }
        return result;
    }

    internal static string? Execute(Map map, RemoteCommandPacket cmd)
    {
        if (!TravelOrders.HasTravelPermission(cmd) || !TravelStatePacket.ValidOrder(cmd) ||
            ReplicaHostSampler.FriendlyStreamKey(map) != cmd.SettlementKey) return RimText.Get("无权控制这支队伍。");
        var group = Capture(map, cmd.SettlementKey).Groups.FirstOrDefault(g =>
            g.Kind.ToString() == cmd.DefName && g.Id == cmd.ClickedThingIds[0]);
        if (group == null || group.Locked || group.Version != cmd.PackedCells[1]) return RimText.Get("队伍或乘员已变化，请重新选择。");
        string? error = TravelOrders.Execute(map, cmd, group);
        if (error == null && Streams.TryGetValue(cmd.SettlementKey, out var feed)) feed.Next = 0;
        return error;
    }
}
