using RimSphere.Client.Replica;
using RimSphere.Client.Compat;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimSphere.Client.Control;

/// <summary>
/// Host-authoritative executor for remote co-op commands.
/// Every command runs natively inside the host's real singleplayer + multi-mod engine.
/// </summary>
public static partial class RemoteControlHost
{
    private readonly struct MapContextScope : IDisposable
    {
        private readonly sbyte _prevMapIdx;
        public MapContextScope(Map map)
        {
            _prevMapIdx = Current.Game.currentMapIndex;
            int idx = Find.Maps.IndexOf(map);
            if (idx >= 0) Current.Game.currentMapIndex = (sbyte)idx;
        }
        public void Dispose() => Current.Game.currentMapIndex = _prevMapIdx;
    }

    private static readonly HashSet<int> LockedHostPawnIds = new();
    private static readonly Dictionary<int, (string PlayerName, float UntilRealtime)> RecentCommanders = new();

    public static bool IsPawnLockedToHost(int pawnThingId) => LockedHostPawnIds.Contains(pawnThingId);

    public static void TogglePawnHostLock(Pawn pawn)
    {
        if (pawn == null) return;
        if (!LockedHostPawnIds.Add(pawn.thingIDNumber))
            LockedHostPawnIds.Remove(pawn.thingIDNumber);

        // Locks are already carried in host readouts. A permission packet with
        // an empty recipient would also change the colony's default permissions.
        if (pawn.Map != null) ReplicaHostSampler.RequestPanelRefresh(pawn.Map);
    }

    public static string? GetRecentCommander(int pawnThingId)
    {
        if (RecentCommanders.TryGetValue(pawnThingId, out var info) && Time.realtimeSinceStartup < info.UntilRealtime)
            return info.PlayerName;
        return null;
    }

    public static void OnRemoteCommand(RemoteCommandPacket cmd)
    {
        Map? map = ReplicaHostSampler.ResolveHostedMap(cmd.SettlementKey);
        if (map == null || map.Disposed)
        {
            SendReply(cmd, false, "目标殖民地地图当前不可用。");
            return;
        }

        try
        {
            using var _ = new MapContextScope(map);
            using var remote = new UI.CoopAccess.RemoteScope();
            switch (cmd.Kind)
            {
                case RemoteCommandKind.DeveloperBuild:
                case RemoteCommandKind.DeveloperSpawn:
                case RemoteCommandKind.DeveloperNeed:
                case RemoteCommandKind.GodHandMove:
                    string? denied = DeveloperOrders.Execute(map, cmd,
                        UI.CoopAccess.TryGetMemberPermissions(cmd.SenderPlayerId, cmd.SettlementKey, out var grant)
                        && grant.HasFlag(ColonyPermissionFlags.DeveloperTools));
                    if (denied == null) ReplicaHostSampler.RequestPanelRefresh(map);
                    SendReply(cmd, denied == null, denied ?? string.Empty);
                    break;
                case RemoteCommandKind.EditTravel:
                    string? rejection = World.TravelSync.Execute(map, cmd);
                    SendReply(cmd, rejection == null, rejection ?? string.Empty);
                    break;
                case RemoteCommandKind.RefreshColonyPanels:
                    if (TradePanel.IsRequest(cmd))
                    {
                        var tradeError = ReplicaTradeHost.Handle(map, cmd);
                        SendReply(cmd, tradeError == null, tradeError ?? "");
                        return;
                    }
                    ReplicaQuestSync.ForceNextCapture(map);
                    ReplicaModStateSync.ForceNextCapture(map);
                    ReplicaHostSampler.RequestPanelRefresh(map);
                    return;
                case RemoteCommandKind.DraftToggle:
                    ExecuteDraftToggle(map, cmd);
                    break;
                case RemoteCommandKind.FireAtWillToggle:
                    ExecuteFireAtWillToggle(map, cmd);
                    break;
                case RemoteCommandKind.GotoCell:
                    ExecuteGotoCell(map, cmd);
                    break;
                case RemoteCommandKind.FloatMenuQuery:
                    ExecuteFloatMenuQuery(map, cmd);
                    break;
                case RemoteCommandKind.FloatMenuInvoke:
                    ExecuteFloatMenuInvoke(map, cmd);
                    break;
                case RemoteCommandKind.DesignateBuild:
                    ExecuteDesignateBuild(map, cmd);
                    break;
                case RemoteCommandKind.DesignateOrder:
                    ExecuteDesignateOrder(map, cmd);
                    break;
                case RemoteCommandKind.ToggleForbid:
                    ExecuteToggleForbid(map, cmd);
                    break;
                case RemoteCommandKind.SetWorkPriority:
                    ExecuteSetWorkPriority(map, cmd);
                    break;
                case RemoteCommandKind.SetResearchProject:
                    string? researchError = ReplicaResearchSync.Execute(map, cmd);
                    SendReply(cmd, researchError == null, researchError ?? string.Empty);
                    ReplicaHostSampler.RequestPanelRefresh(map);
                    break;
                case RemoteCommandKind.EditQuest:
                    string? questError = ReplicaQuestSync.Execute(map, cmd);
                    SendReply(cmd, questError == null, questError ?? string.Empty);
                    ReplicaHostSampler.RequestPanelRefresh(map);
                    break;
                case RemoteCommandKind.EditZone:
                    if (cmd.ZoneEdit?.RequiresPawnControl == true &&
                        (cmd.PawnIds.Count != 1 || cmd.PawnIds[0] != cmd.ZoneEdit.PawnId ||
                         ResolveControllablePawns(map, cmd, allowDowned: true).Count != 1))
                    {
                        SendReply(cmd, false, "这名角色不能由你分配活动区。");
                        return;
                    }
                    // Zone IDs are local to a map. A command that outlived its subscription
                    // must never fall through to the first home map of a different game.
                    string? zoneError = string.Equals(ReplicaHostSampler.FriendlyStreamKey(map),
                        cmd.SettlementKey, StringComparison.OrdinalIgnoreCase)
                        ? ReplicaZoneSync.Execute(map, cmd)
                        : "区域所属地图已关闭，请重新加入共管。";
                    SendReply(cmd, zoneError == null, zoneError ?? string.Empty);
                    ReplicaHostSampler.RequestPanelRefresh(map);
                    break;
                case RemoteCommandKind.QueryGizmos:
                    ExecuteQueryGizmos(map, cmd);
                    break;
                case RemoteCommandKind.TriggerGizmo:
                    ExecuteTriggerGizmo(map, cmd);
                    break;
                case RemoteCommandKind.EditBill:
                case RemoteCommandKind.EditPawn:
                case RemoteCommandKind.EditBed:
                case RemoteCommandKind.EditGrower:
                case RemoteCommandKind.EditTurret:
                case RemoteCommandKind.QueryComponents:
                case RemoteCommandKind.EditComponent:
                    if (!string.Equals(ReplicaHostSampler.FriendlyStreamKey(map), cmd.SettlementKey, StringComparison.OrdinalIgnoreCase)
                        || ReplicaClientManager.IsReplicaMap(map) || string.IsNullOrEmpty(cmd.SenderPlayerId))
                    {
                        SendReply(cmd, false, "这张地图已结束共管。");
                        return;
                    }
                    if (cmd.Kind is RemoteCommandKind.QueryComponents or RemoteCommandKind.EditComponent)
                    {
                        RimSphereRuntime.Transport.Send(ComponentBridge.Handle(map, cmd));
                        return;
                    }
                    if ((cmd.Kind == RemoteCommandKind.EditPawn || (cmd.Kind == RemoteCommandKind.EditBed && cmd.PawnIds.Count != 0))
                        && (cmd.PawnIds.Count != 1 || ResolveControllablePawns(map, cmd, allowDowned: true).Count != 1))
                    {
                        SendReply(cmd, false, "这名小人无法由你操作。");
                        return;
                    }
                    string? error = cmd.Kind switch
                    {
                        RemoteCommandKind.EditBill => ReplicaBillSync.Execute(map, cmd),
                        RemoteCommandKind.EditPawn => ReplicaPawnSync.Execute(map, cmd),
                        RemoteCommandKind.EditBed => ReplicaBedEdits.Execute(map, cmd),
                        RemoteCommandKind.EditTurret => TurretSync.Execute(map, cmd),
                        _ => ReplicaFieldSync.Execute(map, cmd)
                    };
                    SendReply(cmd, error == null, error ?? string.Empty);
                    ReplicaHostSampler.RequestPanelRefresh(map);
                    break;
                default:
                    SendReply(cmd, false, $"Unsupported remote command: {cmd.Kind}");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimSphere.Control] Remote command {cmd.Kind} from {cmd.SenderName} failed: {ex.Message}");
            SendReply(cmd, false, $"宿主机执行失败：{ex.Message}");
        }
    }

    private static List<Pawn> ResolveControllablePawns(Map map, RemoteCommandPacket cmd, bool allowDowned = false)
    {
        var result = new List<Pawn>();
        var idSet = new HashSet<int>(cmd.PawnIds);
        foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
        {
            if (p == null || !idSet.Contains(p.thingIDNumber) || p.Dead || (!allowDowned && p.Downed)) continue;

            // 1. Active PvP invading pawn: ONLY its attacking player can command it remotely.
            if (Combat.WarClientManager.TryGetInvader(p.thingIDNumber, out var invader))
            {
                if (string.Equals(invader.AttackerPlayerId, cmd.SenderPlayerId, StringComparison.OrdinalIgnoreCase))
                    result.Add(p);
                continue;
            }

            if (p.Faction != Faction.OfPlayer) continue;

            // 2. Friendly visiting/reinforcing guest: ONLY its true owner can command it remotely.
            if (Transfer.PawnTransferService.TryGetGuestOwner(p.thingIDNumber, out var guest))
            {
                if (string.Equals(guest.OwnerPlayerId, cmd.SenderPlayerId, StringComparison.OrdinalIgnoreCase))
                    result.Add(p);
                continue;
            }

            // Work priorities are a logistics action. The server authorizes this command
            // separately, without granting the sender movement or combat control.
            if ((!cmd.MayControlHostPawns && cmd.Kind != RemoteCommandKind.SetWorkPriority) ||
                IsPawnLockedToHost(p.thingIDNumber)) continue;
            result.Add(p);
        }
        return result;
    }

    private static void MarkCommanded(IEnumerable<Pawn> pawns, string senderName)
    {
        float until = Time.realtimeSinceStartup + 6f;
        foreach (var p in pawns)
            RecentCommanders[p.thingIDNumber] = (senderName, until);
    }

    private static void ExecuteDraftToggle(Map map, RemoteCommandPacket cmd)
    {
        var pawns = ResolveControllablePawns(map, cmd);
        if (pawns.Count == 0)
        {
            SendReply(cmd, false, "没有可操作的小人（可能已被房主锁定）。");
            return;
        }
        foreach (var p in pawns)
        {
            if (p.drafter != null) p.drafter.Drafted = cmd.BoolFlag;
        }
        MarkCommanded(pawns, cmd.SenderName);
        SendReply(cmd, true, string.Empty);
    }

    private static void ExecuteFireAtWillToggle(Map map, RemoteCommandPacket cmd)
    {
        var pawns = ResolveControllablePawns(map, cmd);
        foreach (var p in pawns)
        {
            if (p.drafter != null) p.drafter.FireAtWill = cmd.BoolFlag;
        }
        MarkCommanded(pawns, cmd.SenderName);
        SendReply(cmd, true, string.Empty);
    }

    private static void ExecuteGotoCell(Map map, RemoteCommandPacket cmd)
    {
        OrderGoto(map, ResolveControllablePawns(map, cmd), cmd);
    }

    [ThreadStatic] internal static Vector3? MenuPosition;

    private static List<FloatMenuOption> MenuOptions(Map map, List<Pawn> pawns, Vector3 pos)
    {
        if (!float.IsFinite(pos.x) || !float.IsFinite(pos.z) || !pos.ToIntVec3().InBounds(map)) return [];
        var old = MenuPosition;
        try
        {
            MenuPosition = pos;
            // FloatMenuContext mutates the passed list. Never let a provider
            // change the set of pawns that the host just authorized.
            return FloatMenuMakerMap.GetOptions(new List<Pawn>(pawns), pos, out _);
        }
        finally { MenuPosition = old; }
    }

    private static int TargetOf(FloatMenuOption option) =>
        option.revalidateClickTarget?.thingIDNumber ?? option.iconThing?.thingIDNumber ?? 0;

    private static void ExecuteFloatMenuQuery(Map map, RemoteCommandPacket cmd)
    {
        var pawns = ResolveControllablePawns(map, cmd);
        if (pawns.Count == 0)
        {
            SendReply(cmd, false, "所选小人不可操控或已被房主锁定。");
            return;
        }
        if (pawns.All(p => Combat.WarClientManager.TryGetInvader(p.thingIDNumber, out _)))
        {
            HandleInvaderFloatMenuQuery(map, pawns, cmd);
            return;
        }

        using var selection = SelectForRemote(pawns);
        var pos = new Vector3(cmd.ClickX, 0f, cmd.ClickZ);
        if (cmd.ClickedThingIds.Count != 0)
        {
            var clicked = cmd.ClickedThingIds.Count == 1
                ? map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == cmd.ClickedThingIds[0])
                : null;
            if (clicked == null || clicked.Position.Fogged(map))
            {
                SendReply(cmd, false, "目标已离开地图或不再可见。");
                return;
            }
            pos = clicked.DrawPos;
        }
        var opts = MenuOptions(map, pawns, pos);
        if (cmd.ClickedThingIds.Count == 0 && TryAutoGoto(map, pawns, cmd, opts)) return;
        var reply = new RemoteReplyPacket
        {
            RequestId = cmd.RequestId,
            SettlementKey = cmd.SettlementKey,
            TargetPlayerId = cmd.SenderPlayerId,
            Success = true,
            FloatMenuTitle = pawns.Count == 1 ? pawns[0].LabelShortCap : $"{pawns.Count} 名殖民者"
        };

        bool hasAction = opts.Any(o => o != null && !o.Disabled && !o.isGoto);
        foreach (var opt in opts)
        {
            if (opt == null || string.IsNullOrEmpty(opt.Label)) continue;
            if (opt.isGoto && hasAction && cmd.ClickedThingIds.Count > 0) continue;
            reply.MenuOptions.Add(RemoteMenuVisuals.Capture(opt, TargetOf(opt)));
        }

        RimSphereRuntime.Transport.Send(reply);
    }

    private static void ExecuteFloatMenuInvoke(Map map, RemoteCommandPacket cmd)
    {
        if (World.GravshipCoopGuard.TryHandleDirectLaunchRequest(map, cmd))
            return;

        var pawns = ResolveControllablePawns(map, cmd);
        if (pawns.Count == 0)
        {
            SendReply(cmd, false, "所选小人不可操控。");
            return;
        }
        if (pawns.All(p => Combat.WarClientManager.TryGetInvader(p.thingIDNumber, out _)))
        {
            HandleInvaderFloatMenuInvoke(map, pawns, cmd);
            return;
        }

        using var selection = SelectForRemote(pawns);
        var pos = new Vector3(cmd.ClickX, 0f, cmd.ClickZ);
        int target = cmd.ClickedThingIds.Count == 1 ? cmd.ClickedThingIds[0] : 0;
        // Match the actual object, even if it left the clicked square while the
        // menu was open. Rebuild the options on the host, never replay a saved
        // action or substitute another pawn now standing at the original click.
        if (target > 0 && map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == target) is { } livePawn)
        {
            if (livePawn.Position.Fogged(map))
            {
                SendReply(cmd, false, "目标不再可见。");
                return;
            }
            pos = livePawn.DrawPos;
        }
        var chosen = MatchMenu(MenuOptions(map, pawns, pos), target, cmd.Label);
        if (chosen == null && target > 0)
        {
            var moved = map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == target);
            if (moved is { Spawned: true } && !moved.Position.Fogged(map))
            {
                pos = moved.Position.ToVector3Shifted();
                chosen = MatchMenu(MenuOptions(map, pawns, pos), target, cmd.Label);
            }
        }
        if (cmd.ClickedThingIds.Count > 1 || chosen?.action == null)
        {
            SendReply(cmd, false, "该右键操作已失效或条件变化。");
            return;
        }

        if (chosen.isGoto)
        {
            OrderGoto(map, pawns, cmd);
            return;
        }
        var old = MenuPosition;
        try
        {
            MenuPosition = pos;
            if (World.GravshipCoopGuard.TryInterceptHostPilotOrder(map, pawns, pos, target, chosen, cmd))
                return;
            chosen.Chosen(colonistOrdering: false, null);
        }
        finally { MenuPosition = old; }
        MarkCommanded(pawns, cmd.SenderName);
        ReplicaHostSampler.RequestPanelRefresh(map);
        SendReply(cmd, true, string.Empty);
    }

    private static FloatMenuOption? MatchMenu(List<FloatMenuOption> options, int target, string label)
    {
        var matches = options.Where(o => o != null && !o.Disabled && TargetOf(o) == target &&
            string.Equals(o.Label, label, StringComparison.Ordinal)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static void ExecuteDesignateBuild(Map map, RemoteCommandPacket cmd)
    {
        BuildableDef? buildable = DefDatabase<ThingDef>.GetNamedSilentFail(cmd.DefName)
            ?? (BuildableDef?)DefDatabase<TerrainDef>.GetNamedSilentFail(cmd.DefName);
        if (buildable == null)
        {
            SendReply(cmd, false, $"宿主机未找到建筑定义：{cmd.DefName}");
            return;
        }

        if (!buildable.IsResearchFinished)
        {
            SendReply(cmd, false, $"该殖民地尚未研究：{buildable.LabelCap}");
            return;
        }

        ThingDef? stuff = null;
        if (buildable is ThingDef td && td.MadeFromStuff)
        {
            stuff = string.IsNullOrEmpty(cmd.StuffDefName)
                ? GenStuff.DefaultStuffFor(td)
                : (DefDatabase<ThingDef>.GetNamedSilentFail(cmd.StuffDefName) ?? GenStuff.DefaultStuffFor(td));
        }

        Rot4 rot = new Rot4(cmd.Rotation);
        int placed = 0;
        int limit = Math.Min(cmd.PackedCells.Count, 512);
        for (int i = 0; i < limit; i++)
        {
            RemoteCommandPacket.UnpackCell(cmd.PackedCells[i], out int cx, out int cz);
            IntVec3 cell = new IntVec3(cx, 0, cz);
            if (!cell.InBounds(map)) continue;

            if (GenConstruct.CanPlaceBlueprintAt(buildable, cell, rot, map, godMode: false, thingToIgnore: null, thing: null, stuffDef: stuff).Accepted)
            {
                Blueprint_Build bp = GenConstruct.PlaceBlueprintForBuild(buildable, cell, map, rot, Faction.OfPlayer, stuff);
                if (bp != null)
                {
                    PlanAttributionTracker.RecordThingAuthor(bp.thingIDNumber, cmd.SenderName);
                    placed++;
                }
            }
        }

        SendReply(cmd, placed > 0, placed > 0 ? $"已放置 {placed} 处「{buildable.LabelCap}」蓝图" : "所选位置无法放置蓝图。");
    }

    internal static bool ApplyWorkOrder(Map map, IntVec3 cell, RemoteCommandPacket cmd, Designator_Cancel cancel)
    {
        if (!cell.InBounds(map) || Find.CurrentMap != map || ReplicaClientManager.IsReplicaMap(map)) return false;
        if (cmd.DefName == "CancelThing")
        {
            if (cmd.ClickedThingIds.Count != 1 || cmd.PackedCells.Count != 1) return false;
            var things = cell.GetThingList(map);
            Thing? target = things.Find(t => t.thingIDNumber == cmd.ClickedThingIds[0]);
            // The first material delivery replaces the blueprint with a new ID.
            // Never cancel a finished building or a different project in this cell.
            target ??= things.Find(t => t is Frame frame && frame.Position == cell &&
                ConstructionTransition.Matches(frame, cmd.ClickedThingIds[0]));
            if (target == null || !cancel.CanDesignateThing(target).Accepted ||
                (target is Frame or Blueprint && target.Faction != Faction.OfPlayer)) return false;
            cancel.DesignateThing(target);
            return true;
        }
        if (cmd.DefName == "Cancel")
        {
            if (!cancel.CanDesignateCell(cell).Accepted) return false;
            cancel.DesignateSingleCell(cell);
            return true;
        }
        var manager = map.designationManager;
        var rock = cell.GetFirstMineable(map);
        if (cmd.DefName == DesignationDefOf.MineVein.defName)
        {
            if (cell.Fogged(map) || rock?.def.building?.veinMineable != true ||
                manager.DesignationAt(cell, DesignationDefOf.MineVein) != null) return false;
            Designator_MineVein.FloodFillDesignations(cell, map, rock.def);
            return true;
        }
        // Do not inherit the host's instant-mining debug mode for a guest order.
        if (cmd.DefName != DesignationDefOf.Mine.defName || (rock == null && !cell.Fogged(map)) ||
            manager.DesignationAt(cell, DesignationDefOf.Mine) != null ||
            manager.DesignationAt(cell, DesignationDefOf.MineVein) != null) return false;
        manager.AddDesignation(new Designation(cell, DesignationDefOf.Mine));
        manager.TryRemoveDesignation(cell, DesignationDefOf.SmoothWall);
        return true;
    }

    private static void ExecuteDesignateOrder(Map map, RemoteCommandPacket cmd)
    {
        string order = cmd.DefName;
        if (order == DesignationDefOf.Hunt.defName || order == DesignationDefOf.Tame.defName)
        {
            int count = WildlifeOrders.Execute(map, cmd);
            SendReply(cmd, count > 0, count == 0 ? "动物已离开或不符合指定条件。" :
                count < cmd.ClickedThingIds.Count ? $"已处理 {count}/{cmd.ClickedThingIds.Count} 只动物，其余目标不可用。" : "");
            return;
        }
        if (order is "PlanAdd" or "PlanRemove" or "PlanDelete" or "PlanColor" or "PlanHidden" or "PlanName")
        {
            bool ok = ReplicaPlanSync.Execute(map, cmd);
            ReplicaHostSampler.RequestPanelRefresh(map);
            SendReply(cmd, ok, ok ? string.Empty : "规划已变化，请重新选择。");
            return;
        }
        int applied = 0;
        int limit = Math.Min(cmd.PackedCells.Count, 1024);
        var cancel = order is "Cancel" or "CancelThing" || order == DesignationDefOf.Mine.defName ||
            order == DesignationDefOf.MineVein.defName ? new Designator_Cancel() : null;
        Designator_Plants? plants = order == "HarvestWood" ? new Designator_PlantsHarvestWood()
            : order == DesignationDefOf.HarvestPlant.defName ? new Designator_PlantsHarvest()
            : order == DesignationDefOf.CutPlant.defName ? new Designator_PlantsCut() : null;

        for (int i = 0; i < limit; i++)
        {
            RemoteCommandPacket.UnpackCell(cmd.PackedCells[i], out int cx, out int cz);
            IntVec3 cell = new IntVec3(cx, 0, cz);
            if (!cell.InBounds(map)) continue;

            if (cancel != null)
            {
                if (ApplyWorkOrder(map, cell, cmd, cancel)) applied++;
                continue;
            }
            if (plants != null)
            {
                if (plants.CanDesignateCell(cell).Accepted)
                {
                    plants.DesignateSingleCell(cell);
                    applied++;
                }
                continue;
            }
            switch (order)
            {
                case "BuildRoof":
                    map.areaManager.BuildRoof[cell] = true;
                    map.areaManager.NoRoof[cell] = false;
                    applied++;
                    break;
                case "NoRoof":
                    map.areaManager.NoRoof[cell] = true;
                    map.areaManager.BuildRoof[cell] = false;
                    applied++;
                    break;
                case "SmoothSurface":
                    var edifice = cell.GetEdifice(map);
                    DesignationDef smoothDef = (edifice != null && edifice.def.IsSmoothable)
                        ? DesignationDefOf.SmoothWall
                        : DesignationDefOf.SmoothFloor;
                    if (map.designationManager.DesignationAt(cell, smoothDef) == null)
                    {
                        map.designationManager.AddDesignation(new Designation(cell, smoothDef));
                        applied++;
                    }
                    break;
                default:
                    DesignationDef? desDef = DefDatabase<DesignationDef>.GetNamedSilentFail(order);
                    if (desDef == null) break;
                    if (desDef.targetType == TargetType.Cell)
                    {
                        if (map.designationManager.DesignationAt(cell, desDef) == null)
                        {
                            map.designationManager.AddDesignation(new Designation(cell, desDef));
                            applied++;
                        }
                    }
                    else
                    {
                        foreach (Thing t in cell.GetThingList(map))
                        {
                            if (t is Pawn) continue;
                            if (map.designationManager.DesignationOn(t, desDef) == null)
                            {
                                map.designationManager.AddDesignation(new Designation(t, desDef));
                                applied++;
                            }
                        }
                    }
                    break;
            }
        }

        SendReply(cmd, applied > 0, applied > 0 ? string.Empty : "无可标记目标。");
    }

    private static void ExecuteToggleForbid(Map map, RemoteCommandPacket cmd)
    {
        if (cmd.ClickedThingIds.Count is < 1 or > ReplicaItems.MaxRows || ReplicaClientManager.IsReplicaMap(map) ||
            !string.Equals(ReplicaHostSampler.FriendlyStreamKey(map), cmd.SettlementKey, StringComparison.OrdinalIgnoreCase))
        {
            SendReply(cmd, false, "无法在当前地图修改这些物品。");
            return;
        }
        var idSet = new HashSet<int>(cmd.ClickedThingIds);
        int count = 0;
        foreach (Thing t in map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver))
        {
            if (idSet.Remove(t.thingIDNumber) && ReplicaItemSync.CanForbid(map, t))
            {
                t.SetForbidden(cmd.BoolFlag, warnOnFail: false);
                count++;
                if (idSet.Count == 0) break;
            }
        }
        SendReply(cmd, count > 0, count > 0 ? string.Empty : "物品已移走，或不能更改允许状态。");
        if (count > 0) ReplicaHostSampler.RequestPanelRefresh(map);
    }

    private static void ExecuteSetWorkPriority(Map map, RemoteCommandPacket cmd)
    {
        WorkTypeDef? wt = DefDatabase<WorkTypeDef>.GetNamedSilentFail(cmd.DefName);
        if (wt == null) { SendReply(cmd, false, "Unknown WorkTypeDef."); return; }

        var pawns = ResolveControllablePawns(map, cmd);
        foreach (var p in pawns)
        {
            if (p.workSettings?.EverWork == true && !p.WorkTypeIsDisabled(wt))
                p.workSettings.SetPriority(wt, Math.Clamp(cmd.IntValue, 0, 4));
        }
        SendReply(cmd, pawns.Count > 0, string.Empty);
    }

    // Query and invocation must enumerate the exact same commands with the same filtering.
    // Never trust a supplied list index, nor bypass a disabled/hidden command by its ability def.
    private static IEnumerable<(Command Command, RemoteGizmoDescriptor Descriptor)> ProjectCommands(Pawn pawn)
    {
        using var selection = SelectForRemote([pawn]);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;
        foreach (Gizmo gizmo in pawn.GetGizmos())
        {
            if (SmartCombatTray.Describe(pawn, gizmo) is { } tray)
            {
                if (seen.Add(tray.GizmoKey)) yield return (new Command_Action(), tray);
                continue;
            }
            if (gizmo is not Command c || c is not (Command_Ability or Command_Action or Command_Toggle or Command_VerbTarget or Command_Target))
                continue;
            if (c is Command_Target target && !WeaponCommands.IsAttackCommand(target)) continue;
            int slot = index++;
            RemoteGizmoDescriptor desc;
            try
            {
                if (!c.Visible || c is Patch_PawnGizmosCoop.HostLock or Command_Ability { devGizmo: true } ||
                    (RimSphereMod.Compat != null && RimSphereMod.Compat.GizmoRules.TryGetValue(c.GetType().Name, out bool allowed) && !allowed))
                    continue;

                string label = c.LabelCap ?? c.defaultLabel ?? string.Empty;

                bool draft = c is Command_Toggle && (c.tutorTag is "Draft" or "Undraft" ||
                    c.hotKey == KeyBindingDefOf.Command_ColonistDraft || c.icon == TexCommand.Draft);
                bool fire = c is Command_Toggle && (c.tutorTag == "FireAtWillToggle" || c.icon == TexCommand.FireAtWill);
                var ability = (c as Command_Ability)?.Ability;
                // Replacing a weapon can produce the exact same label and icon.
                // Bind ordinary mod commands to their owning component as well.
                int source = (c switch
                {
                    Command_Toggle t => t.toggleAction?.Target,
                    Command_Action a => a.action?.Target,
                    _ => null
                } as ThingComp)?.parent?.thingIDNumber ?? 0;
                string key = draft ? RemoteGizmoDescriptor.DraftKey : fire ? RemoteGizmoDescriptor.FireAtWillKey :
                    ability != null ? "ability:" + ability.def.defName :
                    $"cmd:{slot}:{source}:{c.GetType().FullName}:{c.groupKey}:{c.icon?.name}:{label}";

                Color32 color = c.IconDrawColor;
                bool worldTarget = ability?.def.targetWorldCell == true;
                var targets = ability?.def.verbProperties?.targetParams;
                var mode = c is Command_Toggle ? GizmoTargetMode.Toggle : GizmoTargetMode.Immediate;
                if (ability?.def.targetRequired == true)
                    mode = targets?.canTargetLocations != false ? GizmoTargetMode.TargetCell :
                        targets.canTargetPawns && !targets.canTargetBuildings && !targets.canTargetItems && !targets.canTargetPlants
                        ? GizmoTargetMode.TargetPawn : GizmoTargetMode.TargetThing;

                desc = new RemoteGizmoDescriptor
                {
                    GizmoKey = key,
                    Label = label,
                    Description = LimitText(ability?.Tooltip ?? (c.Desc + c.DescPostfix), 1200),
                    IconPath = !string.IsNullOrEmpty(ability?.def.iconPath) ? ability.def.iconPath : RemoteGizmoIcons.Identify(c.icon),
                    TargetMode = mode,
                    Disabled = worldTarget || c.Disabled,
                    DisabledReason = worldTarget ? "共管暂不支持世界地图目标。" : LimitText(c.disabledReason, 256),
                    ToggleState = c is Command_Toggle toggle && toggle.isActive?.Invoke() == true,
                    CooldownRemainingPct = ability?.CooldownTicksTotal > 0
                        ? Math.Clamp((float)ability.CooldownTicksRemaining / ability.CooldownTicksTotal, 0f, 1f) : 0f,
                    HotKeyDefName = c.hotKey?.defName ?? string.Empty,
                    TopRightLabel = c.TopRightLabel ?? string.Empty,
                    Order = c.Order,
                    Shrinkable = c.shrinkable,
                    Groupable = c.groupable,
                    GroupKey = c.groupKey,
                    GroupKeyIgnoreContent = c.groupKeyIgnoreContent,
                    IconColor = (uint)(color.r << 24 | color.g << 16 | color.b << 8 | color.a),
                    IconScale = c.iconDrawScale,
                    IconAngle = c.iconAngle
                };
                if (!WeaponCommands.Describe(pawn, c, desc) && !VanillaExpandedAbilities.Describe(pawn, c, desc)
                    && ability == null && c.GetType().Assembly != typeof(Command).Assembly &&
                    (c.GetType().GetMethod(nameof(Command.ProcessInput), [typeof(Event)])?.DeclaringType?.Assembly != typeof(Command).Assembly ||
                     c is Command_Toggle { toggleAction: null } or Command_Action { action: null }))
                {
                    desc.Disabled = true;
                    desc.DisabledReason = "这个模组的按钮需要房主在自己的界面操作。";
                }
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 无法读取远程按钮 {c.GetType().Name}: {ex.Message}", c.GetType().GetHashCode());
                continue;
            }
            if (!seen.Add(desc.GizmoKey)) continue;
            yield return (c, desc);
            if (seen.Count >= 32) yield break;
        }
    }

    private static string LimitText(string? text, int length) =>
        string.IsNullOrEmpty(text) ? string.Empty : text.Length <= length ? text : text[..length] + "…";

    private static bool CanAssignLoadout(Map map, RemoteCommandPacket cmd) =>
        cmd.MayControlHostPawns && cmd.PawnIds.Count == 1 && !ReplicaClientManager.IsReplicaMap(map) &&
        !string.IsNullOrEmpty(cmd.SenderPlayerId) &&
        string.Equals(ReplicaHostSampler.FriendlyStreamKey(map), cmd.SettlementKey, StringComparison.OrdinalIgnoreCase);

    private static void ExecuteQueryGizmos(Map map, RemoteCommandPacket cmd)
    {
        var pawns = ResolveControllablePawns(map, cmd);
        var reply = new RemoteReplyPacket
        {
            RequestId = cmd.RequestId,
            SettlementKey = cmd.SettlementKey,
            TargetPlayerId = cmd.SenderPlayerId,
            Success = pawns.Count == 1
        };
        if (reply.Success)
        {
            if (Combat.WarClientManager.TryGetInvader(pawns[0].thingIDNumber, out _))
            {
                reply.Gizmos = BuildInvaderGizmos(pawns[0]);
            }
            else
            {
                bool canAssign = CanAssignLoadout(map, cmd);
                reply.Gizmos = ProjectCommands(pawns[0]).Select(x => x.Descriptor)
                    .Where(d => canAssign || !SmartCombatTray.Matches(d.GizmoKey)).ToList();
                if (canAssign && CombatExtendedLoadouts.Describe(pawns[0]) is { } loadout)
                    reply.Gizmos.Add(loadout);
            }
        }
        RimSphereRuntime.Transport.Send(reply);
    }

    private static void ExecuteTriggerGizmo(Map map, RemoteCommandPacket cmd)
    {
        var pawns = ResolveControllablePawns(map, cmd);
        if (pawns.Count != 1 || cmd.PawnIds.Count != 1)
        {
            SendReply(cmd, false, "小人当前不可操控或已被房主锁定。");
            return;
        }

        Pawn pawn = pawns[0];
        if (Combat.WarClientManager.TryGetInvader(pawn.thingIDNumber, out _))
        {
            ExecuteInvaderTriggerGizmo(map, pawn, cmd);
            return;
        }
        if (cmd.Label.StartsWith("ce:loadout:", StringComparison.Ordinal))
        {
            string? reason = CanAssignLoadout(map, cmd)
                ? CombatExtendedLoadouts.Execute(pawn, cmd)
                : "当前不能修改这名小人的配装。";
            if (reason == null)
            {
                MarkCommanded(pawns, cmd.SenderName);
                ReplicaHostSampler.RequestPanelRefresh(map);
            }
            SendReply(cmd, reason == null, reason ?? string.Empty);
            return;
        }
        foreach (var (command, desc) in ProjectCommands(pawn))
        {
            if (desc.GizmoKey != cmd.Label) continue;
            if (desc.Disabled)
            {
                SendReply(cmd, false, string.IsNullOrEmpty(desc.DisabledReason) ? "按钮当前不可用。" : desc.DisabledReason);
                return;
            }
            if (SmartCombatTray.Matches(desc.GizmoKey))
            {
                string? reason = CanAssignLoadout(map, cmd) ? SmartCombatTray.Execute(pawn, desc, cmd)
                    : "没有此小人的操控权限。";
                if (reason != null) { SendReply(cmd, false, reason); return; }
                ReplicaHostSampler.RequestPanelRefresh(map);
            }
            else if (WeaponCommands.Matches(desc.GizmoKey) || desc.GizmoKey.StartsWith("vef:", StringComparison.Ordinal))
            {
                string? error = WeaponCommands.Matches(desc.GizmoKey)
                    ? WeaponCommands.Execute(pawn, command, desc, cmd)
                    : VanillaExpandedAbilities.Execute(pawn, command, desc, cmd);
                if (error != null)
                {
                    SendReply(cmd, false, error);
                    return;
                }
                ReplicaHostSampler.RequestPanelRefresh(map);
            }
            else if (command is Command_Ability abilityCommand)
            {
                Ability ab = abilityCommand.Ability;
                LocalTargetInfo target = new(pawn);
                if (ab.def.targetRequired)
                {
                    if (cmd.ClickedThingIds.Count > 0)
                    {
                        Thing? thing = map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == cmd.ClickedThingIds[0]);
                        if (thing == null || !thing.Spawned || thing.Map != map)
                        {
                            SendReply(cmd, false, "目标已经离开地图，请重新选择。");
                            return;
                        }
                        target = new LocalTargetInfo(thing);
                    }
                    else
                    {
                        var cell = new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ);
                        if (!cell.InBounds(map) || desc.TargetMode != GizmoTargetMode.TargetCell)
                        {
                            SendReply(cmd, false, "请重新选择有效目标。");
                            return;
                        }
                        target = new LocalTargetInfo(cell);
                    }
                }
                if (!ab.CanQueueCast || !ab.CanApplyOn(target) || (ab.def.targetRequired && !ab.verb.ValidateTarget(target, false)))
                {
                    SendReply(cmd, false, "技能或目标当前不可用。");
                    return;
                }
                ab.QueueCastingJob(target, LocalTargetInfo.Invalid);
            }
            else if (command is not Command_Toggle || desc.ToggleState != cmd.BoolFlag)
            {
                // Toggle requests carry the desired state, so a delayed click cannot undo a host change.
                command.ProcessInput(null);
            }
            MarkCommanded(pawns, cmd.SenderName);
            SendReply(cmd, true, string.Empty);
            return;
        }
        SendReply(cmd, false, "按钮已变化，请刷新后再试。");
    }

    private static void HandleInvaderFloatMenuQuery(Map map, List<Pawn> pawns, RemoteCommandPacket cmd)
    {
        var cell = new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ);
        Thing? target = null;
        if (cmd.ClickedThingIds.Count == 1)
        {
            int tid = cmd.ClickedThingIds[0];
            target = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == tid)
                ?? map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == tid);
        }
        else if (cell.InBounds(map) && !cell.Fogged(map))
        {
            target = cell.GetThingList(map).FirstOrDefault(t =>
                t is Pawn or Building && !Combat.WarClientManager.TryGetInvader(t.thingIDNumber, out _));
        }
        if (target != null && Combat.WarClientManager.TryGetInvader(target.thingIDNumber, out _))
            target = null;

        if (cmd.ClickedThingIds.Count == 0 && target == null && cell.InBounds(map) && cell.Standable(map))
        {
            OrderGoto(map, pawns, cmd);
            return;
        }

        var reply = new RemoteReplyPacket
        {
            RequestId = cmd.RequestId,
            SettlementKey = cmd.SettlementKey,
            TargetPlayerId = cmd.SenderPlayerId,
            Success = true,
            FloatMenuTitle = pawns.Count == 1 ? pawns[0].LabelShortCap : $"{pawns.Count} 名出征小人"
        };

        if (target != null && target.Spawned && !target.Position.Fogged(map))
        {
            bool hasRanged = pawns.Any(p => p.equipment?.PrimaryEq?.PrimaryVerb is { IsMeleeAttack: false });
            if (hasRanged)
            {
                reply.MenuOptions.Add(new RemoteMenuOptionDto
                {
                    Label = $"射击 {target.LabelShortCap}",
                    TargetId = target.thingIDNumber
                });
            }
            reply.MenuOptions.Add(new RemoteMenuOptionDto
            {
                Label = $"近战攻击 {target.LabelShortCap}",
                TargetId = target.thingIDNumber
            });
        }
        if (cell.InBounds(map) && cell.Standable(map))
        {
            reply.MenuOptions.Add(new RemoteMenuOptionDto { Label = "移动到此处" });
        }
        RimSphereRuntime.Transport.Send(reply);
    }

    private static void HandleInvaderFloatMenuInvoke(Map map, List<Pawn> pawns, RemoteCommandPacket cmd)
    {
        if (cmd.Label == "移动到此处")
        {
            OrderGoto(map, pawns, cmd);
            return;
        }
        Thing? target = null;
        if (cmd.ClickedThingIds.Count == 1)
        {
            int tid = cmd.ClickedThingIds[0];
            target = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == tid)
                ?? map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == tid);
        }
        else
        {
            var cell = new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ);
            if (cell.InBounds(map))
                target = cell.GetThingList(map).FirstOrDefault(t =>
                    t is Pawn or Building && !Combat.WarClientManager.TryGetInvader(t.thingIDNumber, out _));
        }
        if (target == null || !target.Spawned || target.Position.Fogged(map))
        {
            SendReply(cmd, false, "目标已离开视野或不可攻击。");
            return;
        }
        bool wantRanged = cmd.Label.StartsWith("射击 ", StringComparison.Ordinal);
        int ordered = 0;
        foreach (var p in pawns)
        {
            if (!p.Spawned || p.Dead || p.Downed) continue;
            bool canRanged = p.equipment?.PrimaryEq?.PrimaryVerb is { IsMeleeAttack: false };
            var job = wantRanged && canRanged
                ? JobMaker.MakeJob(JobDefOf.AttackStatic, target)
                : JobMaker.MakeJob(JobDefOf.AttackMelee, target);
            job.playerForced = true;
            if (job.def == JobDefOf.AttackMelee)
                job.locomotionUrgency = Verse.AI.LocomotionUrgency.Sprint;
            p.jobs?.TryTakeOrderedJob(job, Verse.AI.JobTag.DraftedOrder);
            ordered++;
        }
        SendReply(cmd, ordered > 0, ordered > 0 ? string.Empty : "没有可发起攻击的小人。");
    }

    private static List<RemoteGizmoDescriptor> BuildInvaderGizmos(Pawn pawn)
    {
        var list = new List<RemoteGizmoDescriptor>
        {
            new()
            {
                GizmoKey = "invader:attack",
                Label = "攻击目标",
                Description = "命令该出征小人射击或近战攻击指定目标。",
                IconPath = RemoteGizmoIcons.Identify(TexCommand.Attack),
                TargetMode = GizmoTargetMode.TargetThing,
                Order = -20f
            },
            new()
            {
                GizmoKey = "invader:move",
                Label = "移动到",
                Description = "命令该出征小人快速移动到目标位置。",
                IconPath = RemoteGizmoIcons.Identify(TexCommand.Draft),
                TargetMode = GizmoTargetMode.TargetCell,
                Order = -19f
            }
        };
        if (pawn.abilities?.AllAbilitiesForReading is { Count: > 0 } abilities)
        {
            foreach (var ab in abilities)
            {
                if (ab?.def == null || ab.def.targetWorldCell) continue;
                var targets = ab.def.verbProperties?.targetParams;
                var mode = !ab.def.targetRequired
                    ? GizmoTargetMode.Immediate
                    : targets?.canTargetLocations != false
                        ? GizmoTargetMode.TargetCell
                        : targets.canTargetPawns && !targets.canTargetBuildings && !targets.canTargetItems
                            ? GizmoTargetMode.TargetPawn
                            : GizmoTargetMode.TargetThing;
                list.Add(new RemoteGizmoDescriptor
                {
                    GizmoKey = "ability:" + ab.def.defName,
                    Label = ab.def.LabelCap,
                    Description = LimitText(ab.Tooltip, 1200),
                    IconPath = ab.def.iconPath ?? string.Empty,
                    TargetMode = mode,
                    Disabled = !ab.CanCast,
                    CooldownRemainingPct = ab.CooldownTicksTotal > 0
                        ? Math.Clamp((float)ab.CooldownTicksRemaining / ab.CooldownTicksTotal, 0f, 1f) : 0f
                });
            }
        }
        return list;
    }

    private static void ExecuteInvaderTriggerGizmo(Map map, Pawn pawn, RemoteCommandPacket cmd)
    {
        if (cmd.Label == "invader:move")
        {
            OrderGoto(map, new List<Pawn> { pawn }, cmd);
            return;
        }
        if (cmd.Label == "invader:attack")
        {
            Thing? target = cmd.ClickedThingIds.Count > 0
                ? (map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == cmd.ClickedThingIds[0])
                   ?? map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == cmd.ClickedThingIds[0]))
                : null;
            if (target == null || !target.Spawned || target.Position.Fogged(map))
            {
                SendReply(cmd, false, "请指定视野内的有效敌对目标。");
                return;
            }
            bool canRanged = pawn.equipment?.PrimaryEq?.PrimaryVerb is { IsMeleeAttack: false };
            var job = canRanged
                ? JobMaker.MakeJob(JobDefOf.AttackStatic, target)
                : JobMaker.MakeJob(JobDefOf.AttackMelee, target);
            job.playerForced = true;
            if (!canRanged) job.locomotionUrgency = Verse.AI.LocomotionUrgency.Sprint;
            pawn.jobs?.TryTakeOrderedJob(job, Verse.AI.JobTag.DraftedOrder);
            SendReply(cmd, true, string.Empty);
            return;
        }
        if (cmd.Label.StartsWith("ability:", StringComparison.Ordinal))
        {
            string defName = cmd.Label["ability:".Length..];
            var ab = pawn.abilities?.AllAbilitiesForReading?.FirstOrDefault(a => a?.def?.defName == defName);
            if (ab == null)
            {
                SendReply(cmd, false, "技能不存在或不可用。");
                return;
            }
            LocalTargetInfo target = new(pawn);
            if (ab.def.targetRequired)
            {
                if (cmd.ClickedThingIds.Count > 0)
                {
                    Thing? thing = map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == cmd.ClickedThingIds[0]);
                    if (thing == null || !thing.Spawned || thing.Map != map)
                    {
                        SendReply(cmd, false, "目标已离开地图。");
                        return;
                    }
                    target = new LocalTargetInfo(thing);
                }
                else
                {
                    var cell = new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ);
                    if (!cell.InBounds(map))
                    {
                        SendReply(cmd, false, "请重新选择有效目标。");
                        return;
                    }
                    target = new LocalTargetInfo(cell);
                }
            }
            if (!ab.CanQueueCast || !ab.CanApplyOn(target))
            {
                SendReply(cmd, false, "技能或目标当前不可用。");
                return;
            }
            ab.QueueCastingJob(target, LocalTargetInfo.Invalid);
            SendReply(cmd, true, string.Empty);
            return;
        }
        SendReply(cmd, false, "不支持的出征指令。");
    }

    private static void SendReply(RemoteCommandPacket cmd, bool success, string message)
    {
        RimSphereRuntime.Transport.Send(new RemoteReplyPacket
        {
            RequestId = cmd.RequestId,
            SettlementKey = cmd.SettlementKey,
            TargetPlayerId = cmd.SenderPlayerId,
            Success = success,
            Message = message
        });
    }
}
