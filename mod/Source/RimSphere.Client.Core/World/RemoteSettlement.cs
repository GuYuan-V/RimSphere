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

    private bool IsOwnerOnline =>
        ColonistCount >= 0 &&
        RimSphereRuntime.Players.Any(p => p.Online && string.Equals(p.PlayerId, OwnerPlayerId, StringComparison.OrdinalIgnoreCase));

    public override string Label => string.IsNullOrEmpty(ColonyLabel) ? $"{OwnerName}的殖民地" : ColonyLabel;
    public override Texture2D ExpandingIcon => Faction.OfPlayerSilentFail?.def?.FactionIcon ?? BaseContent.BadTex;
    public override Color ExpandingIconColor => IsOwnerOnline
        ? new(0.9f, 0.78f, 0.28f)
        : new(0.58f, 0.60f, 0.66f);

    public override string GetInspectString()
    {
        var sb = new StringBuilder();
        sb.AppendLine("RimSphere_Inspect_Owner".Translate(OwnerName));
        sb.AppendLine(IsOwnerOnline
            ? "状态：在线"
            : "状态：离线（地块受保护，禁止在此建家）");
        if (ColonistCount >= 0)
            sb.AppendLine("RimSphere_Inspect_Stats".Translate(ColonistCount, Wealth, DaysPassed));
        sb.AppendLine(RimSphereRuntime.ServerAllowPvpWar
            ? "服务器模式：敌对（可发起空投/穿梭机进攻）"
            : "服务器模式：和平（禁止玩家间进攻）");
        if (CoopOpen) sb.AppendLine("RimSphere_Inspect_CoopOpen".Translate());
        if (UnderRaid) sb.AppendLine("【正在求援！可派兵支援】");
        return sb.ToString().TrimEnd();
    }

    public override IEnumerable<FloatMenuOption> GetTransportersFloatMenuOptions(
        IEnumerable<IThingHolder> pods,
        Action<PlanetTile, TransportersArrivalAction> launchAction)
    {
        foreach (var opt in base.GetTransportersFloatMenuOptions(pods, launchAction))
            yield return opt;
        foreach (var opt in TransportersArrivalAction_RimSphereSupport.BuildFloatMenuOptions(
                     SettlementKey, OwnerPlayerId, Label, Tile, pods, launchAction, isShuttle: false))
            yield return opt;
    }

    public override IEnumerable<FloatMenuOption> GetShuttleFloatMenuOptions(
        IEnumerable<IThingHolder> pods,
        Action<PlanetTile, TransportersArrivalAction> launchAction)
    {
        foreach (var opt in base.GetShuttleFloatMenuOptions(pods, launchAction))
            yield return opt;
        foreach (var opt in TransportersArrivalAction_RimSphereSupport.BuildFloatMenuOptions(
                     SettlementKey, OwnerPlayerId, Label, Tile, pods, launchAction, isShuttle: true))
            yield return opt;
    }

    public override IEnumerable<Gizmo> GetGizmos()
    {
        foreach (var g in base.GetGizmos())
            yield return g;

        if (!RimSphereRuntime.IsConnected ||
            Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            string.Equals(OwnerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase))
            yield break;

        if (Transfer.PawnTransferService.HasAwayPawnsAt(SettlementKey))
        {
            yield return new Command_Action
            {
                defaultLabel = "进入支援基地",
                defaultDesc = "打开或切回你派出支援小人所在的盟友殖民地。",
                icon = ContentFinder<Texture2D>.Get("UI/Commands/ShowMap"),
                action = () => Replica.ReplicaClientManager.SwitchToOrSubscribe(SettlementKey, requestControl: true)
            };
            yield return new Command_Action
            {
                defaultLabel = "召回支援小人",
                defaultDesc = "向宿主机发起归队请求，打包带回最新伤势、经验与战利品。",
                icon = TexCommand.Install,
                action = () => Transfer.PawnTransferService.RequestRecallAwayPawns(SettlementKey, emergencyOffline: false)
            };
        }
        else if (CoopOpen)
        {
            yield return new Command_Action
            {
                defaultLabel = "加入共管",
                defaultDesc = "向该殖民地申请加入实时共管。",
                icon = TexCommand.Install,
                action = () => RimSphereRuntime.RequestCoopJoin(SettlementKey)
            };
        }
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
    public static WorldParamsDto Capture(WorldInfo info)
    {
        var factionDefs = info.factions?.Where(f => f != null).Select(f => f.defName).ToList() ?? new List<string>();
        // Quicktest worlds leave WorldInfo.factions null; capture the actual spawned configurable factions.
        if (factionDefs.Count == 0 && Find.FactionManager != null)
        {
            var configurable = new HashSet<FactionDef>(FactionGenerator.ConfigurableFactions);
            foreach (var f in Find.FactionManager.AllFactionsListForReading)
            {
                if (f != null && !f.IsPlayer && !f.Hidden && configurable.Contains(f.def))
                    factionDefs.Add(f.def.defName);
            }
        }

        var npcFactions = new List<NpcFactionDto>();
        var factionIndex = new Dictionary<Faction, int>();
        if (Find.World?.factionManager != null)
        {
            foreach (var f in Find.World.factionManager.AllFactionsListForReading)
            {
                if (f == null || f.IsPlayer || f.Hidden || f.def == null) continue;
                if (npcFactions.Count >= 128) break;
                factionIndex[f] = npcFactions.Count;
                npcFactions.Add(new NpcFactionDto
                {
                    DefName = f.def.defName,
                    Name = f.Name ?? string.Empty,
                    ColorFromSpectrum = f.colorFromSpectrum
                });
            }
        }

        var npcSettlements = new List<NpcSettlementDto>();
        if (Find.World?.worldObjects?.Settlements != null)
        {
            foreach (var s in Find.World.worldObjects.Settlements)
            {
                if (s == null || s.Faction == null || s.Faction.IsPlayer || !s.Tile.Valid || s.Faction.def == null) continue;
                if (npcSettlements.Count >= 1024) break;
                int idx = factionIndex.TryGetValue(s.Faction, out int foundIdx) ? foundIdx : -1;
                npcSettlements.Add(new NpcSettlementDto
                {
                    FactionIndex = idx,
                    FactionDefName = s.Faction.def.defName,
                    TileId = s.Tile.tileId,
                    LayerId = s.Tile.Layer?.LayerID ?? 0,
                    Name = s.Name ?? string.Empty
                });
            }
        }

        return new WorldParamsDto
        {
            WorldName = info.name ?? "RimSphere",
            SeedString = info.seedString ?? "rimsphere",
            PlanetCoverage = info.planetCoverage,
            Rainfall = (int)info.overallRainfall,
            Temperature = (int)info.overallTemperature,
            Population = (int)info.overallPopulation,
            LandmarkDensity = (int)info.landmarkDensity,
            Pollution = info.pollution,
            FactionDefs = factionDefs,
            ActiveDlcIds = ModsConfig.ActiveModsInLoadOrder.Where(m => m.Official)
                .Select(m => m.PackageId.ToLowerInvariant()).ToList(),
            NpcFactions = npcFactions,
            NpcSettlements = npcSettlements
        };
    }

    internal static void ApplyAuthoritativeNpcLayer(PlanetLayer layer, WorldParamsDto wp)
    {
        var layerBases = wp.NpcSettlements.Where(b => b.LayerId == layer.LayerID).ToList();
        if (layerBases.Count == 0 || Find.World?.factionManager == null || Find.World.worldObjects == null)
            return;

        var existingByDef = new Dictionary<string, Queue<Faction>>(StringComparer.Ordinal);
        foreach (var f in Find.World.factionManager.AllFactionsListForReading)
        {
            if (f == null || f.IsPlayer || f.Hidden || f.def == null) continue;
            if (!existingByDef.TryGetValue(f.def.defName, out var queue))
            {
                queue = new Queue<Faction>();
                existingByDef[f.def.defName] = queue;
            }
            queue.Enqueue(f);
        }

        var resolvedFactions = new Faction?[wp.NpcFactions.Count];
        for (int i = 0; i < wp.NpcFactions.Count; i++)
        {
            var fd = wp.NpcFactions[i];
            if (string.IsNullOrEmpty(fd.DefName)) continue;
            Faction? fac = null;
            if (existingByDef.TryGetValue(fd.DefName, out var q) && q.Count > 0)
            {
                fac = q.Dequeue();
            }
            else
            {
                var def = DefDatabase<FactionDef>.GetNamedSilentFail(fd.DefName);
                if (def != null)
                {
                    try
                    {
                        fac = FactionGenerator.NewGeneratedFaction(layer, new FactionGeneratorParms(def));
                        Find.World.factionManager.Add(fac);
                    }
                    catch (Exception ex)
                    {
                        RimSphereLog.Warn("WORLD", $"补充权威派系「{fd.DefName}」失败：{ex.Message}");
                    }
                }
            }

            if (fac != null)
            {
                if (!string.IsNullOrWhiteSpace(fd.Name))
                    fac.Name = fd.Name;
                if (float.IsFinite(fd.ColorFromSpectrum))
                    fac.colorFromSpectrum = Mathf.Clamp01(fd.ColorFromSpectrum);
                resolvedFactions[i] = fac;
            }
        }

        var toRemove = Find.World.worldObjects.Settlements
            .Where(s => s != null && s.Faction != null && !s.Faction.IsPlayer && s.Tile.Layer == layer && !s.HasMap)
            .ToList();
        foreach (var old in toRemove)
        {
            try { Find.World.worldObjects.Remove(old); }
            catch { }
        }

        var occupied = new HashSet<int>();
        foreach (var existing in Find.World.worldObjects.Settlements)
        {
            if (existing != null && existing.Tile.Layer == layer)
                occupied.Add(existing.Tile.tileId);
        }

        int placed = 0;
        for (int i = 0; i < layerBases.Count; i++)
        {
            var b = layerBases[i];
            if (b.TileId < 0 || b.TileId >= layer.TilesCount) continue;
            if (!occupied.Add(b.TileId)) continue;

            Faction? fac = b.FactionIndex >= 0 && b.FactionIndex < resolvedFactions.Length
                ? resolvedFactions[b.FactionIndex]
                : null;
            if (fac == null && !string.IsNullOrEmpty(b.FactionDefName))
            {
                fac = Find.World.factionManager.AllFactionsListForReading
                    .FirstOrDefault(f => f != null && !f.IsPlayer && f.def?.defName == b.FactionDefName);
            }
            if (fac == null) continue;

            try
            {
                var stl = (Settlement)WorldObjectMaker.MakeWorldObject(RimWorld.WorldObjectDefOf.Settlement);
                stl.SetFaction(fac);
                stl.Tile = new PlanetTile(b.TileId, layer);
                stl.Name = string.IsNullOrEmpty(b.Name) ? SettlementNameGenerator.GenerateSettlementName(stl) : b.Name;
                Find.World.worldObjects.Add(stl);
                placed++;
            }
            catch (Exception ex)
            {
                RimSphereLog.Warn("WORLD", $"放置权威据点（tile={b.TileId}，def={b.FactionDefName}）失败：{ex.Message}");
            }
        }

        RimSphereLog.Info("WORLD", $"已同步星球图层 {layer.LayerID} 权威派系与据点：{placed}/{layerBases.Count}");
    }

    internal static RimWorld.Planet.World Generate(WorldParamsDto wp)
    {
        var factions = wp.FactionDefs.Take(256).Select(DefDatabase<FactionDef>.GetNamedSilentFail)
            .OfType<FactionDef>().ToList();
        var coverage = float.IsFinite(wp.PlanetCoverage) ? Mathf.Clamp(wp.PlanetCoverage, 0.01f, 1f) : 0.3f;
        var pollution = float.IsFinite(wp.Pollution) ? Mathf.Clamp01(wp.Pollution) : 0f;
        RimWorld.Planet.World world;
        using (Patches.SharedWorldGenGuard.Enter(wp))
        {
            world = WorldGenerator.GenerateWorld(coverage,
                string.IsNullOrWhiteSpace(wp.SeedString) ? "rimsphere" : wp.SeedString,
                Enum.IsDefined((OverallRainfall)wp.Rainfall) ? (OverallRainfall)wp.Rainfall : OverallRainfall.Normal,
                Enum.IsDefined((OverallTemperature)wp.Temperature) ? (OverallTemperature)wp.Temperature : OverallTemperature.Normal,
                Enum.IsDefined((OverallPopulation)wp.Population) ? (OverallPopulation)wp.Population : OverallPopulation.Normal,
                Enum.IsDefined((LandmarkDensity)wp.LandmarkDensity) ? (LandmarkDensity)wp.LandmarkDensity : WorldGenerator.DefaultLandmarkDensity,
                factions.Count == 0 ? null : factions, pollution);
        }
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
        if (Current.Game?.World?.worldObjects == null || Current.Game.World.grid == null)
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
                if (!string.IsNullOrEmpty(dto.OwnerPlayerId))
                    replica.OwnerPlayerId = dto.OwnerPlayerId;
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
