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

    // Dispatch input against authoritative game objects.
    public static void OnRemoteCommand(RemoteCommandPacket cmd)
    {
        Map? map = ReplicaHostSampler.ResolveHostedMap(cmd.SettlementKey);
        if (map == null || map.Disposed)
        {
            SendReply(cmd, false, RimText.Get("目标殖民地地图当前不可用。"));
            return;
        }

        try
        {
            using var _ = new MapContextScope(map);
            using var remote = new UI.CoopAccess.RemoteScope();
            switch (cmd.Kind)
            {
                case RemoteCommandKind.ModAction:
                    if (Replica.ReplicaMechanitorSync.TryHandleHostAction(map, cmd))
                    {
                        SendReply(cmd, true, string.Empty);
                        break;
                    }
                    string? modError = ModSyncBridge.Execute(map, cmd);
                    if (modError == null) ReplicaHostSampler.RequestPanelRefresh(map);
                    SendReply(cmd, modError == null, modError ?? string.Empty);
                    break;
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
                    Compat.ModSyncBridge.ForceRefreshGlobals();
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
                        SendReply(cmd, false, RimText.Get("这名角色不能由你分配活动区。"));
                        return;
                    }
                    // Zone IDs are local to a map. A command that outlived its subscription
                    // must never fall through to the first home map of a different game.
                    string? zoneError = string.Equals(ReplicaHostSampler.FriendlyStreamKey(map),
                        cmd.SettlementKey, StringComparison.OrdinalIgnoreCase)
                        ? ReplicaZoneSync.Execute(map, cmd)
                        : RimText.Get("区域所属地图已关闭，请重新加入共管。");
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
                        SendReply(cmd, false, RimText.Get("这张地图已结束共管。"));
                        return;
                    }
                    if (cmd.Kind is RemoteCommandKind.QueryComponents or RemoteCommandKind.EditComponent)
                    {
                        RimSphereRuntime.Transport.Send(ComponentBridge.Handle(map, cmd));
                        return;
                    }
                    if ((cmd.Kind == RemoteCommandKind.EditPawn || (cmd.Kind == RemoteCommandKind.EditBed && cmd.PawnIds.Count != 0))
                        && (cmd.PawnIds.Count != 1 || ResolveControllablePawns(map, cmd, allowDowned: true).Count != 1)
                        && ReplicaPawnSync.PrisonerForEdit(map, cmd) == null)
                    {
                        SendReply(cmd, false, RimText.Get("这名小人无法由你操作。"));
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
            SendReply(cmd, false, string.Format(RimText.Get("宿主机执行失败：{0}"), ex.Message));
        }
    }

    private static List<Pawn> ResolveControllablePawns(Map map, RemoteCommandPacket cmd, bool allowDowned = false)
    {
        var result = new List<Pawn>();
        var idSet = new HashSet<int>(cmd.PawnIds);
        foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
        {
            if (p == null || !idSet.Contains(p.thingIDNumber) || p.Dead || p.IsPrisoner ||
                (!allowDowned && (p.Downed || p.InMentalState))) continue;

            // 1. Active PvP invading pawn: ONLY its attacking player can command it remotely.
            if (Combat.WarClientManager.TryGetDeployedInvader(p, out var invader))
            {
                if (Combat.WarClientManager.CanCommandInvader(p) &&
                    string.Equals(invader.AttackerPlayerId, cmd.SenderPlayerId, StringComparison.OrdinalIgnoreCase))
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
            SendReply(cmd, false, RimText.Get("没有可操作的小人（可能已被房主锁定）。"));
            return;
        }
        foreach (var p in pawns)
        {
            if (Combat.WarClientManager.TryGetDeployedInvader(p, out _))
                Combat.WarClientManager.SetInvaderDrafted(p, cmd.BoolFlag);
            else if (p.drafter != null)
                p.drafter.Drafted = cmd.BoolFlag;
        }
        MarkCommanded(pawns, cmd.SenderName);
        SendReply(cmd, true, string.Empty);
    }

    private static void ExecuteFireAtWillToggle(Map map, RemoteCommandPacket cmd)
    {
        var pawns = ResolveControllablePawns(map, cmd);
        if (pawns.Count == 0)
        {
            SendReply(cmd, false, RimText.Get("没有可操作的小人（可能已被房主锁定）。"));
            return;
        }
        foreach (var p in pawns)
        {
            if (Combat.WarClientManager.TryGetDeployedInvader(p, out _))
                Combat.WarClientManager.SetInvaderFireAtWill(p, cmd.BoolFlag);
            else if (p.drafter != null)
                p.drafter.FireAtWill = cmd.BoolFlag;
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
            SendReply(cmd, false, RimText.Get("所选小人不可操控或已被房主锁定。"));
            return;
        }
        if (pawns.All(p => Combat.WarClientManager.TryGetDeployedInvader(p, out _)))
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
                SendReply(cmd, false, RimText.Get("目标已离开地图或不再可见。"));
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
            FloatMenuTitle = pawns.Count == 1 ? pawns[0].LabelShortCap : string.Format(RimText.Get("{0} 名殖民者"), pawns.Count)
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

    // Rebuild the menu on the host before invoking a choice.
    private static void ExecuteFloatMenuInvoke(Map map, RemoteCommandPacket cmd)
    {
        if (World.GravshipCoopGuard.TryHandleDirectLaunchRequest(map, cmd))
            return;

        if (cmd.DefName is "DirectEquip" or "DirectWear" && cmd.ClickedThingIds.Count == 1)
        {
            var equipPawns = ResolveControllablePawns(map, cmd);
            if (equipPawns.Count != 1)
            {
                SendReply(cmd, false, RimText.Get("所选小人不可操控。"));
                return;
            }
            var item = map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == cmd.ClickedThingIds[0]);
            if (item is not { Spawned: true } || item.Position.Fogged(map))
            {
                SendReply(cmd, false, RimText.Get("目标装备已移走或不可见。"));
                return;
            }
            var jobDef = cmd.DefName == "DirectEquip" ? JobDefOf.Equip : JobDefOf.Wear;
            bool ok = equipPawns[0].jobs?.TryTakeOrderedJob(JobMaker.MakeJob(jobDef, item), Verse.AI.JobTag.Misc) == true;
            SendReply(cmd, ok, ok ? string.Empty : RimText.Get("无法安排穿戴或装备。"));
            return;
        }

        var pawns = ResolveControllablePawns(map, cmd);
        if (pawns.Count == 0)
        {
            SendReply(cmd, false, RimText.Get("所选小人不可操控。"));
            return;
        }
        if (pawns.All(p => Combat.WarClientManager.TryGetDeployedInvader(p, out _)))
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
                SendReply(cmd, false, RimText.Get("目标不再可见。"));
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
            SendReply(cmd, false, RimText.Get("该右键操作已失效或条件变化。"));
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
            SendReply(cmd, false, string.Format(RimText.Get("宿主机未找到建筑定义：{0}"), cmd.DefName));
            return;
        }

        if (!buildable.IsResearchFinished)
        {
            SendReply(cmd, false, string.Format(RimText.Get("该殖民地尚未研究：{0}"), buildable.LabelCap));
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

            if (CheckRemoteBlueprint(buildable, cell, rot, map, stuff).Accepted)
            {
                Blueprint_Build bp = GenConstruct.PlaceBlueprintForBuild(buildable, cell, map, rot, Faction.OfPlayer, stuff);
                if (bp != null)
                {
                    PlanAttributionTracker.RecordThingAuthor(bp.thingIDNumber, cmd.SenderName);
                    placed++;
                }
            }
        }

        SendReply(cmd, placed > 0, placed > 0 ? string.Format(RimText.Get("已放置 {0} 处「{1}」蓝图"), placed, buildable.LabelCap) : RimText.Get("所选位置无法放置蓝图。"));
    }

    internal static bool ApplyWorkOrder(Map map, IntVec3 cell, RemoteCommandPacket cmd, Designator_Cancel cancel)
    {
        if (!cell.InBounds(map) || Find.CurrentMap != map || ReplicaClientManager.IsReplicaMap(map)) return false;
        // A generic cancel must not bypass the host lock on a slaughter or release order.
        bool ProtectedAnimal(Thing t) => t is Pawn p && p.IsAnimal &&
            (map.designationManager.DesignationOn(p, DesignationDefOf.Slaughter) != null ||
             map.designationManager.DesignationOn(p, DesignationDefOf.ReleaseAnimalToWild) != null) &&
            !ReplicaPawnSync.CanEditAnimal(p, cmd);
        if (cmd.DefName == "CancelThing")
        {
            if (cmd.ClickedThingIds.Count != 1 || cmd.PackedCells.Count != 1) return false;
            var things = cell.GetThingList(map);
            Thing? target = things.Find(t => t.thingIDNumber == cmd.ClickedThingIds[0]);
            // The first material delivery replaces the blueprint with a new ID.
            // Never cancel a finished building or a different project in this cell.
            target ??= things.Find(t => t is Frame frame && frame.Position == cell &&
                ConstructionTransition.Matches(frame, cmd.ClickedThingIds[0]));
            if (target == null || ProtectedAnimal(target) || !cancel.CanDesignateThing(target).Accepted ||
                (target is Frame or Blueprint && target.Faction != Faction.OfPlayer)) return false;
            cancel.DesignateThing(target);
            return true;
        }
        if (cmd.DefName == "Cancel")
        {
            if (cell.GetThingList(map).Any(ProtectedAnimal) || !cancel.CanDesignateCell(cell).Accepted) return false;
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

    // Apply designations to the host's current targets.
    private static void ExecuteDesignateOrder(Map map, RemoteCommandPacket cmd)
    {
        string order = cmd.DefName;
        if (order == DesignationDefOf.Hunt.defName || order == DesignationDefOf.Tame.defName)
        {
            int count = WildlifeOrders.Execute(map, cmd);
            SendReply(cmd, count > 0, count == 0 ? RimText.Get("动物已离开或不符合指定条件。") :
                count < cmd.ClickedThingIds.Count ? string.Format(RimText.Get("已处理 {0}/{1} 只动物，其余目标不可用。"), count, cmd.ClickedThingIds.Count) : "");
            return;
        }
        if (order is "PlanAdd" or "PlanRemove" or "PlanDelete" or "PlanColor" or "PlanHidden" or "PlanName")
        {
            bool ok = ReplicaPlanSync.Execute(map, cmd);
            ReplicaHostSampler.RequestPanelRefresh(map);
            SendReply(cmd, ok, ok ? string.Empty : RimText.Get("规划已变化，请重新选择。"));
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
                        bool remove = cmd.Label == "DirectRemove";
                        if (desDef.targetType == TargetType.Cell)
                        {
                            var existing = map.designationManager.DesignationAt(cell, desDef);
                            if (remove)
                            {
                                if (existing != null)
                                {
                                    map.designationManager.RemoveDesignation(existing);
                                    applied++;
                                }
                            }
                            else if (existing == null)
                            {
                                map.designationManager.AddDesignation(new Designation(cell, desDef));
                                applied++;
                            }
                        }
                        else if (cmd.ClickedThingIds.Count > 0)
                        {
                            var targetSet = cmd.ClickedThingIds.ToHashSet();
                            foreach (Thing t in cell.GetThingList(map))
                            {
                                if (!targetSet.Contains(t.thingIDNumber)) continue;
                                var existing = map.designationManager.DesignationOn(t, desDef);
                                if (remove)
                                {
                                    if (existing != null)
                                    {
                                        map.designationManager.RemoveDesignation(existing);
                                        applied++;
                                    }
                                }
                                else if (existing == null)
                                {
                                    map.designationManager.AddDesignation(new Designation(t, desDef));
                                    applied++;
                                }
                            }
                        }
                        else
                        {
                            foreach (Thing t in cell.GetThingList(map))
                            {
                                if (t is Pawn) continue;
                                var existing = map.designationManager.DesignationOn(t, desDef);
                                if (remove)
                                {
                                    if (existing != null)
                                    {
                                        map.designationManager.RemoveDesignation(existing);
                                        applied++;
                                    }
                                }
                                else if (existing == null)
                                {
                                    map.designationManager.AddDesignation(new Designation(t, desDef));
                                    applied++;
                                }
                            }
                        }
                        break;
            }
        }

        SendReply(cmd, applied > 0, applied > 0 ? string.Empty : RimText.Get("无可标记目标。"));
    }

    private static void ExecuteToggleForbid(Map map, RemoteCommandPacket cmd)
    {
        if (cmd.ClickedThingIds.Count is < 1 or > ReplicaItems.MaxRows || ReplicaClientManager.IsReplicaMap(map) ||
            !string.Equals(ReplicaHostSampler.FriendlyStreamKey(map), cmd.SettlementKey, StringComparison.OrdinalIgnoreCase))
        {
            SendReply(cmd, false, RimText.Get("无法在当前地图修改这些物品。"));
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
        if (idSet.Count > 0)
        {
            foreach (Thing t in map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse))
            {
                if (idSet.Remove(t.thingIDNumber) && ReplicaItemSync.CanForbid(map, t))
                {
                    t.SetForbidden(cmd.BoolFlag, warnOnFail: false);
                    count++;
                    if (idSet.Count == 0) break;
                }
            }
        }
        SendReply(cmd, count > 0, count > 0 ? string.Empty : RimText.Get("物品已移走，或不能更改允许状态。"));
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
                Replica.ReplicaWorkScheduleSync.SetHostPrioritySafe(p, wt, cmd.IntValue);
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
                    DisabledReason = worldTarget ? RimText.Get("共管暂不支持世界地图目标。") : LimitText(c.disabledReason, 256),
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
                    desc.DisabledReason = RimText.Get("这个模组的按钮需要房主在自己的界面操作。");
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
            if (Combat.WarClientManager.TryGetDeployedInvader(pawns[0], out _))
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

    // Resolve the command on the original object.
    private static void ExecuteTriggerGizmo(Map map, RemoteCommandPacket cmd)
    {
        var pawns = ResolveControllablePawns(map, cmd);
        if (pawns.Count != 1 || cmd.PawnIds.Count != 1)
        {
            SendReply(cmd, false, RimText.Get("小人当前不可操控或已被房主锁定。"));
            return;
        }

        Pawn pawn = pawns[0];
        if (Combat.WarClientManager.TryGetDeployedInvader(pawn, out _))
        {
            ExecuteInvaderTriggerGizmo(map, pawn, cmd);
            return;
        }
        if (cmd.Label.StartsWith("ce:loadout:", StringComparison.Ordinal))
        {
            string? reason = CanAssignLoadout(map, cmd)
                ? CombatExtendedLoadouts.Execute(pawn, cmd)
                : RimText.Get("当前不能修改这名小人的配装。");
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
                SendReply(cmd, false, string.IsNullOrEmpty(desc.DisabledReason) ? RimText.Get("按钮当前不可用。") : desc.DisabledReason);
                return;
            }
            if (SmartCombatTray.Matches(desc.GizmoKey))
            {
                string? reason = CanAssignLoadout(map, cmd) ? SmartCombatTray.Execute(pawn, desc, cmd)
                    : RimText.Get("没有此小人的操控权限。");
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
                            SendReply(cmd, false, RimText.Get("目标已经离开地图，请重新选择。"));
                            return;
                        }
                        target = new LocalTargetInfo(thing);
                    }
                    else
                    {
                        var cell = new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ);
                        if (!cell.InBounds(map) || desc.TargetMode != GizmoTargetMode.TargetCell)
                        {
                            SendReply(cmd, false, RimText.Get("请重新选择有效目标。"));
                            return;
                        }
                        target = new LocalTargetInfo(cell);
                    }
                }
                if (!ab.CanQueueCast || !ab.CanApplyOn(target) || (ab.def.targetRequired && !ab.verb.ValidateTarget(target, false)))
                {
                    SendReply(cmd, false, RimText.Get("技能或目标当前不可用。"));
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
        SendReply(cmd, false, RimText.Get("按钮已变化，请刷新后再试。"));
    }

    private static int ComputeInvaderPickupCount(Pawn pawn, Thing item)
    {
        if (pawn?.inventory?.innerContainer == null || item == null || item.stackCount <= 0 ||
            !MassUtility.CanEverCarryAnything(pawn))
            return 0;
        int canTake = MassUtility.CountToPickUpUntilOverEncumbered(pawn, item);
        return Math.Clamp(canTake, 0, item.stackCount);
    }

    private static bool TryGetOwnInvaderPackAnimal(Map map, string attackerPlayerId, int thingId, out Pawn packAnimal)
    {
        packAnimal = null!;
        if (thingId <= 0) return false;
        if (!Combat.WarClientManager.TryGetInvader(thingId, out var rec) ||
            !string.Equals(rec.AttackerPlayerId, attackerPlayerId, StringComparison.OrdinalIgnoreCase))
            return false;
        Pawn? candidate = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == thingId);
        if (candidate == null || !Combat.WarClientManager.CanCommandInvader(candidate) || !candidate.RaceProps.Animal ||
            candidate.inventory?.innerContainer == null || !MassUtility.CanEverCarryAnything(candidate))
            return false;
        packAnimal = candidate;
        return true;
    }

    // Build options available to the invading pawn.
    private static void HandleInvaderFloatMenuQuery(Map map, List<Pawn> pawns, RemoteCommandPacket cmd)
    {
        var cell = new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ);
        Thing? target = null;
        Pawn? ownPackAnimal = null;

        if (cmd.ClickedThingIds.Count == 1)
        {
            int tid = cmd.ClickedThingIds[0];
            if (TryGetOwnInvaderPackAnimal(map, cmd.SenderPlayerId, tid, out var pa) &&
                pawns.Any(p => p.thingIDNumber != tid && p.RaceProps.Humanlike && p.inventory?.innerContainer?.Count > 0))
            {
                ownPackAnimal = pa;
            }
            else
            {
                target = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == tid)
                    ?? map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == tid);
            }
        }
        else if (cell.InBounds(map) && !cell.Fogged(map))
        {
            target = cell.GetThingList(map).FirstOrDefault(t =>
                t is Pawn or Building && !Combat.WarClientManager.TryGetInvader(t.thingIDNumber, out _));
        }
        if (target != null && Combat.WarClientManager.TryGetInvader(target.thingIDNumber, out _))
            target = null;

        var lootItems = new List<Thing>();
        if (cell.InBounds(map) && !cell.Fogged(map))
        {
            foreach (Thing t in cell.GetThingList(map))
            {
                if (t == null || !t.Spawned || t.def.category != ThingCategory.Item || !t.def.EverHaulable)
                    continue;
                lootItems.Add(t);
                if (lootItems.Count >= 6) break;
            }
        }

        bool anyDrafted = pawns.Any(p => Combat.WarClientManager.TryGetInvader(p.thingIDNumber, out var inv) && inv.Drafted);
        if (ownPackAnimal == null && target == null && lootItems.Count == 0 &&
            cmd.ClickedThingIds.Count == 0 && cell.InBounds(map) && cell.Standable(map) && anyDrafted)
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
            FloatMenuTitle = pawns.Count == 1 ? pawns[0].LabelShortCap : string.Format(RimText.Get("{0} 名出征单位"), pawns.Count)
        };

        if (ownPackAnimal != null)
        {
            reply.MenuOptions.Add(new RemoteMenuOptionDto
            {
                Label = $"将背包战利品交给 {ownPackAnimal.LabelShortCap}",
                TargetId = ownPackAnimal.thingIDNumber
            });
        }

        if (target != null && target.Spawned && !target.Position.Fogged(map))
        {
            bool hasRanged = pawns.Any(p => !p.WorkTagIsDisabled(WorkTags.Violent) &&
                                            p.equipment?.PrimaryEq?.PrimaryVerb is { IsMeleeAttack: false });
            bool hasViolent = pawns.Any(p => !p.WorkTagIsDisabled(WorkTags.Violent) &&
                                             (!p.RaceProps.Animal || !p.RaceProps.packAnimal));
            if (hasRanged)
            {
                reply.MenuOptions.Add(new RemoteMenuOptionDto
                {
                    Label = $"射击 {target.LabelShortCap}",
                    TargetId = target.thingIDNumber
                });
            }
            if (hasViolent)
            {
                reply.MenuOptions.Add(new RemoteMenuOptionDto
                {
                    Label = $"近战攻击 {target.LabelShortCap}",
                    TargetId = target.thingIDNumber
                });
            }
        }

        foreach (Thing item in lootItems)
        {
            int maxTake = 0;
            for (int i = 0; i < pawns.Count; i++)
            {
                int can = ComputeInvaderPickupCount(pawns[i], item);
                if (can > maxTake) maxTake = can;
            }
            reply.MenuOptions.Add(new RemoteMenuOptionDto
            {
                Label = maxTake <= 0
                    ? $"拾取 {item.LabelShortCap}（背包已满或无法背负）"
                    : $"拾取 {item.LabelShortCap}（放入背包）",
                TargetId = item.thingIDNumber,
                Disabled = maxTake <= 0
            });
        }

        if (cell.InBounds(map) && cell.Standable(map))
        {
            reply.MenuOptions.Add(new RemoteMenuOptionDto { Label = "移动到此处" });
        }
        RimSphereRuntime.Transport.Send(reply);
    }

    // Match the returned action against the host menu.
    private static void HandleInvaderFloatMenuInvoke(Map map, List<Pawn> pawns, RemoteCommandPacket cmd)
    {
        if (cmd.Label == "移动到此处")
        {
            OrderGoto(map, pawns, cmd);
            return;
        }

        if (cmd.Label.StartsWith("将背包战利品交给 ", StringComparison.Ordinal))
        {
            int animalId = cmd.ClickedThingIds.Count > 0 ? cmd.ClickedThingIds[0] : 0;
            if (!TryGetOwnInvaderPackAnimal(map, cmd.SenderPlayerId, animalId, out var packAnimal))
            {
                SendReply(cmd, false, RimText.Get("目标驮畜当前不可用。"));
                return;
            }

            bool movedCloser = false;
            int transferredStacks = 0;
            foreach (var p in pawns)
            {
                if (!p.Spawned || p.Dead || p.Downed || p.thingIDNumber == animalId ||
                    p.inventory?.innerContainer == null || p.inventory.innerContainer.Count == 0)
                    continue;
                if (p.Position.DistanceTo(packAnimal.Position) > 4f)
                {
                    var go = JobMaker.MakeJob(JobDefOf.Goto, packAnimal.Position);
                    go.playerForced = true;
                    go.locomotionUrgency = LocomotionUrgency.Sprint;
                    if (p.jobs?.TryTakeOrderedJob(go, JobTag.DraftedOrder) == true)
                        movedCloser = true;
                    continue;
                }
                var carried = p.inventory.innerContainer.ToList();
                foreach (var item in carried)
                {
                    if (MassUtility.FreeSpace(packAnimal) <= 0.001f) break;
                    int count = Math.Clamp(MassUtility.CountToPickUpUntilOverEncumbered(packAnimal, item), 0, item.stackCount);
                    if (count <= 0) continue;
                    int moved = p.inventory.innerContainer.TryTransferToContainer(item, packAnimal.inventory.innerContainer, count);
                    if (moved > 0) transferredStacks++;
                }
            }
            if (transferredStacks > 0)
                SendReply(cmd, true, string.Format(RimText.Get("已将 {0} 组物品装入 {1} 背包。"), transferredStacks, packAnimal.LabelShortCap));
            else if (movedCloser)
                SendReply(cmd, true, RimText.Get("正在前往驮畜身旁，靠近后再次右键即可装入战利品。"));
            else
                SendReply(cmd, false, RimText.Get("没有可转移的物品或驮畜负重已满。"));
            return;
        }

        if (cmd.Label.StartsWith("拾取 ", StringComparison.Ordinal))
        {
            Thing? item = cmd.ClickedThingIds.Count == 1
                ? map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == cmd.ClickedThingIds[0])
                : null;
            if (item == null || !item.Spawned || item.Position.Fogged(map) ||
                item.def.category != ThingCategory.Item || !item.def.EverHaulable)
            {
                SendReply(cmd, false, RimText.Get("该物品已不存在或不在视野内。"));
                return;
            }
            Pawn? bestCarrier = null;
            int bestCount = 0;
            foreach (var p in pawns)
            {
                if (!p.Spawned || p.Dead || p.Downed) continue;
                int can = ComputeInvaderPickupCount(p, item);
                if (can > bestCount && p.CanReach(item, PathEndMode.ClosestTouch, Danger.Deadly))
                {
                    bestCarrier = p;
                    bestCount = can;
                }
            }
            if (bestCarrier == null || bestCount <= 0)
            {
                SendReply(cmd, false, RimText.Get("背包负重已满或无法到达该物品。"));
                return;
            }
            var job = JobMaker.MakeJob(JobDefOf.TakeInventory, item);
            job.count = bestCount;
            job.playerForced = true;
            job.locomotionUrgency = LocomotionUrgency.Sprint;
            if (bestCarrier.jobs?.TryTakeOrderedJob(job, JobTag.DraftedOrder) != true)
            {
                SendReply(cmd, false, RimText.Get("拾取命令未被接受。"));
                return;
            }
            MarkCommanded(new[] { bestCarrier }, cmd.SenderName);
            SendReply(cmd, true, string.Empty);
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
        if (target == null || !target.Spawned || target.Position.Fogged(map) ||
            Combat.WarClientManager.TryGetInvader(target.thingIDNumber, out _))
        {
            SendReply(cmd, false, RimText.Get("目标已离开视野或不可攻击。"));
            return;
        }
        bool wantRanged = cmd.Label.StartsWith("射击 ", StringComparison.Ordinal);
        int ordered = 0;
        foreach (var p in pawns)
        {
            if (!Combat.WarClientManager.CanCommandInvader(p) || p.WorkTagIsDisabled(WorkTags.Violent) ||
                (p.RaceProps.Animal && p.RaceProps.packAnimal)) continue;
            bool canRanged = p.equipment?.PrimaryEq?.PrimaryVerb is { IsMeleeAttack: false };
            var job = wantRanged && canRanged
                ? JobMaker.MakeJob(JobDefOf.AttackStatic, target)
                : JobMaker.MakeJob(JobDefOf.AttackMelee, target);
            job.playerForced = true;
            if (job.def == JobDefOf.AttackMelee)
                job.locomotionUrgency = Verse.AI.LocomotionUrgency.Sprint;
            if (p.jobs?.TryTakeOrderedJob(job, Verse.AI.JobTag.DraftedOrder) == true)
                ordered++;
        }
        SendReply(cmd, ordered > 0, ordered > 0 ? string.Empty : RimText.Get("没有可发起攻击的小人。"));
    }

    private static List<RemoteGizmoDescriptor> BuildInvaderGizmos(Pawn pawn)
    {
        Combat.WarClientManager.TryGetInvader(pawn.thingIDNumber, out var inv);
        bool isDrafted = inv?.Drafted ?? true;
        bool fireAtWill = inv?.FireAtWill ?? true;
        bool isPackAnimal = pawn.RaceProps.Animal && pawn.RaceProps.packAnimal;
        bool canFight = !pawn.WorkTagIsDisabled(WorkTags.Violent) && !isPackAnimal;

        var list = new List<RemoteGizmoDescriptor>
        {
            new()
            {
                GizmoKey = RemoteGizmoDescriptor.DraftKey,
                Label = isDrafted ? RimText.Get("取消征召") : RimText.Get("征召"),
                Description = pawn.RaceProps.Animal
                    ? RimText.Get("开启时原地待命并听候指令；关闭时由动物自行警戒或作战。")
                    : RimText.Get("开启时原地待命并听候精确走位与攻击指令；关闭时自动索敌作战。"),
                IconPath = RemoteGizmoIcons.Identify(TexCommand.Draft),
                TargetMode = GizmoTargetMode.Toggle,
                ToggleState = isDrafted,
                HotKeyDefName = "Command_ColonistDraft",
                Groupable = true,
                GroupKey = 81729172,
                Order = -30f
            }
        };

        if (canFight)
        {
            list.Add(new RemoteGizmoDescriptor
            {
                GizmoKey = RemoteGizmoDescriptor.FireAtWillKey,
                Label = RimText.Get("自由开火"),
                Description = RimText.Get("征召待命时自动攻击射程内的敌对目标。"),
                IconPath = RemoteGizmoIcons.Identify(TexCommand.FireAtWill),
                TargetMode = GizmoTargetMode.Toggle,
                ToggleState = fireAtWill,
                Groupable = true,
                GroupKey = 81729173,
                Order = -29f
            });

            var primary = pawn.equipment?.Primary;
            bool hasRanged = pawn.equipment?.PrimaryEq?.PrimaryVerb is { IsMeleeAttack: false };
            string atkIcon = primary?.def?.uiIcon != null
                ? (!string.IsNullOrEmpty(primary.def.uiIconPath) ? primary.def.uiIconPath : RemoteGizmoIcons.Identify(primary.def.uiIcon))
                : RemoteGizmoIcons.Identify(hasRanged ? TexCommand.Attack : TexCommand.AttackMelee);
            string atkLabel = primary != null
                ? primary.LabelCap.ToString()
                : (hasRanged ? RimText.Get("射击目标") : RimText.Get("近战攻击"));

            list.Add(new RemoteGizmoDescriptor
            {
                GizmoKey = "invader:attack",
                Label = atkLabel,
                Description = RimText.Get("命令该出征单位攻击指定的视野内目标。"),
                IconPath = atkIcon,
                TargetMode = GizmoTargetMode.TargetThing,
                HotKeyDefName = "Misc1",
                Order = -25f
            });

            if (hasRanged)
            {
                list.Add(new RemoteGizmoDescriptor
                {
                    GizmoKey = "invader:melee",
                    Label = RimText.Get("近战攻击"),
                    Description = RimText.Get("命令该出征单位冲上去与目标近战肉搏。"),
                    IconPath = RemoteGizmoIcons.Identify(TexCommand.AttackMelee),
                    TargetMode = GizmoTargetMode.TargetThing,
                    HotKeyDefName = "Misc2",
                    Order = -24f
                });
            }
        }

        if (pawn.inventory != null && MassUtility.CanEverCarryAnything(pawn))
        {
            list.Add(new RemoteGizmoDescriptor
            {
                GizmoKey = "invader:pickup",
                Label = RimText.Get("拾取战利品"),
                Description = RimText.Get("命令该角色/驮畜将视野内的地上物品装入背包，撤离时将一并带回本基地。"),
                IconPath = RemoteGizmoIcons.Identify(TexCommand.ForbidOff),
                TargetMode = GizmoTargetMode.TargetThing,
                Order = -22f
            });
        }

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
        if (cmd.Label == RemoteGizmoDescriptor.DraftKey)
        {
            Combat.WarClientManager.SetInvaderDrafted(pawn, cmd.BoolFlag);
            MarkCommanded(new[] { pawn }, cmd.SenderName);
            SendReply(cmd, true, string.Empty);
            return;
        }
        if (cmd.Label == RemoteGizmoDescriptor.FireAtWillKey)
        {
            Combat.WarClientManager.SetInvaderFireAtWill(pawn, cmd.BoolFlag);
            MarkCommanded(new[] { pawn }, cmd.SenderName);
            SendReply(cmd, true, string.Empty);
            return;
        }
        if (cmd.Label == "invader:move")
        {
            OrderGoto(map, new List<Pawn> { pawn }, cmd);
            return;
        }
        if (cmd.Label == "invader:pickup")
        {
            Thing? item = cmd.ClickedThingIds.Count > 0
                ? map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == cmd.ClickedThingIds[0])
                : null;
            if (item == null || !item.Spawned || item.Position.Fogged(map) ||
                item.def.category != ThingCategory.Item || !item.def.EverHaulable)
            {
                SendReply(cmd, false, RimText.Get("请指定视野内可拾取的地上物品。"));
                return;
            }
            int count = ComputeInvaderPickupCount(pawn, item);
            if (count <= 0)
            {
                SendReply(cmd, false, RimText.Get("背包负重已满，无法继续拾取。"));
                return;
            }
            var job = JobMaker.MakeJob(JobDefOf.TakeInventory, item);
            job.count = count;
            job.playerForced = true;
            job.locomotionUrgency = Verse.AI.LocomotionUrgency.Sprint;
            if (pawn.jobs?.TryTakeOrderedJob(job, Verse.AI.JobTag.DraftedOrder) != true)
            {
                SendReply(cmd, false, RimText.Get("拾取命令未被接受。"));
                return;
            }
            MarkCommanded(new[] { pawn }, cmd.SenderName);
            SendReply(cmd, true, string.Empty);
            return;
        }
        if (cmd.Label is "invader:attack" or "invader:melee")
        {
            Thing? target = cmd.ClickedThingIds.Count > 0
                ? (map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == cmd.ClickedThingIds[0])
                   ?? map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == cmd.ClickedThingIds[0]))
                : null;
            if (target == null || !target.Spawned || target.Position.Fogged(map) ||
                Combat.WarClientManager.TryGetInvader(target.thingIDNumber, out _) ||
                pawn.WorkTagIsDisabled(WorkTags.Violent) || (pawn.RaceProps.Animal && pawn.RaceProps.packAnimal))
            {
                SendReply(cmd, false, RimText.Get("请指定视野内的有效敌对目标。"));
                return;
            }
            bool forceMelee = cmd.Label == "invader:melee";
            bool canRanged = !forceMelee && pawn.equipment?.PrimaryEq?.PrimaryVerb is { IsMeleeAttack: false };
            var job = canRanged
                ? JobMaker.MakeJob(JobDefOf.AttackStatic, target)
                : JobMaker.MakeJob(JobDefOf.AttackMelee, target);
            job.playerForced = true;
            if (!canRanged) job.locomotionUrgency = Verse.AI.LocomotionUrgency.Sprint;
            if (pawn.jobs?.TryTakeOrderedJob(job, Verse.AI.JobTag.DraftedOrder) != true)
            {
                SendReply(cmd, false, RimText.Get("攻击命令未被接受。"));
                return;
            }
            MarkCommanded(new[] { pawn }, cmd.SenderName);
            SendReply(cmd, true, string.Empty);
            return;
        }
        if (cmd.Label.StartsWith("ability:", StringComparison.Ordinal))
        {
            string defName = cmd.Label["ability:".Length..];
            var ab = pawn.abilities?.AllAbilitiesForReading?.FirstOrDefault(a => a?.def?.defName == defName);
            if (ab == null)
            {
                SendReply(cmd, false, RimText.Get("技能不存在或不可用。"));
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
                        SendReply(cmd, false, RimText.Get("目标已离开地图。"));
                        return;
                    }
                    target = new LocalTargetInfo(thing);
                }
                else
                {
                    var cell = new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ);
                    if (!cell.InBounds(map))
                    {
                        SendReply(cmd, false, RimText.Get("请重新选择有效目标。"));
                        return;
                    }
                    target = new LocalTargetInfo(cell);
                }
            }
            if (!ab.CanQueueCast || !ab.CanApplyOn(target))
            {
                SendReply(cmd, false, RimText.Get("技能或目标当前不可用。"));
                return;
            }
            ab.QueueCastingJob(target, LocalTargetInfo.Invalid);
            SendReply(cmd, true, string.Empty);
            return;
        }
        SendReply(cmd, false, RimText.Get("不支持的出征指令。"));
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
