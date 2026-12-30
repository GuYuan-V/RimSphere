using HarmonyLib;
using RimSphere.Client.World;
using RimSphere.Protocol;
using Verse;
using Runtime = RimSphere.Client.RimSphereRuntime;

namespace RimSphereLab;

internal static partial class Trial
{
    // Invoked only in SingleMirror's isolated quicktest, after removing the
    // initial markers. Exercise actual game objects and the land packet handler.
    private static void RunWorldMarkerChecks(SettlementInfoDto replica, SettlementInfoDto home)
    {
        var land = typeof(SharedWorldSync).Assembly.GetType("RimSphere.Client.World.LandClient", true)!;
        var fields = new[] { "_enabled", "_ready", "_refresh", "_claims" }
            .Select(name => AccessTools.Field(land, name)).ToDictionary(f => f, f => f.GetValue(null));
        var first = new HomeTile(home.LayerId, home.TileId);
        var second = first with { Tile = (first.Tile + 1) % Find.WorldGrid.PlanetLayers[first.Layer].TilesCount };
        var owner = new PlayerInfoDto { PlayerId = home.OwnerPlayerId, Online = true, ActiveColonyKey = "another-save" };
        LandClaim Claim(HomeTile tile) => new(tile, $"Site-{tile.Tile}", home.SettlementKey, owner.PlayerId, "Owner");
        void Directory(params HomeTile[] homes) => AccessTools.Method(land, "Receive").Invoke(null,
            [new LandPacket { Op = LandOp.Directory, Claims = homes.Select(Claim).ToList() }]);
        void Refresh()
        {
            AccessTools.Method(land, "ScheduleRefresh").Invoke(null, null);
            AccessTools.Method(land, "Update").Invoke(null, null);
        }
        RemoteSettlement[] Markers() => Find.WorldObjects.AllWorldObjects.OfType<RemoteSettlement>()
            .Where(m => m.OwnerPlayerId == owner.PlayerId).OrderBy(m => m.Tile.tileId).ToArray();
        try
        {
            AccessTools.Field(land, "_enabled").SetValue(null, true);
            Directory(first, second);
            AccessTools.Method(land, "Update").Invoke(null, null);
            var offline = Markers();
            Refresh();
            SingleAssert("WORLD_OFFLINE_MULTI_HOME", offline.Length == 2 && Markers().SequenceEqual(offline) &&
                offline.All(m => m.SettlementKey == home.SettlementKey && m.GetInspectString().Contains("离线")));

            Runtime.Players.Add(owner);
            Runtime.Settlements.Add(home);
            Refresh();
            var listed = Markers();
            SingleAssert("WORLD_HISTORIC_SAVE", listed.Length == 2 && listed.All(m => m.GetInspectString().Contains("离线")));
            owner.HostedHomeKey = home.SettlementKey;
            SingleAssert("WORLD_HOME_RECONNECTED", Markers().SequenceEqual(offline) &&
                listed.All(m => m.GetInspectString().Contains("状态：在线")) &&
                listed.Single(m => m.Tile.tileId == first.Tile).SettlementKey == home.SettlementKey &&
                listed.Single(m => m.Tile.tileId == second.Tile).GetInspectString().Contains("附属据点"));

            Runtime.Settlements.Remove(home);
            Directory(second);
            Refresh();
            SingleAssert("WORLD_RELEASE_ONE_TILE", Markers() is [var left] && left.Tile.tileId == second.Tile &&
                left.SettlementKey == home.SettlementKey && left.GetInspectString().Contains("离线"));
        }
        finally
        {
            Runtime.Settlements.Remove(home);
            Runtime.Players.Remove(owner);
            foreach (var (field, original) in fields) field.SetValue(null, original);
            SharedWorldSync.SyncRemoteSettlements([replica], "viewer");
        }
    }
}
