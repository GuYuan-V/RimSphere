using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Verse.AI;
using Client = RimSphere.Client.RimSphereRuntime;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

// Only enabled for the disposable -quicktest pair created by Probe.ps1.
internal static partial class Trial
{
    private static bool checkOrders, sawMelee;
    private static long selectedAt, menuAt;
    private static Thing? supply;
    private static Pawn[] team = [];
    private static int[] teamIds = [];
    private static IntVec3 goal;
    private static int stage;
    private static FloatMenuOption? guard;
    private static ThingWithComps? knife;
    private static bool sawRadial;
    private static IEnumerable<(Gizmo g, RemoteGizmoDescriptor d)> Trays() =>
        team[0].GetGizmos().Where(g => g.GetType().Name == "SmartCombatTray")
            .Select(g => (g, (RemoteGizmoDescriptor)AccessTools.Field(g.GetType(), "_desc").GetValue(g)!));
    private static void Choose(Gizmo g, int index) =>
        ((Action<int>)AccessTools.Field(g.GetType(), "_send").GetValue(g)!)(index);
    private static readonly Type? CombatMap = AppDomain.CurrentDomain.GetAssemblies()
        .FirstOrDefault(a => a.GetName().Name == "SmartCombat")?.GetType("SmartCombat.CombatMap");
    private static object? CombatField(Map map, string field)
    {
        var state = AccessTools.Method(CombatMap, "Get", [typeof(Pawn), typeof(bool)])
            .Invoke(map.GetComponent(CombatMap!), [team[0], false]);
        return state == null ? null : AccessTools.Field(state.GetType(), field).GetValue(state);
    }
    private static readonly HashSet<IntVec3> oldDestinations = [];
    private const float Grass = 0.73f, Tree = 0.91f;
    private static string FileFor(string name) => Path.Combine(run, "orders-" + name);
    private static bool Seen(string name) => File.Exists(FileFor(name));

    // A workshop patch may turn Plant_Grass into harvestable hay. Derive the
    // expectation from the host's live fixture, independently of its sampler.
    private static bool GameplayGrass(Plant grass)
    {
        var def = grass.def;
        var props = def.plant;
        return props.Harvestable || props.harvestedThingDef != null || props.warnIfMarkedForCut ||
            props.IsTree || grass.sown || def.passability != Traversability.Standable ||
            def.pathCost > 0 || def.fillPercent >= 0.25f || def.blockWind || def.blockLight ||
            def.altitudeLayer >= AltitudeLayer.Building || def.HasComp(typeof(CompGlower)) ||
            def.HasComp(typeof(CompSpawnSubplant)) || grass.Map.designationManager.DesignationOn(grass) != null ||
            grass.HasAttachment(ThingDefOf.Fire);
    }

    private static void Advance(string name)
    {
        Log("orders " + stage++ + " " + name);
        File.WriteAllText(FileFor(name), "1");
    }

    // Prepare the fixture before accepting any subscription. Testing only items
    // spawned after the join would bypass the initial snapshot and its overlays.
    private static bool PrepareOrders(Map map)
    {
        if (supply != null) return true;
        // A generated map can be visible before the intro fade has finished.
        // TickManager refuses speed changes while the player has no control.
        if (!Current.Game.PlayerHasControl || Find.GravshipController?.LandingAreaConfirmationInProgress == true)
            return false;
        Resume();
        team = map.mapPawns.FreeColonistsSpawned
            .Where(p => p.CanTakeOrder && !p.Downed && p.drafter != null)
            .OrderBy(p => p.WorkTagIsDisabled(WorkTags.Violent)).Take(2).ToArray();
        if (team.Length < 2) return false;
        Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
        if (!Find.TickManager.Paused) return false;
        foreach (Pawn pawn in team) pawn.drafter.Drafted = true;
        var origin = team[0].Position;
        var empty = GenRadial.RadialCellsAround(origin, 45, false)
            .Where(c => c.InBounds(map) && !c.Fogged(map) && c.Standable(map) && c.GetThingList(map).Count == 0);
        var cells = empty.Take(5).ToArray();
        goal = empty.First(c => c.DistanceToSquared(origin) >= 28 * 28 &&
            team.All(p => p.CanReach(c, PathEndMode.OnCell, Danger.Some)));
        supply = GenSpawn.Spawn(ThingDefOf.Steel, cells[0], map);
        var other = GenSpawn.Spawn(ThingDefOf.Steel, cells[1], map);
        supply.SetForbidden(false);
        other.SetForbidden(true);
        if (!Matches(supply, false) || !Matches(other, true)) throw new InvalidOperationException("host fixture");
        Plant Wild(string def, int i, float growth)
        {
            var plant = (Plant)GenSpawn.Spawn(DefDatabase<ThingDef>.GetNamed(def), cells[i], map);
            plant.sown = false;
            plant.Growth = growth;
            return plant;
        }
        var grass = Wild("Plant_Grass", 2, Grass);
        var berry = Wild("Plant_Berry", 4, Grass);
        var tree = Wild("Plant_TreeOak", 3, Tree);
        PrepareFixedAgeKind(map, initial:true);
        PrepareWorkshopGround(map);
        File.WriteAllLines(FileFor("ground"), map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver)
            .Where(t => t.Spawned && t is not (Corpse or MinifiedThing or UnfinishedThing or Skyfaller) &&
                !t.Position.Fogged(map) && t.TryGetComp<CompForbiddable>() != null)
            .Select(t => $"{t.thingIDNumber},{(t.TryGetComp<CompForbiddable>().Forbidden ? 1 : 0)}"));
        Log("HOST_PLANTS " + map.listerThings.ThingsInGroup(ThingRequestGroup.Plant).Count);
        bool keepGrass = RimSphere.Client.RimSphereMod.Settings.SyncDecorativeWildPlants || GameplayGrass(grass);
        Log($"HOST_GRASS id={grass.thingIDNumber} expected={keepGrass} yield={grass.def.plant.harvestedThingDef?.defName ?? "none"}");
        File.WriteAllText(FileFor("fixture"), string.Join(",", supply.thingIDNumber, other.thingIDNumber,
            grass.thingIDNumber, tree.thingIDNumber, team[0].thingIDNumber, team[1].thingIDNumber, goal.x, goal.z, berry.thingIDNumber,
            keepGrass ? 1 : 0, grass.Position.x, grass.Position.z));
        Log("orders fixture ready");
        return true;
    }

    private static bool Matches(Thing thing, bool forbidden) =>
        thing.Spawned && thing.TryGetComp<CompForbiddable>()?.Forbidden == forbidden &&
        ((thing.Map.overlayDrawer.GetOverlaysHandle(thing).OverlayTypes &
          (OverlayTypes.Forbidden | OverlayTypes.ForbiddenBig)) != 0) == forbidden;

    private static void Toggle()
    {
        var button = supply!.TryGetComp<CompForbiddable>().CompGetGizmosExtra().OfType<Command_Toggle>()
            .Single(g => g.hotKey == KeyBindingDefOf.Command_ItemForbid);
        if (button.Disabled) throw new InvalidOperationException("disabled forbid gizmo");
        button.toggleAction();
    }

    private static void CheckOrders(Map map, long elapsed)
    {
        if (elapsed > (owner ? 120000 : 55000))
        {
            if (supply is { Spawned: true })
                Log($"item forbidden={supply.TryGetComp<CompForbiddable>()?.Forbidden} overlays={map.overlayDrawer.GetOverlaysHandle(supply).OverlayTypes}");
            Finish("order timeout stage=" + stage);
            return;
        }
        if (stage == 0 && (adminMenuRun ??= CheckAdminMenu().GetEnumerator()).MoveNext()) return;
        if (owner)
        {
            switch (stage)
            {
                case 0 when Seen("initial"):
                    PrepareFixedAgeKind(map, initial:false);
                    Toggle();
                    if (!Matches(supply!, true)) throw new InvalidOperationException("host forbid");
                    Advance("host-forbid");
                    break;
                case 1 when Matches(supply!, false): Advance("guest-allow"); break;
                case 2 when Matches(supply!, true): Advance("guest-forbid"); break;
                case 3 when Seen("matched"):
                    Toggle();
                    if (!Matches(supply!, false)) throw new InvalidOperationException("host allow");
                    Advance("host-allow");
                    break;
                case 4 when Seen("clicked"): Resume(); Advance("walking"); break;
                case 5 when team.All(p => p.Drafted && p.CurJobDef == JobDefOf.Goto):
                    var dests = team.Select(p => p.CurJob.targetA.Cell).Distinct().ToArray();
                    if (dests.Length != team.Length || dests.Any(c => c.DistanceToSquared(goal) > 25)) break;
                    File.WriteAllText(FileFor("targets"), string.Join(",", dests.Select(c => RemoteCommandPacket.PackCell(c.x, c.z))));
                    Advance("ordered");
                    break;
                case 6 when team.All(p => !p.Drafted): Advance("undrafted"); break;
                case 7 when Seen("test-guard"):
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                    foreach (var p in team) p.drafter.Drafted = true;
                    Advance("guard-ready");
                    break;
                case 8 when CombatMap != null && CombatField(map, "stance")?.ToString() == "Charge":
                    Advance("charge-applied");
                    break;
                case 9 when Seen("guard-open"):
                    // The old cell must be invalid once the guest chooses the menu item.
                    if (team[1].Position.DistanceToSquared(goal) < 25)
                        throw new InvalidOperationException("target too close");
                    team[1].Position = goal;
                    team[1].Notify_Teleported();
                    Advance("guard-shifted");
                    break;
                case 10 when ReferenceEquals(CombatField(map, "guard"), team[1]):
                    Log("GUARD_APPLIED");
                    knife = (ThingWithComps)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("MeleeWeapon_Knife"), ThingDefOf.Steel);
                    if (!team[0].inventory.innerContainer.TryAdd(knife)) throw new InvalidOperationException("inventory fixture");
                    File.WriteAllText(FileFor("knife"), knife.thingIDNumber.ToString());
                    Advance("guard-applied");
                    break;
                case 11 when team[0].equipment.Primary == knife && !team[0].inventory.innerContainer.Contains(knife):
                    Advance("knife-equipped");
                    break;
                case 12 when team[0].equipment.Primary == null && team[0].inventory.innerContainer.Contains(knife):
                    Advance("knife-stowed");
                    break;
            }
            return;
        }

        switch (stage)
        {
            case 0:
                if (elapsed < 1500 || AccessTools.Field(typeof(Viewer), "_buildingThings").GetValue(null) is true) return;
                if (!CheckFixedAgeKind(map, initial:true)) return;
                if (!CheckWorkshopGround(map)) return;
                var f = File.ReadAllText(FileFor("fixture")).Split(',').Select(int.Parse).ToArray();
                var ids = new HashSet<int> { f[0], f[1], f[2], f[3], f[4], f[5], f[8] };
                var items = File.ReadAllLines(FileFor("ground")).Select(line => line.Split(','))
                    .ToDictionary(row => int.Parse(row[0]), row => row[1] == "1");
                Log("GUEST_PLANTS " + map.listerThings.ThingsInGroup(ThingRequestGroup.Plant).Count);
                int total = items.Count, bad = 0;
                var things = new Dictionary<int, Thing>();
                foreach (Thing t in map.listerThings.AllThings)
                {
                    if (!Viewer.TryGetRemoteId(t, out int id)) continue;
                    if (ids.Contains(id)) things[id] = t;
                    if (items.Remove(id, out bool forbidden) && !Matches(t, forbidden))
                    {
                        bad++;
                        if (bad <= 4) Log($"ITEM_DIFF def={t.def.defName} host={forbidden} guest={t.TryGetComp<CompForbiddable>()?.Forbidden}");
                    }
                }
                Log($"GROUND_ITEMS count={total} missing={items.Count} mismatches={bad}");
                if (bad != 0 || items.Count != 0) { Finish("ground discrepancy"); return; }
                bool expectGrass = f[9] == 1;
                bool foundGrass = things.TryGetValue(f[2], out var syncedGrass);
                Log($"GUEST_GRASS id={f[2]} expected={expectGrass} present={foundGrass}");
                if (expectGrass != foundGrass) { Finish("grass sync mismatch id=" + f[2]); return; }
                if (foundGrass && (syncedGrass is not Plant { sown: false } gGrass ||
                    gGrass.def.defName != "Plant_Grass" || gGrass.Position != new IntVec3(f[10], 0, f[11]) ||
                    MathF.Abs(gGrass.Growth - Grass) > 0.02f))
                { Finish("grass fixture mismatch id=" + f[2]); return; }
                foreach (int req in new[] { f[0], f[1], f[3], f[4], f[5], f[8] })
                    if (!things.ContainsKey(req)) { Finish("incomplete fixture missing=" + req); return; }
                supply = things[f[0]];
                if (!Matches(supply, false) || !Matches(things[f[1]], true)) { Finish("initial forbidden or overlay mismatch"); return; }
                Log("ITEM_INITIAL");
                if (things[f[8]] is not Plant { sown: false } gBerry || MathF.Abs(gBerry.Growth - Grass) > 0.02f ||
                    things[f[3]] is not Plant { sown: false } gTree || MathF.Abs(gTree.Growth - Tree) > 0.02f)
                { Finish("wild growth mismatch"); return; }
                Log("WILD_PLANTS");
                teamIds = [f[4], f[5]];
                team = teamIds.Select(i => (Pawn)things[i]).ToArray();
                goal = new IntVec3(f[6], 0, f[7]);
                Advance("initial");
                break;
            case 1 when Seen("host-forbid") && Matches(supply!, true): Toggle(); Advance("sent-allow"); break;
            case 2 when Seen("guest-allow") && Matches(supply!, false): Toggle(); Advance("sent-forbid"); break;
            case 3 when Seen("guest-forbid") && Matches(supply!, true): Advance("matched"); break;
            case 4 when Seen("host-allow") && Matches(supply!, false):
                if (!CheckFixedAgeKind(map, initial:false)) return;
                Log("ITEM_BIDIRECTIONAL");
                Find.Selector.ClearSelection();
                foreach (var pawn in team) Find.Selector.Select(pawn, playSound: false);
                selectedAt = elapsed;
                Advance("selected");
                break;
            case 5 when team.All(p => p.Drafted && Find.Selector.IsSelected(p)):
                sawMelee = team.SelectMany(p => p.GetGizmos()).OfType<Command>().Any(c => c.icon == TexCommand.AttackMelee);
                if (!sawMelee && elapsed - selectedAt < 6000) return;
                Log(sawMelee ? "MELEE_PROJECTED" : "MELEE_MISSING");
                RemoteControlClient.SendFloatMenuQuery(Find.Selector.SelectedPawns, goal.ToVector3Shifted(), rightClick: true);
                Advance("clicked");
                break;
            case 6 when Seen("ordered") && steps >= 2 && team.All(p => HasRoute(p, true)):
                Log("GROUP_MOVING");
                foreach (int packed in File.ReadAllText(FileFor("targets")).Split(',').Select(int.Parse))
                {
                    RemoteCommandPacket.UnpackCell(packed, out int x, out int z);
                    oldDestinations.Add(new IntVec3(x, 0, z));
                }
                Client.Transport.Send(new RemoteCommandPacket { SettlementKey = Viewer.ActiveSettlementKey,
                    RequestId = "probe-undraft", Kind = RemoteCommandKind.DraftToggle, PawnIds = teamIds.ToList(), BoolFlag = false });
                Advance("cancelled");
                break;
            case 7 when Seen("undrafted") && team.All(p => !p.Drafted && !HasRoute(p, false)):
                Log("UNDRAFT_CLEARED");
                if (sawMelee && CombatMap != null)
                {
                    Find.Selector.ClearSelection();
                    Find.Selector.Select(team[0], playSound: false);
                    Advance("test-guard");
                    break;
                }
                Finish(sawMelee ? "completed" : "missing melee command");
                break;
            case 8 when Seen("guard-ready") && team.All(p => p.Drafted):
                var trays = Trays().ToList();
                var stance = trays.FirstOrDefault(t => t.d.GizmoKey.StartsWith("sc:stance:"));
                if (stance.d == null || !trays.Any(t => t.d.GizmoKey.StartsWith("sc:arms:"))) break;
                Log("SMART_TRAYS");
                Choose(stance.g, stance.d.Choices.FindIndex(c => c.Label == "Charge"));
                Advance("test-charge");
                break;
            case 9 when Seen("charge-applied"):
                RemoteControlClient.SendFloatMenuQuery(Find.Selector.SelectedPawns, team[1].DrawPos, rightClick: true);
                Advance("guard-query");
                break;
            case 10 when AccessTools.Field(typeof(RemoteControlClient), "_remoteMenu").GetValue(null) is FloatMenu menu:
                var options = (List<FloatMenuOption>)AccessTools.Field(typeof(FloatMenu), "options").GetValue(menu)!;
                var label = "SC_GuardTarget".Translate(team[1].LabelShortCap).ToString();
                guard = options.FirstOrDefault(o => o.Label == label && !o.Disabled);
                var radialType = CombatMap!.Assembly.GetType("SmartCombat.RadialMenus")!;
                var args = new object?[] { menu, null };
                var radial = AccessTools.Method(radialType, "TryGet").Invoke(null, args) is true;
                sawRadial |= radial;
                bool icon = guard != null && AccessTools.Field(typeof(FloatMenuOption), "iconTex").GetValue(guard) != null;
                if (menuAt == 0)
                {
                    menuAt = elapsed;
                    var settings = AccessTools.Property(radialType, "S").GetValue(null)!;
                    bool enabled = AccessTools.Field(settings.GetType(), "radialMenus").GetValue(settings) is true;
                    bool native = options.Any(o => o.GetType() != typeof(FloatMenuOption) || o.extraPartOnGUI != null || o.extraPartWidth > 0);
                    Log($"MENU_OPEN open={menu.IsOpen} orders={menu.givesColonistOrders} enabled={enabled} list={args[1] != null} native={native} radial={radial} selected={Find.Selector.AnyPawnSelected}");
                    return;
                }
                if (elapsed - menuAt < 450) return;
                Log($"GUARD_MENU choices={options.Count} enabled={guard != null} icon={icon} radial={radial}");
                if (guard == null || !icon) { Finish("guard menu mismatch"); return; }
                Advance("guard-open");
                break;
            case 11 when Seen("guard-shifted"):
                guard!.action();
                Advance("guard-invoked");
                break;
            case 12 when Seen("guard-applied"):
                var knifeId = int.Parse(File.ReadAllText(FileFor("knife")));
                var arms = Trays().FirstOrDefault(t => t.d.GizmoKey.StartsWith("sc:arms:"));
                if (arms.d == null) break;
                int slot = arms.d.Choices.FindIndex(c => c.TargetId == knifeId && !c.Disabled);
                if (slot < 1) break;
                Log("SMART_GUARD_MOVED");
                Choose(arms.g, slot);
                Advance("equip");
                break;
            case 13 when Seen("knife-equipped"):
                var hand = Trays().FirstOrDefault(t => t.d.GizmoKey.StartsWith("sc:arms:") &&
                    t.d.TopRightLabel == File.ReadAllText(FileFor("knife")) && !t.d.Choices[0].Disabled);
                if (hand.d == null || team[0].equipment.Primary?.def.defName != "MeleeWeapon_Knife") break;
                Log("SMART_EQUIPPED");
                Choose(hand.g, 0);
                Advance("stow");
                break;
            case 14 when Seen("knife-stowed") && team[0].equipment.Primary == null &&
                         Trays().Any(t => t.d.GizmoKey.StartsWith("sc:arms:") && t.d.TopRightLabel == "0"):
                Log("SMART_STOWED");
                Finish(sawRadial ? "completed" : "menu style not active");
                break;
        }
    }

    private static bool HasRoute(Pawn pawn, bool walking)
    {
        if (!Viewer.TryGetPuppetState(pawn, out var state)) throw new InvalidOperationException("missing puppet");
        var route = (ReplicaSelectionPath)AccessTools.Field(state.GetType(), "SelectionPath").GetValue(state)!;
        var cells = route.Remaining(state.CurrentDrawPos.x, state.CurrentDrawPos.z);
        if (walking) return (state.Flags & 9) == 9 && cells.Length > 0;
        return cells.Length > 0 && oldDestinations.Contains(new IntVec3(cells[^1].X, 0, cells[^1].Z));
    }
}
