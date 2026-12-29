using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Runtime = RimSphere.Client.RimSphereRuntime;

namespace RimSphere.Client.World;

internal static class LandClient
{
    private sealed record Attempt(HomeTile Site, int Id, long Until, Func<bool> Continue);
    private static Dictionary<HomeTile, LandClaim> _claims = [];
    private static Dictionary<HomeTile, string> _reported = [];
    private static bool _enabled, _ready, _refresh;
    private static int _serial;
    private static long _nextScan;
    private static Attempt? _pending;
    private static HomeTile? _resuming;
    private static (HomeTile Site, int Id)? _held;

    internal static bool Independent => Runtime.IsConnected && Runtime.ActiveMode == PlayMode.Independent &&
        !ReplicaClientManager.ShouldIsolatePureCoopReplica;
    internal static HomeTile Site(PlanetTile tile) => new(tile.Layer.LayerID, tile.tileId);

    internal static void Connect(bool supported)
    {
        Reset();
        _enabled = supported;
        if (supported) Runtime.Transport.Send(new LandPacket { Op = LandOp.Query });
    }

    internal static void Reset()
    {
        _claims = [];
        _reported = [];
        _pending = null;
        _resuming = null;
        _held = null;
        _enabled = _ready = _refresh = false;
        _nextScan = 0;
    }

    internal static string? Blocked(PlanetTile tile)
    {
        if (!Independent || !tile.Valid) return null;
        if (_enabled && !_ready) return "正在同步服务器的地块列表，请稍后再试。";
        if (_claims.TryGetValue(Site(tile), out var claim)) return claim.Occupied;
        if (!_enabled && Runtime.Settlements.FirstOrDefault(s =>
            s.TileId == tile.tileId && s.LayerId == tile.Layer.LayerID) is { } legacy)
            return $"此地已由 {legacy.OwnerName} 的「{legacy.SettlementName}」占用。";
        return null;
    }

    internal static bool IsHome(MapParent parent, Map? map) =>
        !_enabled || map?.IsPlayerHome == true || (parent is Settlement && parent.Faction == Faction.OfPlayer);

    private static Dictionary<HomeTile, string> Homes()
    {
        Dictionary<HomeTile, string> result = [];
        if (Find.WorldObjects?.Settlements != null)
            foreach (var s in Find.WorldObjects.Settlements)
                if (s.Spawned && s.Faction == Faction.OfPlayer && s.Tile.Valid)
                    result[Site(s.Tile)] = !string.IsNullOrWhiteSpace(s.Name) ? s.Name : UI.ColonyName.Read(s);
        if (Find.Maps != null)
            foreach (var m in Find.Maps)
                if (!m.Disposed && m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m) &&
                    m.Parent is { Spawned: true } && m.Tile.Valid)
                    result.TryAdd(Site(m.Tile), UI.ColonyName.Read(m));
        return result;
    }

    internal static string? LocalConflict()
    {
        if (!_enabled || !Independent || Current.ProgramState != ProgramState.Playing) return null;
        if (!_ready) return "正在同步服务器的地块列表，请稍后再试。";
        var key = Current.Game?.GetComponent<RimSphereGameComponent>()?.SettlementKey;
        foreach (var site in Homes().Keys)
            if (_claims.TryGetValue(site, out var c) && (c.Player != Runtime.LocalPlayerId || c.Key != key))
                return c.Occupied;
        return null;
    }

    internal static void Register(SettlementRegisterPacket reg)
    {
        if (!_enabled || !Independent)
        {
            Runtime.Transport.Send(reg);
            return;
        }
        var homes = Homes();
        if (homes.Count > LandPacket.MaxHomes)
        {
            Reject($"每个存档最多登记 {LandPacket.MaxHomes} 个据点。");
            return;
        }
        if (Runtime.Transport.Send(new LandPacket
        {
            Op = LandOp.Register,
            Registration = reg,
            Claims = homes.Select(p => new LandClaim(p.Key, p.Value)).ToList()
        })) _reported = homes;
    }

    internal static IEnumerable<SettlementInfoDto> WithAdditionalMarkers(IReadOnlyList<SettlementInfoDto> settlements)
    {
        var emittedSites = new HashSet<HomeTile>();
        foreach (var row in settlements)
        {
            emittedSites.Add(new HomeTile(row.LayerId, row.TileId));
            yield return row;
        }
        if (!_ready) yield break;
        var active = settlements.ToDictionary(s => s.SettlementKey, StringComparer.OrdinalIgnoreCase);
        foreach (var c in _claims.Values)
        {
            if (emittedSites.Contains(c.Site)) continue;
            emittedSites.Add(c.Site);
            if (active.TryGetValue(c.Key, out var primary))
            {
                if (primary.TileId == c.Site.Tile && primary.LayerId == c.Site.Layer) continue;
                // Visual only. Membership, traffic and diplomacy retain the save's real key.
                yield return new SettlementInfoDto
                {
                    SettlementKey = $"#home/{c.Site.Layer}/{c.Site.Tile}/{c.Key}",
                    SettlementName = c.Name,
                    OwnerPlayerId = c.Player,
                    OwnerName = c.Owner,
                    LayerId = c.Site.Layer,
                    TileId = c.Site.Tile
                };
            }
            else
            {
                // Offline claimed settlement: keep visible on the shared planet so occupied tiles are clear.
                yield return new SettlementInfoDto
                {
                    SettlementKey = c.Key,
                    SettlementName = c.Name,
                    OwnerPlayerId = c.Player,
                    OwnerName = c.Owner,
                    LayerId = c.Site.Layer,
                    TileId = c.Site.Tile,
                    ColonistCount = -1
                };
            }
        }
    }

    private static void Reject(string message) => Messages.Message(message, MessageTypeDefOf.RejectInput, false);

    // Resume the original game action only after a matching reply. Never hold
    // the game's main thread while the server serializes simultaneous choices.
    internal static bool BeforeSettlement(PlanetTile tile, Func<bool> resume)
    {
        if (!Independent || !tile.Valid) return true;
        HomeTile site = Site(tile);
        if (_resuming == site) return true;
        if (Blocked(tile) is { } why) { Reject(why); return false; }
        if (!_enabled) return true;
        if (_pending != null) { Reject("正在等待服务器确认选址。"); return false; }
        var pending = new Attempt(site, ++_serial, Environment.TickCount64 + 15000, resume);
        if (Runtime.Transport.Send(new LandPacket { Op = LandOp.Reserve, Request = pending.Id, Site = site }))
            _pending = pending;
        else Reject("无法向服务器确认选址，请重试。");
        return false;
    }

    internal static void Cancel()
    {
        if (_held is { } held)
            Runtime.Transport.Send(new LandPacket { Op = LandOp.Cancel, Request = held.Id, Site = held.Site });
        _held = null;
        if (_pending is { } p)
            Runtime.Transport.Send(new LandPacket { Op = LandOp.Cancel, Request = p.Id, Site = p.Site });
        _pending = null;
    }

    internal static void Receive(LandPacket packet)
    {
        if (!_enabled) return;
        if (packet.Op == LandOp.Directory)
        {
            _claims = packet.Claims.ToDictionary(c => c.Site);
            _ready = _refresh = true;
            if (_held is { } held && _claims.ContainsKey(held.Site)) _held = null;
            return;
        }
        if (packet.Op is not (LandOp.Granted or LandOp.Denied) || _pending is not { } pending ||
            pending.Id != packet.Request || pending.Site != packet.Site) return;
        _pending = null;
        if (packet.Op == LandOp.Denied) { Reject(packet.Text); return; }
        _held = (pending.Site, pending.Id);
        _resuming = pending.Site;
        try
        {
            if (!Independent || Environment.TickCount64 >= pending.Until || !pending.Continue()) Cancel();
        }
        finally { _resuming = null; }
    }

    internal static void Update()
    {
        if (!_enabled) return;
        long now = Environment.TickCount64;
        if (_pending is { } p && now >= p.Until)
        {
            Cancel();
            Reject("服务器确认选址超时，请重试。");
        }
        if (Current.Game?.World == null || Runtime.WaitingForSave) return;
        bool inSiteSelection = Find.WindowStack?.IsOpen<Page_SelectStartingSite>() == true;
        if (Current.ProgramState != ProgramState.Playing && !inSiteSelection) return;
        if (_refresh)
        {
            _refresh = false;
            SharedWorldSync.SyncRemoteSettlements(Runtime.Settlements, Runtime.LocalPlayerId);
        }
        if (Current.ProgramState != ProgramState.Playing || !Independent || now < _nextScan) return;
        _nextScan = now + 1500;
        var current = Homes();
        if (current.Count > 0 && (current.Count != _reported.Count ||
            current.Any(p => !_reported.TryGetValue(p.Key, out var name) || name != p.Value)))
            Runtime.RegisterOrSyncLocalHomeSettlement();
    }

    internal static void Abandoned(HomeTile site)
    {
        if (!_enabled || !Independent || Runtime.WaitingForSave ||
            Current.Game?.GetComponent<RimSphereGameComponent>()?.SettlementKey is not { Length: > 0 } key) return;
        Runtime.Transport.Send(new LandPacket { Op = LandOp.Release, Site = site, Text = key });
        _reported = [];
        _nextScan = 0;
    }
}
