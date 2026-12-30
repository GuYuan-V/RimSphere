using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.World;

// This object is selectable but never runs a real caravan, pathfinder or
// arrival action on the replica. In particular it has no local cargo to consume.
public sealed class TravelMarker : WorldObject
{
    internal TravelGroupDto State = null!;
    internal bool HasDestination => State.Destination >= 0 &&
        SharedWorldSync.ValidTile(State.Destination, State.DestinationLayer);
    internal PlanetTile Destination => new(State.Destination, State.DestinationLayer);
    public override string Label => State?.Label ?? base.Label;
    public override Color ExpandingIconColor => new(0.4f, 1f, 0.78f);
    public override Texture2D ExpandingIcon => State?.Kind == TravelKind.Flight ?
        WorldObjectDefOf.TravellingTransporters.ExpandingIconTexture : base.ExpandingIcon;

    public override Vector3 DrawPos
    {
        get
        {
            if (State?.Kind != TravelKind.Flight || !HasDestination || State.DestinationLayer != State.LayerId)
                return base.DrawPos;
            return Tile.Layer.Origin + Vector3.Slerp(Tile.Layer.GetTileCenter(Tile),
                Tile.Layer.GetTileCenter(Destination), State.Progress / 100f);
        }
    }

    public override string GetInspectString()
    {
        string text = State.Inspect;
        if (State.Pawns.Count != 0) text += "\n" + string.Join("、", State.Pawns.Select(p => p.DisplayName));
        if (HasDestination) text += string.Format(RimText.Get("\n目的地  {0}"), State.Destination) +
            (State.Kind == TravelKind.Flight ? $"   {State.Progress}%" : "");
        if (State.LandingCell != -1)
        {
            RemoteCommandPacket.UnpackCell(State.LandingCell, out int x, out int z);
            text += string.Format(RimText.Get("   落点 ({0}, {1})"), x, z);
        }
        return text.Trim();
    }

    public override IEnumerable<Gizmo> GetGizmos()
    {
        if (HasDestination) yield return new Command_Action
        {
            defaultLabel = RimText.Get("查看目的地"), defaultDesc = RimText.Get("定位到房主确认的目的地。"),
            icon = TexCommand.Attack, action = () => TravelSync.JumpDestination(State)
        };
        foreach (var gizmo in TravelSync.Buttons(State)) yield return gizmo;
    }
}

internal static partial class TravelSync
{
    private static readonly Dictionary<(TravelKind, int), TravelMarker> Markers = new();
    private static readonly Dictionary<int, TravelGroupDto> Ground = new();
    private static readonly Dictionary<string, RemoteCommandPacket> Requests = new();

    internal static void CloseView(bool releaseWithShell)
    {
        _received = false;
        _retry = 0;
        TravelPortraits.Clear();
        Requests.Clear();
        Ground.Clear();
        if (!releaseWithShell && Current.Game?.World?.worldObjects != null)
            foreach (var marker in Markers.Values)
                if (marker.Spawned) Find.WorldObjects.Remove(marker);
        Markers.Clear();
    }

    private static void Apply(TravelStatePacket packet)
    {
        TravelPortraits.Apply(packet);
        var old = Markers.Keys.ToHashSet();
        Ground.Clear();
        foreach (var g in packet.Groups)
        {
            if (g.Kind == TravelKind.Boarded) { Ground[g.Id] = g; continue; }
            if (!SharedWorldSync.ValidTile(g.TileId, g.LayerId)) continue;
            var key = (g.Kind, g.Id);
            var tile = new PlanetTile(g.TileId, g.LayerId);
            old.Remove(key);
            if (!Markers.TryGetValue(key, out var marker) || !marker.Spawned)
            {
                marker = (TravelMarker)WorldObjectMaker.MakeWorldObject(RimSphereDefOf.RimSphere_TravelMarker);
                marker.State = g;
                marker.Tile = tile;
                Find.WorldObjects.Add(marker);
                Markers[key] = marker;
            }
            else { marker.State = g; marker.Tile = tile; }
        }
        foreach (var key in old)
        {
            var marker = Markers[key];
            Markers.Remove(key);
            if (!marker.Spawned) continue;
            bool selected = Find.WorldSelector.IsSelected(marker);
            Find.WorldObjects.Remove(marker);
            if (!selected || key.Item1 != TravelKind.Flight) continue;
            // Follow only a selected flight, and only its own passengers.
            var next = Markers.Values.FirstOrDefault(m => m.State.Pawns.Any(p =>
                marker.State.Pawns.Any(a => a.ThingId == p.ThingId)));
            if (next != null) Find.WorldSelector.Select(next, false);
        }
    }

    internal static void Focus(TravelGroupDto g)
    {
        if (g.Kind == TravelKind.Boarded && ReplicaClientManager.TryResolveRemoteThing(g.Id, out var thing) && thing.Spawned)
            CameraJumper.TryJumpAndSelect(thing);
        else if (g.Kind == TravelKind.Boarded && g.ShuttleDef.Length == 0 && SharedWorldSync.ValidTile(g.TileId, g.LayerId))
        {
            var tile = new PlanetTile(g.TileId, g.LayerId);
            CameraJumper.TryJump(tile);
            Find.WorldSelector.SelectedTile = tile;
        }
        else if (Markers.TryGetValue((g.Kind, g.Id), out var marker) && marker.Spawned)
        {
            CameraJumper.TryJumpAndSelect(marker);
            Find.WorldCameraDriver.JumpTo(marker.DrawPos);
        }
    }

    internal static void JumpDestination(TravelGroupDto g)
    {
        if (!SharedWorldSync.ValidTile(g.Destination, g.DestinationLayer)) return;
        var destination = new PlanetTile(g.Destination, g.DestinationLayer);
        if (g.LandingCell != -1 && ReplicaClientManager.ActiveMap is { } home && home.Tile == destination)
        {
            RemoteCommandPacket.UnpackCell(g.LandingCell, out int x, out int z);
            var cell = new IntVec3(x, 0, z);
            if (cell.InBounds(home)) { CameraJumper.TryJump(cell, home); return; }
        }
        CameraJumper.TryJump(destination);
        Find.WorldSelector.SelectedTile = destination;
    }

    private static bool Allowed(TravelGroupDto g)
    {
        if (g.Locked || g.Kind == TravelKind.Flight) return false;
        return g.ShuttleDef.Length != 0
            ? ReplicaClientManager.CurrentPermissions.CanUseShuttle()
            : ReplicaClientManager.CurrentPermissions.CanControlHostPawns();
    }
    private static bool CurrentGroup(TravelGroupDto g) => Allowed(g) && ReplicaClientManager.HasActiveReplica &&
        (g.Kind == TravelKind.Boarded ? Ground.GetValueOrDefault(g.Id)?.Version :
            Markers.GetValueOrDefault((g.Kind, g.Id))?.State.Version) == g.Version;

    internal static IEnumerable<Gizmo> Buttons(TravelGroupDto g)
    {
        if (g.Kind == TravelKind.Flight) yield break;
        Command_Action Button(string label, string desc, Texture2D icon, Action action)
        {
            var command = new Command_Action { defaultLabel = label, defaultDesc = desc, icon = icon, action = action };
            if (!Allowed(g))
                command.Disable(g.Locked
                    ? RimText.Get("有成员已被房主锁定")
                    : g.ShuttleDef.Length != 0 ? RimText.Get("需要房主授予穿梭机操控权限") : RimText.Get("需要房主授予小人控制权限"));
            return command;
        }
        if (g.ShuttleDef.Length != 0)
        {
            if (g.Kind == TravelKind.Boarded)
                yield return Button(RimText.Get("安排登机"), RimText.Get("选择一名殖民者前往这架穿梭机。可依次安排多人。"),
                    DefDatabase<ThingDef>.GetNamedSilentFail(g.ShuttleDef)?.uiIcon ?? TexCommand.Draft,
                    () => ChoosePassenger(g));
            yield return Button("发射", string.Format(RimText.Get("选择世界目的地。燃料 {0} / {1}"), g.Fuel, g.Capacity),
                CompLaunchable.LaunchCommandTex, () => Choose(g));
            if (g.Fuel < g.Capacity)
                yield return Button(RimText.Get("从货舱补充燃料"), RimText.Get("使用货舱中的燃料，至油箱装满或可用燃料耗尽。"),
                    Building_PassengerShuttle.RefuelFromCargoIcon.Texture, () => Send(g, "RefuelFromCargo"));
            if (g.Kind == TravelKind.Boarded)
                yield return Button(RimText.Get("取消装载"), RimText.Get("卸下乘员和货物。"), TexCommand.ClearPrioritizedWork, () => Send(g, "Unload"));
        }
        else if (g.Kind == TravelKind.Caravan)
            yield return Button(RimText.Get("前往"), RimText.Get("在世界地图上选择目的地。"), TexCommand.Attack, () => Choose(g));
        if (g.Kind == TravelKind.Caravan && g.Destination >= 0)
            yield return Button(RimText.Get("停止"), RimText.Get("让远行队停下。"), TexCommand.ClearPrioritizedWork, () => Send(g, "Stop"));
    }

    [HarmonyPatch(typeof(Building_PassengerShuttle), nameof(Thing.GetGizmos))]
    private static class GroundControls
    {
        private static void Postfix(Building_PassengerShuttle __instance, ref IEnumerable<Gizmo> __result)
        {
            if (!ReplicaClientManager.IsReplicaMap(__instance.Map)) return;
            // Never invoke an empty local transporter's loading/launch code.
            __result = ReplicaClientManager.TryGetRemoteId(__instance, out int id) && Ground.TryGetValue(id, out var g)
                ? Buttons(g) : Array.Empty<Gizmo>();
        }
    }

    // A guest can see where a flight is headed even before selecting its marker.
    // Only connect visible endpoints on the same layer. This is a bearing, not a ground path.
    [HarmonyPatch(typeof(WorldInterface), nameof(WorldInterface.WorldInterfaceOnGUI))]
    private static class FlightDestinations
    {
        private static void Postfix()
        {
            if (Markers.Count == 0 || Event.current.type != EventType.Repaint || !WorldPointers.Globe ||
                Find.ScreenshotModeHandler.Active) return;
            var layer = Find.WorldSelector.SelectedLayer;
            foreach (var m in Markers.Values)
            {
                if (!m.Spawned || m.State.Kind != TravelKind.Flight || !m.HasDestination ||
                    m.Destination.Layer != layer ||
                    !WorldPointers.TryProject(layer.Origin + layer.GetTileCenter(m.Destination), out var end)) continue;
                bool selected = Find.WorldSelector.IsSelected(m);
                var color = m.ExpandingIconColor;
                if (m.Tile.Layer == layer && WorldPointers.TryProject(m.DrawPos, out var start) &&
                    (start - end).sqrMagnitude > 144f)
                    Widgets.DrawLine(start, end, color, selected ? 2f : 1f);
                var x = new Vector2(7, 0);
                var y = new Vector2(0, 7);
                Widgets.DrawLine(end - x, end - y, color, 2f);
                Widgets.DrawLine(end - y, end + x, color, 2f);
                Widgets.DrawLine(end + x, end + y, color, 2f);
                Widgets.DrawLine(end + y, end - x, color, 2f);
                if (selected)
                {
                    var rect = new Rect(Mathf.Clamp(end.x + 10f, 0, Verse.UI.screenWidth - 104f),
                        Mathf.Clamp(end.y - 13f, 0, Verse.UI.screenHeight - 26f), 104f, 26f);
                    Widgets.DrawBoxSolid(rect, new Color(0f, 0f, 0f, 0.74f));
                    Widgets.Label(rect, string.Format(RimText.Get("  落点  {0}%"), m.State.Progress));
                }
            }
        }
    }

    [HarmonyPatch(typeof(WorldSelector), nameof(WorldSelector.WorldSelectorOnGUI))]
    private static class Orders
    {
        private static void Prefix(WorldSelector __instance)
        {
            if (Event.current.type != EventType.MouseDown || Event.current.button != 1 ||
                __instance.SingleSelectedObject is not TravelMarker m || Find.WorldTargeter.IsTargeting ||
                m.State.Kind == TravelKind.Flight) return;
            var target = GenWorld.MouseTile();
            if (target.Valid) Destination(m.State, target);
            Event.current.Use();
        }
    }

    private static void Choose(TravelGroupDto g)
    {
        if (!CurrentGroup(g)) return;
        var start = new PlanetTile(g.TileId, g.LayerId);
        CameraJumper.TryJump(start);
        Find.WorldTargeter.BeginTargeting(t =>
        {
            if (!t.Tile.Valid) return false;
            Destination(g, t.Tile);
            return true;
        }, true, originForClosest: start, showCancelButton: true);
    }

    private static void Destination(TravelGroupDto g, PlanetTile target)
    {
        if (!CurrentGroup(g)) { Reject(RimText.Get("当前无权操作，或队伍已经变化。")); return; }
        if (g.ShuttleDef.Length == 0) { Send(g, "Move", target); return; }
        string action = g.Kind == TravelKind.Boarded ? "LaunchFromMap" : "LaunchFromCaravan";
        if (ReplicaClientManager.ActiveMap is not { } map || target != map.Tile)
        {
            var objects = Find.WorldObjects?.ObjectsAt(target)?.ToList();
            if (objects != null && objects.Count > 0)
            {
                bool hasAttackPerm = ReplicaClientManager.CurrentPermissions.CanShuttleAttackOrVisit();
                var settlement = objects.OfType<Settlement>().FirstOrDefault(s => s.Faction != Faction.OfPlayer);
                if (settlement != null)
                {
                    if (!hasAttackPerm)
                    {
                        Reject(RimText.Get("需要房主在「权限」中开启「穿梭机进攻与访问据点/任务点」权限。"));
                        return;
                    }
                    var options = new List<FloatMenuOption>();
                    bool hostile = settlement.Faction == null || settlement.Faction.HostileTo(Faction.OfPlayer);
                    void AttackWithConfirm(string mode)
                    {
                        if (hostile) { Send(g, action, target, arrivalMode: mode); return; }
                        Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                            string.Format(RimText.Get("向中立/友好据点「{0}」发起进攻将导致与对方派系开战。确认发射吗？"), settlement.Label),
                            () => Send(g, action, target, arrivalMode: mode)));
                    }
                    options.Add(new FloatMenuOption(string.Format(RimText.Get("进攻并在边缘降落（{0}）"), settlement.Label), () => AttackWithConfirm("AttackEdge")));
                    options.Add(new FloatMenuOption(string.Format(RimText.Get("进攻并在中心空降（{0}）"), settlement.Label), () => AttackWithConfirm("AttackCenter")));
                    if (settlement.Visitable && settlement.Faction != null && !settlement.Faction.HostileTo(Faction.OfPlayer))
                    {
                        options.Add(new FloatMenuOption(string.Format(RimText.Get("访问据点（{0}）"), settlement.Label), () => Send(g, action, target, arrivalMode: "VisitSettlement")));
                        if (settlement.CanTradeNow && !settlement.Faction.def.permanentEnemy)
                            options.Add(new FloatMenuOption(string.Format(RimText.Get("前往交易（{0}）"), settlement.Label), () => Send(g, action, target, arrivalMode: "TradeSettlement")));
                    }
                    Find.WindowStack.Add(new FloatMenu(options));
                    return;
                }
                var site = objects.OfType<Site>().FirstOrDefault();
                if (site != null)
                {
                    if (!hasAttackPerm)
                    {
                        Reject(RimText.Get("需要房主在「权限」中开启「穿梭机进攻与访问据点/任务点」权限。"));
                        return;
                    }
                    var options = new List<FloatMenuOption>
                    {
                        new(string.Format(RimText.Get("在边缘降落（{0}）"), site.Label), () => Send(g, action, target, arrivalMode: "SiteEdge")),
                        new(string.Format(RimText.Get("在中心空降（{0}）"), site.Label), () => Send(g, action, target, arrivalMode: "SiteCenter"))
                    };
                    Find.WindowStack.Add(new FloatMenu(options));
                    return;
                }
                if (ModsConfig.OdysseyActive)
                {
                    var spaceParent = objects.OfType<MapParent>().FirstOrDefault(mp =>
                        mp.def.validLaunchTarget && mp is not LiveReplicaMapParent);
                    if (spaceParent != null)
                    {
                        if (!hasAttackPerm)
                        {
                            Reject(RimText.Get("需要房主在「权限」中开启「穿梭机进攻与访问据点/任务点」权限。"));
                            return;
                        }
                        if (target.LayerDef == PlanetLayerDefOf.Orbit)
                            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                                string.Format(RimText.Get("确认发射穿梭机前往轨道地点「{0}」吗？请注意真空防护。"), spaceParent.Label),
                                () => Send(g, action, target, arrivalMode: "VisitSpace")));
                        else
                            Send(g, action, target, arrivalMode: "VisitSpace");
                        return;
                    }
                }
            }
            Send(g, action, target);
            return;
        }
        if (g.Kind == TravelKind.Boarded) { Reject(RimText.Get("请另选世界目的地。")); return; }
        var def = DefDatabase<ThingDef>.GetNamedSilentFail(g.ShuttleDef);
        if (def == null) { Reject(RimText.Get("缺少对应的穿梭机定义。")); return; }
        void Pick(Rot4 rot)
        {
            if (!CurrentGroup(g)) return;
            CameraJumper.TryJump(map.Center, map);
            Find.Targeter.BeginTargeting(new TargetingParameters
            {
                canTargetLocations = true, canTargetPawns = false, canTargetBuildings = false,
                validator = t => t.Cell.InBounds(map) && Find.CurrentMap == map &&
                    RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(t.Cell, map, def, rot).Accepted
            }, t => Send(g, action, target, RemoteCommandPacket.PackCell(t.Cell.x, t.Cell.z), (byte)rot.AsInt));
            Messages.Message(RimText.Get("选择穿梭机降落位置"), MessageTypeDefOf.NeutralEvent, false);
        }
        if (!def.rotatable) Pick(def.defaultPlacingRot);
        else Find.WindowStack.Add(new FloatMenu(new List<FloatMenuOption>
        {
            new(RimText.Get("机头朝北"), () => Pick(Rot4.North)), new(RimText.Get("机头朝东"), () => Pick(Rot4.East)),
            new(RimText.Get("机头朝南"), () => Pick(Rot4.South)), new(RimText.Get("机头朝西"), () => Pick(Rot4.West))
        }));
    }

    private static void ChoosePassenger(TravelGroupDto g)
    {
        if (!CurrentGroup(g) || ReplicaClientManager.ActiveMap is not { } map)
        { Reject(RimText.Get("穿梭机或权限已变化，请重新选择。")); return; }
        var options = new List<FloatMenuOption>();
        foreach (var pawn in map.mapPawns.FreeColonistsSpawned)
        {
            if (!ReplicaClientManager.TryGetRemoteId(pawn, out int id) ||
                !ReplicaClientManager.TryGetPuppetState(pawn, out var state)) continue;
            string name = pawn.LabelShortCap;
            if (state.LockedToHost || pawn.Downed)
                options.Add(new FloatMenuOption(name + (state.LockedToHost ? RimText.Get("（房主锁定）") : RimText.Get("（倒地）")), null));
            else
                options.Add(new FloatMenuOption(name, () => Send(g, "Board", passenger: id)));
        }
        if (options.Count == 0) { Reject(RimText.Get("地图上没有可安排登机的殖民者。")); return; }
        Find.WindowStack.Add(new FloatMenu(options));
    }

    private static void Send(TravelGroupDto g, string action, PlanetTile? tile = null, int cell = -1,
        byte rotation = 0, int passenger = -1, string arrivalMode = "")
    {
        if (!CurrentGroup(g)) { Reject(RimText.Get("队伍已变化，请重新选择。")); return; }
        Dispatch(new RemoteCommandPacket
        {
            SettlementKey = ReplicaClientManager.ActiveSettlementKey, Kind = RemoteCommandKind.EditTravel,
            DefName = g.Kind.ToString(), StuffDefName = arrivalMode, Label = action, ClickedThingIds = [g.Id],
            IntValue = tile?.tileId ?? passenger, Rotation = rotation,
            PackedCells = [tile?.Layer.LayerID ?? 0, g.Version, cell, g.TileId, g.LayerId]
        });
    }

    private static void Dispatch(RemoteCommandPacket cmd)
    {
        if (ReplicaClientManager.ActiveSettlementKey != cmd.SettlementKey || !ReplicaClientManager.HasActiveReplica) return;
        cmd.RequestId = Guid.NewGuid().ToString("N");
        if (!RimSphereRuntime.Transport.Send(cmd)) { Reject(RimText.Get("行程指令未送达。")); return; }
        if (Requests.Count >= 64) Requests.Remove(Requests.Keys.First());
        Requests[cmd.RequestId] = cmd;
    }

    private static void Reject(string text) => Messages.Message(text, MessageTypeDefOf.RejectInput, false);

    internal static bool Reply(RemoteReplyPacket reply)
    {
        if (!Requests.Remove(reply.RequestId, out var cmd)) return false;
        if (reply.Success || reply.SettlementKey != ReplicaClientManager.ActiveSettlementKey) return true;
        if (!cmd.BoolFlag && cmd.Label is "LaunchFromMap" or "LaunchFromCaravan" &&
            reply.Message.StartsWith("单程", StringComparison.Ordinal))
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(RimText.Received(reply.Message), () =>
            {
                cmd.BoolFlag = true;
                Dispatch(cmd);
            }));
        else Reject(RimText.Received(reply.Message));
        return true;
    }
}
