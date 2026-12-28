using System.Text;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.World;

/// <summary>
/// World-map marker for another player's independent colony on the shared planet.
/// Purely lightweight metadata; zero local simulation ticks are executed for remote colonies.
/// </summary>
public sealed class RemoteSettlement : WorldObject
{
    public string SettlementKey = string.Empty;
    public string OwnerPlayerId = string.Empty;
    public string OwnerName = string.Empty;
    public string ColonyLabel = string.Empty;
    public int ColonistCount;
    public int Wealth;
    public int DaysPassed;
    public bool CoopOpen;
    public bool UnderRaid;

    public override string Label => string.IsNullOrEmpty(ColonyLabel) ? $"{OwnerName}的殖民地" : ColonyLabel;
    public override Texture2D ExpandingIcon => Faction.OfPlayer.def.FactionIcon;
    public override Color ExpandingIconColor => new(0.9f, 0.78f, 0.28f);

    public override string GetInspectString()
    {
        var sb = new StringBuilder();
        sb.AppendLine("RimSphere_Inspect_Owner".Translate(OwnerName));
        sb.AppendLine("RimSphere_Inspect_Stats".Translate(ColonistCount, Wealth, DaysPassed));
        if (CoopOpen) sb.AppendLine("RimSphere_Inspect_CoopOpen".Translate());
        if (UnderRaid) sb.AppendLine("【遭遇袭击！等待盟友增援】");
        return sb.ToString().TrimEnd();
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref SettlementKey, "rs_key", string.Empty);
        Scribe_Values.Look(ref OwnerPlayerId, "rs_ownerId", string.Empty);
        Scribe_Values.Look(ref OwnerName, "rs_ownerName", string.Empty);
        Scribe_Values.Look(ref ColonyLabel, "rs_label", string.Empty);
        Scribe_Values.Look(ref ColonistCount, "rs_colonists", 0);
        Scribe_Values.Look(ref Wealth, "rs_wealth", 0);
        Scribe_Values.Look(ref DaysPassed, "rs_days", 0);
        Scribe_Values.Look(ref CoopOpen, "rs_coopOpen", false);
        Scribe_Values.Look(ref UnderRaid, "rs_underRaid", false);
    }
}

public static class SharedWorldSync
{
    internal static WorldParamsDto? HostWorld;
    public static WorldParamsDto Capture(WorldInfo info) => new()
    {
        WorldName = info.name ?? "RimSphere",
        SeedString = info.seedString ?? "rimsphere",
        PlanetCoverage = info.planetCoverage,
        Rainfall = (int)info.overallRainfall,
        Temperature = (int)info.overallTemperature,
        Population = (int)info.overallPopulation,
        LandmarkDensity = (int)info.landmarkDensity,
        Pollution = info.pollution,
        FactionDefs = info.factions?.Select(f => f.defName).ToList() ?? [],
        ActiveDlcIds = ModsConfig.ActiveModsInLoadOrder.Where(m => m.Official)
            .Select(m => m.PackageId.ToLowerInvariant()).ToList()
    };

    internal static RimWorld.Planet.World Generate(WorldParamsDto wp)
    {
        var factions = wp.FactionDefs.Take(256).Select(DefDatabase<FactionDef>.GetNamedSilentFail)
            .OfType<FactionDef>().ToList();
        var coverage = float.IsFinite(wp.PlanetCoverage) ? Mathf.Clamp(wp.PlanetCoverage, 0.01f, 1f) : 0.3f;
        var pollution = float.IsFinite(wp.Pollution) ? Mathf.Clamp01(wp.Pollution) : 0f;
        var world = WorldGenerator.GenerateWorld(coverage,
            string.IsNullOrWhiteSpace(wp.SeedString) ? "rimsphere" : wp.SeedString,
            Enum.IsDefined((OverallRainfall)wp.Rainfall) ? (OverallRainfall)wp.Rainfall : OverallRainfall.Normal,
            Enum.IsDefined((OverallTemperature)wp.Temperature) ? (OverallTemperature)wp.Temperature : OverallTemperature.Normal,
            Enum.IsDefined((OverallPopulation)wp.Population) ? (OverallPopulation)wp.Population : OverallPopulation.Normal,
            Enum.IsDefined((LandmarkDensity)wp.LandmarkDensity) ? (LandmarkDensity)wp.LandmarkDensity : WorldGenerator.DefaultLandmarkDensity,
            factions.Count == 0 ? null : factions, pollution);
        if (!string.IsNullOrEmpty(wp.WorldName)) world.info.name = wp.WorldName;
        return world;
    }

    internal static bool MatchesCurrentWorld(WorldParamsDto? target)
    {
        if (target == null || Current.Game?.World?.info is not { } cur) return false;
        if (!string.Equals(cur.seedString ?? "", target.SeedString ?? "", StringComparison.Ordinal)) return false;
        if (Mathf.Abs(cur.planetCoverage - target.PlanetCoverage) >= 0.0005f) return false;
        if ((int)cur.overallRainfall != target.Rainfall) return false;
        if ((int)cur.overallTemperature != target.Temperature) return false;
        if ((int)cur.overallPopulation != target.Population) return false;
        if ((int)cur.landmarkDensity != target.LandmarkDensity) return false;
        if (Mathf.Abs(cur.pollution - target.Pollution) >= 0.0005f) return false;
        if (target.FactionDefs.Count > 0 && cur.factions != null)
        {
            if (cur.factions.Count != target.FactionDefs.Count) return false;
            for (int i = 0; i < cur.factions.Count; i++)
                if (!string.Equals(cur.factions[i]?.defName, target.FactionDefs[i], StringComparison.Ordinal))
                    return false;
        }
        return true;
    }

    internal static bool ValidTile(int tile, int layer) => tile >= 0 &&
        Find.WorldGrid.PlanetLayers.TryGetValue(layer, out var grid) && tile < grid.TilesCount;

    internal static PlanetTile ResolveHome(MapSnapshotData snap)
    {
        if (snap.HostTileId >= 0 && ValidTile(snap.HostTileId, snap.HostLayerId))
            return new PlanetTile(snap.HostTileId, snap.HostLayerId);
        var home = RimSphereRuntime.Settlements.FirstOrDefault(s =>
            string.Equals(s.SettlementKey, snap.SettlementKey, StringComparison.OrdinalIgnoreCase));
        if (home != null && ValidTile(home.TileId, home.LayerId))
            return new PlanetTile(home.TileId, home.LayerId);
        // An older host can deliver the snapshot before its settlement list.
        // In that case use the closest reported longitude and latitude once, at entry.
        var layer = Find.WorldGrid.Surface;
        int best = 0;
        float distance = float.MaxValue;
        for (int i = 0; i < layer.TilesCount; i++)
        {
            Vector2 coord = layer.LongLatOf(i);
            float dx = Mathf.DeltaAngle(coord.x, snap.HostTileLong);
            float dy = coord.y - snap.HostTileLat;
            float d = dx * dx + dy * dy;
            if (d >= distance) continue;
            best = i;
            distance = d;
            if (d < 0.000001f) break;
        }
        return new PlanetTile(best, layer);
    }

    public static void SyncRemoteSettlements(IReadOnlyList<SettlementInfoDto> settlements, string localPlayerId)
    {
        if (Current.ProgramState != ProgramState.Playing || Current.Game?.World?.worldObjects == null || Current.Game.World.grid == null)
            return;

        var replica = Replica.ReplicaClientManager.ActiveParent;
        var existing = Find.WorldObjects.AllWorldObjects
            .OfType<RemoteSettlement>()
            .ToDictionary(s => s.SettlementKey, StringComparer.OrdinalIgnoreCase);

        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dto in LandClient.WithAdditionalMarkers(settlements))
        {
            if (string.Equals(dto.OwnerPlayerId, localPlayerId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (replica != null && string.Equals(dto.SettlementKey, replica.SettlementKey, StringComparison.OrdinalIgnoreCase))
            {
                replica.SettlementLabel = dto.SettlementName;
                continue;
            }
            if (!ValidTile(dto.TileId, dto.LayerId))
                continue;

            activeKeys.Add(dto.SettlementKey);
            var tile = new PlanetTile(dto.TileId, dto.LayerId);
            if (!existing.TryGetValue(dto.SettlementKey, out var marker) || marker.Tile != tile)
            {
                try
                {
                    if (marker != null) Find.WorldObjects.Remove(marker);
                    marker = (RemoteSettlement)WorldObjectMaker.MakeWorldObject(RimSphereDefOf.RimSphere_RemoteSettlement);
                    marker.SettlementKey = dto.SettlementKey;
                    marker.Tile = tile;
                    Find.WorldObjects.Add(marker);
                }
                catch
                {
                    continue;
                }
            }

            marker.OwnerPlayerId = dto.OwnerPlayerId;
            marker.OwnerName = dto.OwnerName;
            marker.ColonyLabel = dto.SettlementName;
            marker.ColonistCount = dto.ColonistCount;
            marker.Wealth = dto.Wealth;
            marker.DaysPassed = dto.DaysPassed;
            marker.CoopOpen = dto.CoopOpen;
            marker.UnderRaid = dto.UnderRaid;
        }

        foreach (var stale in existing.Values.Where(m => !activeKeys.Contains(m.SettlementKey)).ToList())
        {
            Find.WorldObjects.Remove(stale);
        }
    }
}
