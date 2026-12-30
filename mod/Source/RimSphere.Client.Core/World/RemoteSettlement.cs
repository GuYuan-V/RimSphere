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

    internal string AdditionalHomeOf = string.Empty;
    private bool IsAdditionalHome => !string.IsNullOrEmpty(AdditionalHomeOf);
    private bool IsOwnerOnline => (IsAdditionalHome || ColonistCount >= 0) &&
        TransportersArrivalAction_RimSphereSupport.IsTargetOnline(
            IsAdditionalHome ? AdditionalHomeOf : SettlementKey, OwnerPlayerId);

    public override string Label => string.IsNullOrEmpty(ColonyLabel) ? string.Format(RimText.Get("{0}的殖民地"), OwnerName) : ColonyLabel;
    public override Texture2D ExpandingIcon => Faction.OfPlayerSilentFail?.def?.FactionIcon ??
        FactionDefOf.PlayerColony?.FactionIcon ?? BaseContent.BadTex;
    public override Color ExpandingIconColor => IsOwnerOnline
        ? new(0.9f, 0.78f, 0.28f)
        : new(0.58f, 0.60f, 0.66f);

    public override string GetInspectString()
    {
        var sb = new StringBuilder();
        sb.AppendLine("RimSphere_Inspect_Owner".Translate(OwnerName));
        bool online = IsOwnerOnline;
        sb.AppendLine(online
            ? RimText.Get("状态：在线")
            : RimText.Get("状态：离线（地块受保护，禁止在此建家）"));
        if (ColonistCount >= 0)
            sb.AppendLine("RimSphere_Inspect_Stats".Translate(ColonistCount, Wealth, DaysPassed));
        if (IsAdditionalHome) sb.AppendLine(RimText.Get("附属据点，可直接空投物资。派兵和共管请选主据点。"));
        if (!online || IsAdditionalHome) return sb.ToString().TrimEnd();
        sb.AppendLine(RimSphereRuntime.ServerAllowPvpWar
            ? RimText.Get("服务器模式：敌对（可发起空投/穿梭机进攻）")
            : RimText.Get("服务器模式：和平（禁止玩家间进攻）"));
        if (CoopOpen) sb.AppendLine("RimSphere_Inspect_CoopOpen".Translate());
        if (UnderRaid) sb.AppendLine(RimText.Get("【正在求援！可派兵支援】"));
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

        if (IsAdditionalHome || !RimSphereRuntime.IsConnected ||
            Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            string.Equals(OwnerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase))
            yield break;

        if (Transfer.PawnTransferService.HasAwayPawnsAt(SettlementKey))
        {
            yield return new Command_Action
            {
                defaultLabel = RimText.Get("进入支援基地"),
                defaultDesc = RimText.Get("打开或切回你派出支援小人所在的盟友殖民地。"),
                icon = ContentFinder<Texture2D>.Get("UI/Commands/ShowMap"),
                action = () => Replica.ReplicaClientManager.SwitchToOrSubscribe(SettlementKey, requestControl: true)
            };
            yield return new Command_Action
            {
                defaultLabel = RimText.Get("召回支援小人"),
                defaultDesc = RimText.Get("向宿主机发起归队请求，打包带回最新伤势、经验与战利品。"),
                icon = TexCommand.Install,
                action = () => Transfer.PawnTransferService.RequestRecallAwayPawns(SettlementKey, emergencyOffline: false)
            };
        }
        else if (CoopOpen && IsOwnerOnline)
        {
            yield return new Command_Action
            {
                defaultLabel = RimText.Get("加入共管"),
                defaultDesc = RimText.Get("向该殖民地申请加入实时共管。"),
                icon = TexCommand.Install,
                action = () => RimSphereRuntime.RequestCoopJoin(SettlementKey)
            };
        }
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref SettlementKey, "rs_key", string.Empty);
        Scribe_Values.Look(ref AdditionalHomeOf, "rs_homeOf", string.Empty);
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

    private static bool IsTransientWorldObjectType(Type type)
    {
        for (Type? cur = type; cur != null && cur != typeof(WorldObject); cur = cur.BaseType)
        {
            string n = cur.Name;
            if (n.IndexOf("Shuttle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Traveling", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("TransportPod", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Caravan", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    internal static bool IsSyncableStaticWorldObject(WorldObject? obj)
    {
        if (obj == null || obj.def == null || !obj.Tile.Valid) return false;
        if (obj is Settlement || obj is RemoteSettlement || obj is Replica.LiveReplicaMapParent) return false;
        if (obj is Caravan || obj is TravellingTransporters || obj is RoutePlannerWaypoint || obj is DestroyedSettlement) return false;
        if (obj.Faction?.IsPlayer == true) return false;
        if (obj is MapParent mp && mp.HasMap) return false;
        string defName = obj.def.defName ?? string.Empty;
        if (defName.StartsWith("RimSphere_", StringComparison.OrdinalIgnoreCase)) return false;
        if (IsTransientWorldObjectType(obj.GetType())) return false;
        return true;
    }

    private static string ExtractCustomObjectName(WorldObject obj)
    {
        if (obj is Site site)
        {
            string? custom = site.customLabel;
            if (!string.IsNullOrWhiteSpace(custom)) return custom.Trim();
            return string.Empty;
        }
        // Preserve localized default labels unless the object actually overrides its label.
        try
        {
            string label = obj.Label ?? string.Empty;
            string defLabel = obj.def?.label ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(label) &&
                !string.Equals(label.Trim(), defLabel.Trim(), StringComparison.OrdinalIgnoreCase))
                return label.Trim();
        }
        catch { }
        return string.Empty;
    }

    private static void ApplyCustomObjectName(WorldObject obj, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        string trimmed = name.Trim();
        if (obj is Site site)
        {
            site.customLabel = trimmed;
            return;
        }
        try
        {
            var type = obj.GetType();
            var nameField = HarmonyLib.AccessTools.Field(type, "nameInt")
                ?? HarmonyLib.AccessTools.Field(type, "customLabel")
                ?? HarmonyLib.AccessTools.Field(type, "label");
            if (nameField != null && nameField.FieldType == typeof(string) && !nameField.IsInitOnly)
            {
                nameField.SetValue(obj, trimmed);
                return;
            }
            var nameProp = HarmonyLib.AccessTools.Property(type, "Name");
            if (nameProp != null && nameProp.PropertyType == typeof(string) && nameProp.CanWrite)
                nameProp.SetValue(obj, trimmed);
        }
        catch { }
    }

    private static bool IsOnLayer(PlanetTile tile, PlanetLayer layer) =>
        tile.Valid && tile == new PlanetTile(tile.tileId, layer.LayerID);

    private static void SetWorldObjectTile(WorldObject obj, PlanetTile tile, RimWorld.Planet.World? world = null)
    {
        if (obj.Tile == tile) return;
        var holder = (world ?? Find.World)?.worldObjects;
        if (holder == null)
        {
            obj.Tile = tile;
            return;
        }
        // Update spatial cache cleanly on RimWorld 1.7 when relocating an existing instance.
        bool wasSpawned = obj.Spawned;
        if (wasSpawned)
        {
            try
            {
                holder.Remove(obj);
                obj.Tile = tile;
                holder.Add(obj);
                return;
            }
            catch { }
        }
        obj.Tile = tile;
    }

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

        // Collect settlements and static non-settlement world objects first so every faction they
        // reference (including Hidden or late-modded factions!) gets prioritized into npcFactions.
        var settlementObjs = new List<Settlement>();
        if (Find.World?.worldObjects?.Settlements != null)
        {
            foreach (var s in Find.World.worldObjects.Settlements)
            {
                if (s == null || s.Faction == null || s.Faction.IsPlayer || !s.Tile.Valid || s.Faction.def == null) continue;
                settlementObjs.Add(s);
                if (settlementObjs.Count >= WorldParamsDto.MaxNpcSettlements) break;
            }
        }

        var staticObjs = new List<WorldObject>();
        if (Find.World?.worldObjects?.AllWorldObjects != null)
        {
            foreach (var obj in Find.World.worldObjects.AllWorldObjects)
            {
                if (!IsSyncableStaticWorldObject(obj)) continue;
                staticObjs.Add(obj);
                if (staticObjs.Count >= WorldParamsDto.MaxNpcWorldObjects) break;
            }
        }

        var npcFactions = new List<NpcFactionDto>();
        var factionIndex = new Dictionary<Faction, int>();
        void EnsureFactionCaptured(Faction? f)
        {
            if (f == null || f.IsPlayer || f.def == null) return;
            if (factionIndex.ContainsKey(f)) return;
            if (npcFactions.Count >= WorldParamsDto.MaxNpcFactions) return;
            factionIndex[f] = npcFactions.Count;
            npcFactions.Add(new NpcFactionDto
            {
                DefName = f.def.defName,
                Name = f.Name ?? string.Empty,
                ColorFromSpectrum = f.colorFromSpectrum
            });
        }

        foreach (var s in settlementObjs) EnsureFactionCaptured(s.Faction);
        foreach (var o in staticObjs) EnsureFactionCaptured(o.Faction);

        if (Find.World?.factionManager != null)
        {
            foreach (var f in Find.World.factionManager.AllFactionsListForReading)
            {
                if (f == null || f.IsPlayer || f.Hidden || f.def == null) continue;
                EnsureFactionCaptured(f);
            }
        }

        var npcSettlements = new List<NpcSettlementDto>(settlementObjs.Count);
        var customSettlementDefs = new Dictionary<int, string>();
        for (int i = 0; i < settlementObjs.Count; i++)
        {
            var s = settlementObjs[i];
            int idx = factionIndex.TryGetValue(s.Faction, out int foundIdx) ? foundIdx : -1;
            npcSettlements.Add(new NpcSettlementDto
            {
                FactionIndex = idx,
                FactionDefName = s.Faction.def.defName,
                TileId = s.Tile.tileId,
                LayerId = s.Tile.Layer?.LayerID ?? 0,
                Name = s.Name ?? string.Empty
            });
            if (s.def != null && s.def != RimWorld.WorldObjectDefOf.Settlement && !string.IsNullOrEmpty(s.def.defName))
                customSettlementDefs[i] = s.def.defName;
        }

        var npcWorldObjects = new List<NpcWorldObjectDto>(staticObjs.Count);
        foreach (var obj in staticObjs)
        {
            int idx = obj.Faction != null && factionIndex.TryGetValue(obj.Faction, out int foundIdx) ? foundIdx : -1;
            npcWorldObjects.Add(new NpcWorldObjectDto
            {
                DefName = obj.def.defName,
                FactionIndex = idx,
                FactionDefName = obj.Faction?.def?.defName ?? string.Empty,
                TileId = obj.Tile.tileId,
                LayerId = obj.Tile.Layer?.LayerID ?? 0,
                Name = ExtractCustomObjectName(obj)
            });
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
            NpcSettlements = npcSettlements,
            NpcWorldObjects = npcWorldObjects,
            CustomSettlementDefs = customSettlementDefs
        };
    }

    internal static void ApplyAuthoritativeWorldLayout(RimWorld.Planet.World? world, WorldParamsDto? wp)
    {
        if (world?.grid?.PlanetLayers == null || wp == null) return;
        if (wp.NpcSettlements.Count == 0 && wp.NpcWorldObjects.Count == 0) return;

        var layerIds = new HashSet<int>();
        foreach (var s in wp.NpcSettlements) layerIds.Add(s.LayerId);
        foreach (var o in wp.NpcWorldObjects) layerIds.Add(o.LayerId);

        bool anyDirty = false;
        foreach (int layerId in layerIds)
        {
            if (world.grid.PlanetLayers.TryGetValue(layerId, out var layer) && layer != null)
            {
                if (ApplyAuthoritativeNpcLayer(layer, wp, syncStaticObjects: true, worldOverride: world))
                    anyDirty = true;
            }
        }
        if (anyDirty)
        {
            try { world.renderer?.SetAllLayersDirty(); }
            catch { }
        }
    }

    // Reconcile world objects with the server's latest state.
    internal static bool ApplyAuthoritativeNpcLayer(PlanetLayer layer, WorldParamsDto wp, bool syncStaticObjects = false, RimWorld.Planet.World? worldOverride = null)
    {
        var world = worldOverride ?? Find.World;
        if (world?.factionManager == null || world.worldObjects == null)
            return false;

        var layerBases = new List<(NpcSettlementDto Dto, int GlobalIndex)>();
        for (int i = 0; i < wp.NpcSettlements.Count; i++)
        {
            var b = wp.NpcSettlements[i];
            if (b.LayerId == layer.LayerID)
                layerBases.Add((b, i));
        }
        var layerStatic = syncStaticObjects
            ? wp.NpcWorldObjects.Where(o => o.LayerId == layer.LayerID && !string.IsNullOrEmpty(o.DefName)).ToList()
            : new List<NpcWorldObjectDto>();

        if (layerBases.Count == 0 && layerStatic.Count == 0)
            return false;

        bool changed = false;

        // Include ALL non-player factions (including Hidden!) so modded/hidden faction bases are never dropped.
        var existingByDef = new Dictionary<string, Queue<Faction>>(StringComparer.Ordinal);
        foreach (var f in world.factionManager.AllFactionsListForReading)
        {
            if (f == null || f.IsPlayer || f.def == null) continue;
            if (!existingByDef.TryGetValue(f.def.defName, out var queue))
            {
                queue = new Queue<Faction>();
                existingByDef[f.def.defName] = queue;
            }
            queue.Enqueue(f);
        }

        Faction? CreateAndRegisterFaction(string defName, string? name = null, float? color = null)
        {
            if (string.IsNullOrEmpty(defName)) return null;
            var def = DefDatabase<FactionDef>.GetNamedSilentFail(defName);
            if (def == null) return null;
            try
            {
                var created = FactionGenerator.NewGeneratedFaction(layer, new FactionGeneratorParms(def));
                if (!string.IsNullOrWhiteSpace(name)) created.Name = name;
                if (color.HasValue && float.IsFinite(color.Value)) created.colorFromSpectrum = Mathf.Clamp01(color.Value);
                world.factionManager.Add(created);
                return created;
            }
            catch (Exception ex)
            {
                RimSphereLog.Warn("WORLD", $"补充权威派系「{defName}」失败：{ex.Message}");
                return null;
            }
        }

        var resolvedFactions = new Faction?[wp.NpcFactions.Count];
        for (int i = 0; i < wp.NpcFactions.Count; i++)
        {
            var fd = wp.NpcFactions[i];
            if (string.IsNullOrEmpty(fd.DefName)) continue;
            Faction? fac = existingByDef.TryGetValue(fd.DefName, out var q) && q.Count > 0
                ? q.Dequeue()
                : CreateAndRegisterFaction(fd.DefName, fd.Name, fd.ColorFromSpectrum);

            if (fac != null)
            {
                if (!string.IsNullOrWhiteSpace(fd.Name))
                    fac.Name = fd.Name;
                if (float.IsFinite(fd.ColorFromSpectrum))
                    fac.colorFromSpectrum = Mathf.Clamp01(fd.ColorFromSpectrum);
                resolvedFactions[i] = fac;
            }
        }

        var fallbackFactionCache = new Dictionary<string, Faction>(StringComparer.Ordinal);
        Faction? ResolveFaction(int factionIndex, string factionDefName)
        {
            if (factionIndex >= 0 && factionIndex < resolvedFactions.Length && resolvedFactions[factionIndex] != null)
                return resolvedFactions[factionIndex];
            if (string.IsNullOrEmpty(factionDefName)) return null;
            if (fallbackFactionCache.TryGetValue(factionDefName, out var cached)) return cached;
            var existing = world.factionManager.AllFactionsListForReading
                .FirstOrDefault(f => f != null && !f.IsPlayer && f.def?.defName == factionDefName);
            existing ??= CreateAndRegisterFaction(factionDefName);
            if (existing != null) fallbackFactionCache[factionDefName] = existing;
            return existing;
        }

        if (layerBases.Count > 0)
        {
            var localBases = world.worldObjects.Settlements
                .Where(s => s != null && s.Faction != null && !s.Faction.IsPlayer && IsOnLayer(s.Tile, layer) && !s.HasMap)
                .ToList();

            // Fast idempotency check: skip settlement rebuild if this layer already matches 1:1.
            bool basesMatch = localBases.Count == layerBases.Count;
            if (basesMatch)
            {
                var localSet = new HashSet<(int TileId, string FacDef, string Name)>();
                foreach (var s in localBases)
                    localSet.Add((s.Tile.tileId, s.Faction.def?.defName ?? string.Empty, s.Name ?? string.Empty));
                foreach (var (b, _) in layerBases)
                {
                    if (!localSet.Contains((b.TileId, b.FactionDefName ?? string.Empty, b.Name ?? string.Empty)))
                    {
                        basesMatch = false;
                        break;
                    }
                }
            }

            if (!basesMatch)
            {
                changed = true;
                var available = new List<Settlement>(localBases);
                var used = new HashSet<Settlement>();
                var occupied = new HashSet<int>();
                foreach (var existing in world.worldObjects.Settlements)
                {
                    if (existing != null && IsOnLayer(existing.Tile, layer) && (existing.HasMap || existing.Faction?.IsPlayer == true))
                        occupied.Add(existing.Tile.tileId);
                }

                // Clear all unused local NPC settlements first so relocations never collide with stale tiles.
                foreach (var old in localBases)
                {
                    try { world.worldObjects.Remove(old); }
                    catch { }
                }

                int placed = 0;
                var skippedReasons = new List<string>();
                for (int i = 0; i < layerBases.Count; i++)
                {
                    var (b, globalIdx) = layerBases[i];
                    if (b.TileId < 0 || b.TileId >= layer.TilesCount)
                    {
                        skippedReasons.Add(string.Format(RimText.Get("tile={0}越界"), b.TileId));
                        continue;
                    }
                    if (!occupied.Add(b.TileId))
                    {
                        skippedReasons.Add(string.Format(RimText.Get("tile={0}已被占用({1})"), b.TileId, b.Name));
                        continue;
                    }

                    Faction? fac = ResolveFaction(b.FactionIndex, b.FactionDefName);
                    if (fac == null)
                    {
                        skippedReasons.Add(string.Format(RimText.Get("缺少派系{0}({1})"), b.FactionDefName, b.Name));
                        continue;
                    }

                    string? customDefName = wp.CustomSettlementDefs != null &&
                        wp.CustomSettlementDefs.TryGetValue(globalIdx, out var cd) ? cd : null;
                    WorldObjectDef targetDef = (!string.IsNullOrEmpty(customDefName)
                        ? DefDatabase<WorldObjectDef>.GetNamedSilentFail(customDefName)
                        : null) ?? RimWorld.WorldObjectDefOf.Settlement;

                    try
                    {
                        Settlement? reused = available.FirstOrDefault(s =>
                            !used.Contains(s) && s.def == targetDef &&
                            s.Faction?.def?.defName == b.FactionDefName &&
                            string.Equals(s.Name, b.Name, StringComparison.Ordinal))
                            ?? available.FirstOrDefault(s =>
                                !used.Contains(s) && s.def == targetDef &&
                                s.Faction?.def?.defName == b.FactionDefName);

                        Settlement stl;
                        if (reused != null)
                        {
                            used.Add(reused);
                            stl = reused;
                            stl.SetFaction(fac);
                            stl.Tile = new PlanetTile(b.TileId, layer);
                            if (!string.IsNullOrEmpty(b.Name)) stl.Name = b.Name;
                        }
                        else
                        {
                            stl = (Settlement)WorldObjectMaker.MakeWorldObject(targetDef);
                            stl.SetFaction(fac);
                            stl.Tile = new PlanetTile(b.TileId, layer);
                            stl.Name = string.IsNullOrEmpty(b.Name) ? SettlementNameGenerator.GenerateSettlementName(stl) : b.Name;
                        }
                        world.worldObjects.Add(stl);
                        placed++;
                    }
                    catch (Exception ex)
                    {
                        skippedReasons.Add(string.Format(RimText.Get("tile={0}异常:{1}"), b.TileId, ex.Message));
                        RimSphereLog.Warn("WORLD", $"放置权威据点（tile={b.TileId}，def={b.FactionDefName}，name={b.Name}）失败：{ex.Message}");
                    }
                }

                if (skippedReasons.Count > 0)
                    RimSphereLog.Warn("WORLD", $"星球图层 {layer.LayerID} 权威据点同步有 {skippedReasons.Count} 处跳过：{string.Join("；", skippedReasons.Take(6))}");
                RimSphereLog.Info("WORLD", $"已同步星球图层 {layer.LayerID} 权威派系与据点：{placed}/{layerBases.Count}");
            }
        }

        if (syncStaticObjects && (layerStatic.Count > 0 || wp.NpcWorldObjects.Count > 0))
        {
            var localStatic = world.worldObjects.AllWorldObjects
                .Where(o => IsOnLayer(o.Tile, layer) && IsSyncableStaticWorldObject(o))
                .ToList();

            bool staticMatch = localStatic.Count == layerStatic.Count;
            if (staticMatch)
            {
                var localKeys = localStatic
                    .Select(o => (o.def.defName, o.Tile.tileId, o.Faction?.def?.defName ?? string.Empty))
                    .OrderBy(k => k.defName, StringComparer.Ordinal).ThenBy(k => k.tileId)
                    .ToList();
                var targetKeys = layerStatic
                    .Select(o => (o.DefName, o.TileId, o.FactionDefName ?? string.Empty))
                    .OrderBy(k => k.DefName, StringComparer.Ordinal).ThenBy(k => k.TileId)
                    .ToList();
                for (int i = 0; i < localKeys.Count; i++)
                {
                    if (localKeys[i] != targetKeys[i])
                    {
                        staticMatch = false;
                        break;
                    }
                }
            }

            if (!staticMatch)
            {
                changed = true;
                var poolByDef = new Dictionary<string, List<WorldObject>>(StringComparer.Ordinal);
                foreach (var obj in localStatic)
                {
                    string key = obj.def.defName;
                    if (!poolByDef.TryGetValue(key, out var list))
                    {
                        list = new List<WorldObject>();
                        poolByDef[key] = list;
                    }
                    list.Add(obj);
                }

                var kept = new HashSet<WorldObject>();
                int moved = 0, created = 0, removed = 0;
                // First pass: relocate existing same-def instances to preserve mod-specific comps & SiteParts.
                foreach (var dto in layerStatic)
                {
                    if (dto.TileId < 0 || dto.TileId >= layer.TilesCount) continue;
                    var targetTile = new PlanetTile(dto.TileId, layer);
                    WorldObject? pick = null;
                    if (poolByDef.TryGetValue(dto.DefName, out var list) && list.Count > 0)
                    {
                        pick = list.FirstOrDefault(o => !kept.Contains(o) && o.Tile.tileId == dto.TileId)
                            ?? list.FirstOrDefault(o => !kept.Contains(o) && !string.IsNullOrEmpty(dto.Name) &&
                                string.Equals(ExtractCustomObjectName(o), dto.Name, StringComparison.Ordinal))
                            ?? list.FirstOrDefault(o => !kept.Contains(o));
                    }

                    Faction? fac = !string.IsNullOrEmpty(dto.FactionDefName) || dto.FactionIndex >= 0
                        ? ResolveFaction(dto.FactionIndex, dto.FactionDefName)
                        : null;

                    if (pick != null)
                    {
                        kept.Add(pick);
                        if (pick.Tile != targetTile)
                        {
                            SetWorldObjectTile(pick, targetTile, world);
                            moved++;
                        }
                        if (fac != null && pick.Faction != fac)
                        {
                            try { pick.SetFaction(fac); }
                            catch { }
                        }
                        if (!string.IsNullOrEmpty(dto.Name))
                            ApplyCustomObjectName(pick, dto.Name);
                    }
                    else
                    {
                        var def = DefDatabase<WorldObjectDef>.GetNamedSilentFail(dto.DefName);
                        if (def == null) continue;
                        // Never synthesize a blank Site without SiteParts (Site.get_MainSitePartDef throws NRE when empty).
                        if (def.worldObjectClass != null && typeof(Site).IsAssignableFrom(def.worldObjectClass))
                            continue;
                        try
                        {
                            var made = WorldObjectMaker.MakeWorldObject(def);
                            if (fac != null)
                            {
                                try { made.SetFaction(fac); }
                                catch { }
                            }
                            made.Tile = targetTile;
                            if (!string.IsNullOrEmpty(dto.Name))
                                ApplyCustomObjectName(made, dto.Name);
                            world.worldObjects.Add(made);
                            kept.Add(made);
                            created++;
                        }
                        catch (Exception ex)
                        {
                            RimSphereLog.Warn("WORLD", $"创建权威静态世界站点（def={dto.DefName}，tile={dto.TileId}）失败：{ex.Message}");
                        }
                    }
                }

                // Second pass: remove excess local static objects not present on host.
                foreach (var obj in localStatic)
                {
                    if (kept.Contains(obj)) continue;
                    try
                    {
                        world.worldObjects.Remove(obj);
                        removed++;
                    }
                    catch { }
                }

                RimSphereLog.Info("WORLD", $"已同步星球图层 {layer.LayerID} 静态世界站点：共 {kept.Count}/{layerStatic.Count}（迁移 {moved}，补建 {created}，清理 {removed}）");
            }
        }

        return changed;
    }

    internal static RimWorld.Planet.World Generate(WorldParamsDto wp)
    {
        var factions = wp.FactionDefs.Take(WorldParamsDto.MaxNpcFactions).Select(DefDatabase<FactionDef>.GetNamedSilentFail)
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
        // Bind Current.Game.World before post-gen world object sync so third-party WorldObject
        // helpers (and PlanetTile.Layer lookups inside holder.Add/Remove) never see a null Find.World.
        if (Current.Game != null && Current.Game.World == null)
            Current.Game.World = world;
        ApplyAuthoritativeWorldLayout(world, wp);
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

    // Keep remote settlements separate from locally owned tiles.
    public static void SyncRemoteSettlements(IReadOnlyList<SettlementInfoDto> settlements, string localPlayerId)
    {
        if (Current.Game?.World?.worldObjects == null || Current.Game.World.grid == null)
            return;

        var replica = Replica.ReplicaClientManager.ActiveParent;
        // One save may own many tiles, including when only its offline claims
        // are listed. A marker belongs to a tile, not to the whole save. A
        // lookup also lets the next sync recover duplicated legacy markers.
        var existing = Find.WorldObjects.AllWorldObjects.OfType<RemoteSettlement>().ToList();
        var byTile = existing.ToLookup(m => m.Tile);
        var retained = new HashSet<RemoteSettlement>();

        foreach (var (dto, additionalHomeOf) in LandClient.WithAdditionalMarkers(settlements))
        {
            if (string.Equals(dto.OwnerPlayerId, localPlayerId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (replica != null && string.Equals(dto.SettlementKey, replica.SettlementKey, StringComparison.OrdinalIgnoreCase) &&
                (dto.ColonistCount >= 0 || (replica.Tile.tileId == dto.TileId && replica.Tile.Layer.LayerID == dto.LayerId)))
            {
                replica.SettlementLabel = dto.SettlementName;
                if (!string.IsNullOrEmpty(dto.OwnerPlayerId))
                    replica.OwnerPlayerId = dto.OwnerPlayerId;
                continue;
            }
            if (!ValidTile(dto.TileId, dto.LayerId))
                continue;

            var tile = new PlanetTile(dto.TileId, dto.LayerId);
            var marker = byTile[tile].FirstOrDefault();
            if (marker == null)
            {
                try
                {
                    marker = (RemoteSettlement)WorldObjectMaker.MakeWorldObject(RimSphereDefOf.RimSphere_RemoteSettlement);
                    marker.Tile = tile;
                    Find.WorldObjects.Add(marker);
                }
                catch (Exception error)
                {
                    RimSphereLog.Warn("WORLD", $"据点标记创建失败 {dto.LayerId}/{dto.TileId}：{error.Message}");
                    continue;
                }
            }

            retained.Add(marker);
            marker.SettlementKey = dto.SettlementKey;
            marker.AdditionalHomeOf = additionalHomeOf;
            marker.OwnerPlayerId = dto.OwnerPlayerId;
            marker.OwnerName = dto.OwnerName;
            marker.ColonyLabel = dto.SettlementName;
            marker.ColonistCount = dto.ColonistCount;
            marker.Wealth = dto.Wealth;
            marker.DaysPassed = dto.DaysPassed;
            marker.CoopOpen = dto.CoopOpen;
            marker.UnderRaid = dto.UnderRaid;
        }

        foreach (var stale in existing.Where(m => !retained.Contains(m)))
        {
            Find.WorldObjects.Remove(stale);
        }
    }
}
