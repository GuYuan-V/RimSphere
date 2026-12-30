using HarmonyLib;
using RimSphere.Client;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    private static void SingleManagement(Map map, Pawn p)
    {
        if (!checkSingle || !owner || map != singleHome || !map.IsPlayerHome || ReplicaClientManager.HasActiveReplica ||
            RimSphereRuntime.IsConnected || !Find.TickManager.Paused)
            throw new InvalidOperationException("Management tests require the paused offline probe map.");
        if (ThemedAreas) SingleStep("THEMED_PATCHES", () =>
            SingleAssert("THEMED_PATCH_ORDER", VerifyThemedRouting()));
        SingleStep("RESEARCH", () => SingleResearch(map));
        SingleStep("HOME", () => SingleHomeArea(map));
        SingleStep("ALLOWED_AREA", () => SingleAllowed(map, p));
        SingleStep("SHELVES", () => SingleShelves(map));
        SingleStep("BED", () => SingleBed(map, p));
        SingleStep("HEATER", () => SingleClimate(map, "Heater", 3000));
        SingleStep("COOLER", () => SingleClimate(map, "Cooler", -10000));
        SingleStep("GROWTH", () => SingleGrowth(map, p));
        SingleStep("INVENTORY", () => SingleInventory(map, p));
        SingleStep("BOOKS", CheckReplicaBooks);
        SingleStep("MULTIPAGE", () => SingleItemPages(map, p));
        SingleStep("MEDICAL", () => SingleMedical(map, p));
        SingleStep("ANIMALS", () => SingleAnimals(map, p));
        SingleStep("POLICIES", () => SinglePolicyCommands(p));
    }

    private static void CheckReplicaBooks()
    {
        var items = WorkType("ReplicaItemSync");
        var create = AccessTools.Method(items, "MakeDisplayThing");
        var quality = AccessTools.Method(items, "ApplyDisplayQuality");
        var generations = AccessTools.Field(typeof(Book), "generations");
        foreach (var defName in new[] { "TextBook", "Map" })
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            if (def == null && defName == "Map" && !ModsConfig.OdysseyActive) continue;
            var book = (Book)create.Invoke(null, [def, null])!;
            string title = book.Title;
            if (book.TryGetComp<CompQuality>() is { } comp)
            {
                foreach (int level in new[] { 1, 5, 0, 3 })
                {
                    quality.Invoke(null, [book, level]);
                    SingleAssert($"MIRROR_BOOK_{defName}_QUALITY_{level}", (int)comp.Quality == level);
                }
            }
            SingleAssert($"MIRROR_BOOK_{defName}_NO_AUTHOR", (int)generations.GetValue(book)! == 0 &&
                !string.IsNullOrWhiteSpace(title) && book.Title == title);
        }
    }

    // Round-trip the actual control payload before invoking the host's handlers.
    // This tests decoding and game-side validation, without claiming relay/permission coverage.
    private static bool ManagementOrder(Map map, RemoteCommandPacket order)
    {
        order.RequestId = Guid.NewGuid().ToString("N");
        order.SettlementKey = Current.Game.GetComponent<RimSphereGameComponent>().SettlementKey;
        order.SenderPlayerId = "probe";
        order.MayControlHostPawns = true;
        var reader = new BinaryPackReader(PacketRegistry.SerializePayload(order));
        var cmd = RemoteCommandPacket.Read(ref reader);
        if (reader.Remaining != 0 || cmd.Kind != order.Kind) throw new InvalidDataException();
        string handler = cmd.Kind switch
        {
            RemoteCommandKind.SetResearchProject => "ReplicaResearchSync",
            RemoteCommandKind.EditZone => "ReplicaZoneSync",
            RemoteCommandKind.EditPawn => "ReplicaPawnSync",
            RemoteCommandKind.EditBed => "ReplicaBedEdits",
            RemoteCommandKind.EditGrower => "ReplicaFieldSync",
            _ => throw new ArgumentOutOfRangeException()
        };
        var type = typeof(ReplicaClientManager).Assembly.GetType("RimSphere.Client.Replica." + handler, true)!;
        return AccessTools.Method(type, "Execute", [typeof(Map), typeof(RemoteCommandPacket)])
            .Invoke(null, [map, cmd]) == null;
    }

    private static T SingleBuilding<T>(Map map, string name) where T : Building
    {
        var def = DefDatabase<ThingDef>.GetNamed(name);
        var at = GenRadial.RadialCellsAround(singleOrigin, 50, false).First(center =>
            GenAdj.OccupiedRect(center, Rot4.North, def.size).All(cell =>
                cell.InBounds(map) && !cell.Fogged(map) && cell.Standable(map) &&
                cell.GetThingList(map).All(t => t is Plant { sown: false }) && map.zoneManager.ZoneAt(cell) == null));
        var building = (T)ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.WoodLog : null);
        building.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(building, at, map, Rot4.North);
        return building;
    }

    // Read the installed research UI's own choices independently of the
    // replica sampler. Both the offline and the two-client test use this.
    private static ResearchProjectDef FixtureResearch(ResearchProjectDef? previous, out ResearchProjectDef? unoffered)
    {
        var manager = Find.ResearchManager;
        bool Eligible(ResearchProjectDef t) => t != previous && t.knowledgeCategory == null && t.baseCost > 0 &&
            t.Cost - manager.GetProgress(t) > 2 && (t.tab == null || manager.TabInfoVisible(t.tab)) &&
            !t.IsHidden && t.CanStartNow;
        IEnumerable<ResearchProjectDef> pool = DefDatabase<ResearchProjectDef>.AllDefsListForReading;
        unoffered = null;
        var utility = AccessTools.TypeByName("CM_Semi_Random_Research.SemiRandomResearchUtility");
        if (utility?.GetProperty("IsControllingResearchSelection")?.GetValue(null) is true)
        {
            var tracker = utility.GetProperty("Tracker")!.GetValue(null)!;
            var type = tracker.GetType();
            var offers = ((IEnumerable<ResearchProjectDef>)type.GetMethod("GetCurrentlyAvailableProjects")!
                .Invoke(tracker, null)!).ToArray();
            var allowed = type.GetMethod("PlayerCanStartProject")!;
            var category = type.GetMethod("GetCategoryKey", [typeof(ResearchProjectDef)])!;
            var commission = utility.Assembly.GetType("CM_Semi_Random_Research.Compatibility")?
                .GetMethod("IsCommissionProject", [typeof(ResearchProjectDef)]);
            unoffered = pool.FirstOrDefault(t => Eligible(t) && !offers.Contains(t) &&
                commission?.Invoke(null, [t]) is not true);
            pool = offers.Where(t => category.Invoke(null, [t]) as string == "Standard" &&
                allowed.Invoke(tracker, [t]) is true).ToArray();
            Log($"RESEARCH_OFFERS total={offers.Length} choices={string.Join(",", pool.Select(t => t.defName))}");
        }
        return pool.FirstOrDefault(Eligible) ??
            throw new InvalidOperationException("Research UI has no eligible standard project");
    }

    private static void SingleResearch(Map map)
    {
        var home = Current.Game.GetComponent<RimSphereGameComponent>();
        var oldKey = home.SettlementKey;
        var manager = Find.ResearchManager;
        var previous = manager.GetProject();
        var bench = SingleBuilding<Building>(map, "SimpleResearchBench");
        try
        {
            if (string.IsNullOrEmpty(oldKey)) home.SettlementKey = "offline-research";
            bool Request(ResearchProjectDef selection, bool start, string expected) => ManagementOrder(map, new()
            {
                Kind = RemoteCommandKind.SetResearchProject, BoolFlag = start,
                DefName = selection.defName, StuffDefName = expected
            });
            ReplicaResearch Read()
            {
                using var writer = new BinaryPackWriter();
                ReplicaResearch.Write(writer, SingleCapture<ReplicaResearch>("ReplicaResearchSync", map, false));
                var reader = new BinaryPackReader(writer.WrittenSpan);
                return ReplicaResearch.Read(ref reader)!;
            }
            var project = FixtureResearch(previous, out var unoffered);
            if (unoffered != null)
                SingleAssert("RESEARCH_UNOFFERED_REJECTED",
                    !Request(unoffered, true, previous?.defName ?? "") && manager.GetProject() == previous &&
                    !Read().Projects.Any(r => r.DefName == unoffered.defName && r.Flags.HasFlag(ReplicaResearchFlags.CanStart)));
            Log($"SINGLE_RESEARCH project={project.defName} previous={previous?.defName}");
            SingleAssert("RESEARCH_OFFER", Read().Projects.Any(r => r.DefName == project.defName &&
                r.Flags.HasFlag(ReplicaResearchFlags.CanStart)));
            bool Active(ReplicaResearchProject item) => item.DefName == project.defName &&
                item.Flags.HasFlag(ReplicaResearchFlags.Current);
            SingleAssert("RESEARCH_START", Request(project, true, previous?.defName ?? "") && manager.GetProject() == project &&
                Read().Projects.Any(Active));
            SingleAssert("RESEARCH_STALE_STOP", !Request(project, false, "") && manager.GetProject() == project);
            float before = manager.GetProgress(project);
            manager.AddProgress(project, 1f);
            float after = manager.GetProgress(project);
            SingleAssert("RESEARCH_PROGRESS", after > before && Read().Projects.Any(r => Active(r) && r.Progress == after));
            SingleAssert("RESEARCH_STOP", Request(project, false, project.defName) && manager.GetProject() == null &&
                Read().Projects.Any(r => r.DefName == project.defName && !Active(r) && r.Progress == after));
        }
        finally
        {
            home.SettlementKey = oldKey;
            if (manager.GetProject() is { } current && current != previous) manager.StopProject(current);
            if (previous != null && manager.GetProject() != previous) manager.SetCurrentProject(previous);
            bench.DeSpawn();
        }
    }

    private static ReplicaZones.Layer ManagementZones(Map map) =>
        SingleCapture<ReplicaZones>("ReplicaZoneSync", map, false).Unpack();

    private static bool ZoneOrder(Map map, ReplicaZoneEdit edit) => ManagementOrder(map, new()
    {
        Kind = RemoteCommandKind.EditZone, ZoneEdit = edit,
        PawnIds = edit.RequiresPawnControl ? [edit.PawnId] : []
    });

    private static void SingleHomeArea(Map map)
    {
        var home = map.areaManager.Home;
        var cell = GenRadial.RadialCellsAround(singleOrigin, 50, false).First(c => c.InBounds(map) && !c.Fogged(map) && !home[c]);
        int index = map.cellIndices.CellToIndex(cell);
        SingleAssert("HOME_ADD", ZoneOrder(map, new() { Action = ZoneAction.HomeAdd, Cells = [index] }) &&
            home[cell] && ManagementZones(map).Home.Contains(index));
        SingleAssert("HOME_REMOVE", ZoneOrder(map, new() { Action = ZoneAction.HomeRemove, Cells = [index] }) &&
            !home[cell] && !ManagementZones(map).Home.Contains(index));
    }

    private static void SingleAllowed(Map map, Pawn p)
    {
        var areas = map.areaManager;
        var before = areas.AllAreas.OfType<Area_Allowed>().ToHashSet();
        bool created = ZoneOrder(map, new() { Action = ZoneAction.AreaCreate });
        var zone = areas.AllAreas.OfType<Area_Allowed>().Single(a => !before.Contains(a));
        var previous = p.playerSettings.AreaRestrictionInPawnCurrentMap;
        int id = zone.ID, first = map.cellIndices.CellToIndex(p.Position), second = map.cellIndices.CellToIndex(SingleCell(map));
        ReplicaZones.Allowed Copy() => ManagementZones(map).Areas.Single(a => a.Id == id);
        bool Assign(int area, Area? expected) => ZoneOrder(map, new()
        {
            Action = ZoneAction.AssignPawn, ZoneId = area, PawnId = p.thingIDNumber
        }) && p.playerSettings.AreaRestrictionInPawnCurrentMap == expected &&
            ManagementZones(map).Assignments.Any(a => a.PawnId == p.thingIDNumber && a.AreaId == area);
        try
        {
            SingleAssert("AREA_CREATE", created && Copy().Cells.Length == 0);
            SingleAssert("AREA_RENAME", ZoneOrder(map, new() { Action = ZoneAction.AreaRename, ZoneId = id, Name = "ProbeArea" }) &&
                zone.Label == "ProbeArea" && Copy().Label == "ProbeArea");
            int[] cells = [Math.Min(first, second), Math.Max(first, second)];
            SingleAssert("AREA_PAINT", ZoneOrder(map, new() { Action = ZoneAction.AreaAdd, ZoneId = id, Cells = cells }) &&
                zone[first] && zone[second] && Copy().Cells.SequenceEqual(cells));
            if (ThemedAreas) CheckLocalThemedCopy(map, zone);
            SingleAssert("AREA_ERASE", ZoneOrder(map, new() { Action = ZoneAction.AreaRemove, ZoneId = id, Cells = [second] }) &&
                !zone[second] && Copy().Cells.SequenceEqual([first]));
            SingleAssert("AREA_ASSIGN", Assign(id, zone));
            SingleAssert("AREA_HOME", Assign(ReplicaZones.HomeArea, areas.Home));
            SingleAssert("AREA_UNRESTRICTED", Assign(ReplicaZones.Unrestricted, null));
            SingleAssert("AREA_DELETE", ZoneOrder(map, new() { Action = ZoneAction.AreaDelete, ZoneId = id }) &&
                !areas.AllAreas.Contains(zone) && ManagementZones(map).Areas.All(a => a.Id != id));
            SingleAssert("AREA_REJECT_DELETED", !ZoneOrder(map, new()
                { Action = ZoneAction.AssignPawn, ZoneId = id, PawnId = p.thingIDNumber }) &&
                p.playerSettings.AreaRestrictionInPawnCurrentMap == null);
        }
        finally
        {
            p.playerSettings.AreaRestrictionInPawnCurrentMap = previous;
            if (areas.AllAreas.Contains(zone)) zone.Delete();
        }
    }

    private static void SingleShelves(Map map)
    {
        var shelf = SingleBuilding<Building_Storage>(map, "ShelfSmall");
        var spare = SingleBuilding<Building_Storage>(map, "ShelfSmall");
        int a = shelf.thingIDNumber, b = spare.thingIDNumber;
        try
        {
            var change = new ReplicaZoneEdit
            {
                Action = ZoneAction.ShelfSettings, ZoneId = a, Name = shelf.def.defName,
                Priority = (byte)StoragePriority.Low, Allow = [ThingDefOf.Steel.defName],
                Disallow = [ThingDefOf.WoodLog.defName]
            };
            SingleAssert("SHELF_PRIORITY_FILTER", ZoneOrder(map, change) && shelf.settings.Priority == StoragePriority.Low &&
                shelf.settings.filter.Allows(ThingDefOf.Steel) && !shelf.settings.filter.Allows(ThingDefOf.WoodLog) &&
                ManagementZones(map).Shelves.Any(s => s.ThingId == a && s.Priority == change.Priority &&
                    s.Filter.Allowed.Contains(ThingDefOf.Steel.defName) && !s.Filter.Allowed.Contains(ThingDefOf.WoodLog.defName)));
            SingleAssert("SHELF_REJECT_INVALID", !ZoneOrder(map, change with
                { Priority = (byte)StoragePriority.Critical, Allow = ["ProbeMissingThing"] }) &&
                shelf.settings.Priority == StoragePriority.Low && shelf.settings.filter.Allows(ThingDefOf.Steel));
            bool linked = ZoneOrder(map, new() { Action = ZoneAction.ShelfLink, ZoneId = -1, ShelfIds = [a, b] });
            var group = ManagementZones(map).Groups.Single(g => g.Members.Any(m => m.ThingId == a));
            var members = group.Members.Select(m => m.ThingId).ToArray();
            SingleAssert("SHELF_LINK", linked && shelf.storageGroup != null && spare.storageGroup == shelf.storageGroup &&
                members.Length == 2 && members.Contains(b) && group.Priority == change.Priority);
            SingleAssert("SHELF_GROUP_PRIORITY", ZoneOrder(map, new()
                { Action = ZoneAction.GroupSettings, ZoneId = group.Id, ExpectedMembers = members,
                  Priority = (byte)StoragePriority.Critical }) &&
                spare.GetStoreSettings().Priority == StoragePriority.Critical &&
                ManagementZones(map).Groups.Any(g => g.Id == group.Id && g.Priority == (byte)StoragePriority.Critical));
            SingleAssert("SHELF_GROUP_REJECT_STALE", !ZoneOrder(map, change) &&
                shelf.GetStoreSettings().Priority == StoragePriority.Critical);
            SingleAssert("SHELF_UNLINK", ZoneOrder(map, new() { Action = ZoneAction.ShelfUnlink,
                ZoneId = group.Id, ExpectedMembers = members, ShelfIds = [b] }) &&
                spare.storageGroup == null && ManagementZones(map).Shelves.Any(s => s.ThingId == b &&
                    s.Priority == (byte)StoragePriority.Critical));
        }
        finally { shelf.DeSpawn(); spare.DeSpawn(); }
    }

    private static void SingleBed(Map map, Pawn p)
    {
        var bed = SingleBuilding<Building_Bed>(map, "Bed");
        ReplicaBed Copy() => SingleCapture<ReplicaSleep>("ReplicaSleepSync", map, false)
            .Beds.Single(b => b.BedId == bed.thingIDNumber);
        bool Request(string action, int value = 0) => ManagementOrder(map, new()
        {
            Kind = RemoteCommandKind.EditBed, ClickedThingIds = [bed.thingIDNumber], Label = action,
            IntValue = value, PawnIds = action == "Medical" ? [] : [p.thingIDNumber]
        });
        var original = p.ownership.OwnedBed;
        try
        {
            SingleAssert("BED_MEDICAL", Request("Medical", 1) && bed.Medical && Copy().Medical);
            SingleAssert("BED_MEDICAL_REJECT_OWNER", !Request("Assign") && Copy().Owners.Count == 0);
            SingleAssert("BED_NORMAL", Request("Medical") && !bed.Medical && !Copy().Medical);
            SingleAssert("BED_ASSIGN", Request("Assign", original?.thingIDNumber ?? 0) && p.ownership.OwnedBed == bed &&
                Copy().Owners.Any(o => o.PawnId == p.thingIDNumber));
            SingleAssert("BED_RELEASE", Request("Release") && p.ownership.OwnedBed == null && Copy().Owners.Count == 0);
        }
        finally
        {
            bed.DeSpawn();
            if (original != null && p.ownership.OwnedBed != original) original.CompAssignableToPawn.TryAssignPawn(p);
        }
    }

    private static void SingleClimate(Map map, string def, int delta)
    {
        var heater = SingleBuilding<Building>(map, def);
        string prefix = def == "Heater" ? "" : "COOLER_";
        var temp = heater.GetComp<CompTempControl>();
        var flick = heater.GetComp<CompFlickable>();
        bool Request(string action, int value) => ManagementOrder(map, new()
        {
            Kind = RemoteCommandKind.EditGrower, ClickedThingIds = [heater.thingIDNumber], Label = action, IntValue = value
        });
        ReplicaFields.Structure Copy() => SingleCapture<ReplicaFields>("ReplicaFieldSync", map)
            .Buildings.Single(b => b.Id == heater.thingIDNumber);
        try
        {
            float before = temp.TargetTemperature;
            SingleAssert(def.ToUpperInvariant() + "_TARGET", Request("Temperature", delta) && temp.TargetTemperature == before + delta / 1000f &&
                Copy() is var state && (state.State & 16) != 0 && state.Target == before + delta / 1000f);
            SingleAssert(def.ToUpperInvariant() + "_RESET", Request("Temperature", 0) && temp.TargetTemperature == 21 && Copy().Target == 21);
            bool on = flick.SwitchIsOn;
            SingleAssert(prefix + "FLICK_PENDING", Request("Flick", on ? 0 : 1) && flick.WantsFlick() && flick.SwitchIsOn == on &&
                (Copy().State & (4 | 8 | 64)) == (on ? 4 | 8 : 4 | 64));
            SingleAssert(prefix + "FLICK_CANCEL", Request("Flick", on ? 1 : 0) && !flick.WantsFlick() &&
                map.designationManager.DesignationOn(heater, DesignationDefOf.Flick) == null);
            SingleAssert(prefix + "FLICK_RETRY", Request("Flick", on ? 0 : 1) && Request("Flick", on ? 0 : 1) &&
                flick.WantsFlick() && map.designationManager.DesignationOn(heater, DesignationDefOf.Flick) != null);
            if (flick.WantsFlick()) flick.DoFlick();
            FlickUtility.UpdateFlickDesignation(heater);
            SingleAssert(prefix + "FLICK_APPLIED", flick.SwitchIsOn != on && !flick.WantsFlick() &&
                (Copy().State & (4 | 8 | 64)) == (on ? 4 : 4 | 8 | 64));
            heater.HitPoints -= 5;
            SingleAssert(prefix + "BUILDING_HP", Copy().Health == heater.HitPoints && heater.HitPoints < heater.MaxHitPoints);
        }
        finally { heater.DeSpawn(); }
    }

    private static void SingleGrowth(Map map, Pawn p)
    {
        var cell = SingleCell(map);
        map.terrainGrid.SetTerrain(cell, TerrainDefOf.Soil);
        var crop = (Plant)GenSpawn.Spawn(DefDatabase<ThingDef>.GetNamed("Plant_Rice"), cell, map);
        crop.sown = true;
        var id = crop.thingIDNumber;
        List<ReplicaFields.Crop> Rows() => SingleCapture<ReplicaFields>("ReplicaFieldSync", map).Crops;
        crop.Growth = 0.1f;
        var early = Rows().Single(t => t.Id == id);
        SingleAssert("CROP_IMMATURE", !crop.HarvestableNow && early.Sown && early.Growth == crop.Growth);
        // Advance a controlled growth sample while paused, independent of time of day and biome.
        crop.Age += 60000;
        crop.Growth = 1f;
        var mature = Rows().Single(t => t.Id == id);
        SingleAssert("CROP_MATURE", crop.HarvestableNow && mature.Age > early.Age && mature.Growth == 1f &&
            mature.Age == crop.Age && mature.Health == crop.HitPoints);
        crop.PlantCollected(p, PlantDestructionMode.Cut);
        SingleAssert("CROP_COLLECTED", !crop.Spawned && Rows().All(t => t.Id != id));
    }

    private static ReplicaPawnDetails ManagementPawn(Map map, Pawn pawn) =>
        SingleCapture<ReplicaPawns>("ReplicaPawnSync", map).Rows.Single(r => r.PawnId == pawn.thingIDNumber);

    private static bool PawnOrder(Map map, Pawn pawn, ReplicaPawnEdit edit) => ManagementOrder(map, new()
    {
        Kind = RemoteCommandKind.EditPawn, PawnIds = [pawn.thingIDNumber], PawnEdit = edit
    });

    private static void SingleItemPages(Map map, Pawn p)
    {
        // Exercise a later cursor page even on a nearly empty starting map.
        // Spawn only on empty ground in this paused, disposable quicktest.
        var stacks = new List<Thing>();
        try
        {
            foreach (var cell in map.AllCells)
            {
                if (!cell.Standable(map) || cell.GetThingList(map).Count != 0 ||
                    cell.DistanceToSquared(p.Position) < 400) continue;
                stacks.Add(GenSpawn.Spawn(ThingDefOf.Steel, cell, map));
                if (stacks.Count > ReplicaItems.MaxRows) break;
            }
            var target = stacks.Last();
            int id = target.thingIDNumber;
            var first = SingleCapture<ReplicaItems>("ReplicaItemSync", map);
            SingleAssert("ITEM_FIRST_PAGE_LIMIT", first.LastId < id && !first.Covers(id));
            foreach (bool forbidden in new[] { true, false })
            {
                target.SetForbidden(forbidden);
                var page = SinglePageFor<ReplicaItems>(map, id);
                var row = page.Unpack().Single(r => r.Id == id);
                SingleAssert(forbidden ? "ITEM_LATER_FORBID" : "ITEM_LATER_ALLOW",
                    page.FirstId > 1 && ((row.Flags & 1) != 0) == forbidden);
            }
            SingleInventory(map, p, "LATER_");
        }
        finally
        {
            foreach (var t in stacks)
                if (t.Spawned && t.Map == map) t.DeSpawn();
        }
    }

    private static void SingleInventory(Map map, Pawn p, string prefix = "")
    {
        var item = ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("MeleeWeapon_Knife"), ThingDefOf.Steel);
        bool added = p.inventory.innerContainer.TryAdd(item, canMergeWithExistingStacks: false);
        var edit = new ReplicaPawnEdit
        {
            Action = ReplicaPawnAction.Drop, TargetId = item.thingIDNumber,
            Value = (int)ReplicaHeldSlot.Inventory, DefName = item.def.defName
        };
        bool Held() => ManagementPawn(map, p).Held.Any(r => r.Id == edit.TargetId &&
            r.DefName == edit.DefName && r.Slot == ReplicaHeldSlot.Inventory);
        SingleAssert(prefix + "INVENTORY_ADD", added && Held() && !item.Spawned);
        SingleAssert(prefix + "INVENTORY_DROP", PawnOrder(map, p, edit) && !Held() && item.Spawned && item.Map == map &&
            SinglePageFor<ReplicaItems>(map, edit.TargetId).Unpack().Any(r => r.Id == edit.TargetId));
        SingleAssert(prefix + "INVENTORY_REJECT_REPEAT", !PawnOrder(map, p, edit) && item.Spawned);
    }

    private static void SingleMedical(Map map, Pawn p)
    {
        var previous = p.playerSettings.medCare;
        var care = previous == MedicalCareCategory.Best ? MedicalCareCategory.NormalOrWorse : MedicalCareCategory.Best;
        const string recipe = "Anesthetize";
        var stack = p.health.surgeryBills;
        int count = stack.Count;
        var medicine = GenSpawn.Spawn(ThingDefOf.MedicineIndustrial, SingleCell(map), map);
        medicine.SetForbidden(false);
        try
        {
            SingleAssert("PAWN_CARE", PawnOrder(map, p, new() { Action = ReplicaPawnAction.SetCare, Value = (int)care }) &&
                p.playerSettings.medCare == care && ManagementPawn(map, p).Care == (byte)care);
            SingleAssert("PAWN_CARE_REJECT", !PawnOrder(map, p, new() { Action = ReplicaPawnAction.SetCare, Value = 9 }) &&
                p.playerSettings.medCare == care);
            bool Queue() => PawnOrder(map, p, new() { Action = ReplicaPawnAction.AddOperation, Value = count, DefName = recipe });
            bool added = Queue();
            SingleAssert("SURGERY_ADD", added && stack.Count == count + 1 &&
                ManagementPawn(map, p).Operations.Any(o => o.Recipe == recipe && !o.Suspended));
            if (!added) return;
            var operation = ManagementPawn(map, p).Operations.Last(o => o.Recipe == recipe);
            bool Edit(ReplicaPawnAction action, int value = 0) => PawnOrder(map, p,
                new() { Action = action, DefName = recipe, TargetId = operation.Id, Value = value });
            SingleAssert("SURGERY_REJECT_STALE", !Queue() && stack.Count == count + 1);
            SingleAssert("SURGERY_SUSPEND", Edit(ReplicaPawnAction.SuspendOperation, 1) &&
                stack.Bills.Last().suspended && ManagementPawn(map, p).Operations.Any(o => o.Id == operation.Id && o.Suspended));
            SingleAssert("SURGERY_CANCEL", Edit(ReplicaPawnAction.CancelOperation) && stack.Count == count &&
                ManagementPawn(map, p).Operations.All(o => o.Id != operation.Id));
        }
        finally
        {
            p.playerSettings.medCare = previous;
            if (stack.Count > count && stack.Bills.Last().recipe.defName == recipe) stack.Delete(stack.Bills.Last());
        }
    }

    private static void SinglePolicyCommands(Pawn p)
    {
        var food = p.foodRestriction.CurrentFoodPolicy;
        var outfit = p.outfits.CurrentApparelPolicy;
        var drugs = p.drugs.CurrentPolicy;
        var reading = p.reading.CurrentPolicy;
        var response = p.playerSettings.hostilityResponse;
        try
        {
            bool Assign(int column, Policy policy, string? label = null) => PawnOrder(p.Map, p, new()
            {
                Action = ReplicaPawnAction.AssignPolicy, Value = column, TargetId = policy.id, DefName = label ?? policy.label
            });
            var alternateFood = Current.Game.foodRestrictionDatabase.AllFoodRestrictions.First(t => t != food);
            SingleAssert("POLICY_STALE_NAME", !Assign(0, alternateFood, "lab-stale") && p.foodRestriction.CurrentFoodPolicy == food);
            SingleAssert("POLICY_BAD_COLUMN", !Assign(99, alternateFood) && p.foodRestriction.CurrentFoodPolicy == food);
            SingleAssert("POLICY_FOOD", Assign(0, alternateFood) && p.foodRestriction.CurrentFoodPolicy == alternateFood);
            var alternateApparel = Current.Game.outfitDatabase.AllOutfits.First(t => t != outfit);
            SingleAssert("POLICY_APPAREL", Assign(1, alternateApparel) && p.outfits.CurrentApparelPolicy == alternateApparel);
            var alternateDrug = Current.Game.drugPolicyDatabase.AllPolicies.First(t => t != drugs);
            SingleAssert("POLICY_DRUGS", Assign(2, alternateDrug) && p.drugs.CurrentPolicy == alternateDrug);
            var alternateReading = Current.Game.readingPolicyDatabase.AllReadingPolicies.First(t => t != reading);
            SingleAssert("POLICY_READING", Assign(3, alternateReading) && p.reading.CurrentPolicy == alternateReading);
            foreach (var mode in Enum.GetValues<HostilityResponseMode>())
                SingleAssert("POLICY_HOSTILITY_" + mode, PawnOrder(p.Map, p, new() { Action = ReplicaPawnAction.HostilityResponse,
                    Value = (int)mode }) && p.playerSettings.hostilityResponse == mode);
            SingleAssert("POLICY_REJECT_BAD_HOSTILITY", !PawnOrder(p.Map, p, new()
                { Action = ReplicaPawnAction.HostilityResponse, Value = 256 }));
        }
        finally
        {
            p.foodRestriction.CurrentFoodPolicy = food;
            p.outfits.CurrentApparelPolicy = outfit;
            p.drugs.CurrentPolicy = drugs;
            p.reading.CurrentPolicy = reading;
            p.playerSettings.hostilityResponse = response;
        }
    }
}
