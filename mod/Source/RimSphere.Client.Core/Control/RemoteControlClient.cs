using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Control;

/// <summary>
/// Client-side remote input translator &amp; generic Mod Gizmo projector for the frozen Live Replica map.
/// </summary>
public static partial class RemoteControlClient
{
    private static readonly System.Reflection.FieldInfo? PlacingRotField =
        AccessTools.Field(typeof(Designator_Place), "placingRot");

    private sealed record PendingMenuQuery(List<int> PawnIds, float ClickX, float ClickZ, Map Map, string Key);
    private static FloatMenu? _remoteMenu;

    private static void CloseRemoteMenu()
    {
        var menu = _remoteMenu;
        _remoteMenu = null;
        if (menu != null && Current.Game != null && Find.WindowStack?.IsOpen(menu) == true) menu.Close(false);
    }

    private static bool StillSelected(PendingMenuQuery query) =>
        RimSphereRuntime.IsConnected && ReplicaClientManager.CurrentReplica(query.Map) && query.Map == Find.CurrentMap &&
        query.Key == ReplicaClientManager.ActiveSettlementKey && query.PawnIds.All(id =>
            ReplicaClientManager.TryResolveRemoteThing(id, out var pawn) && pawn.Spawned && Find.Selector.IsSelected(pawn));

    private static readonly Dictionary<string, PendingMenuQuery> PendingMenus = new();
    private static readonly Dictionary<string, int> PendingGizmoQueries = new();
    private sealed class PawnCommands
    {
        public List<RemoteGizmoDescriptor> Gizmos = new();
        public string PendingId = string.Empty;
        public float RefreshAt;
        public byte Status;
    }

    private static readonly Dictionary<int, PawnCommands> GizmoCache = new();

    public static void ClearSelectionCache()
    {
        CloseRemoteMenu();
        PendingMenus.Clear();
        PendingGizmoQueries.Clear();
        GizmoCache.Clear();
    }

    private static void RequestGizmosForPuppet(int remotePawnId, PawnCommands cache)
    {
        if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.HasActiveReplica) return;
        float now = Time.realtimeSinceStartup;
        if (now < cache.RefreshAt) return;

        // Never flood a slow host on OnGUI, or let an older reply overwrite a newer click.
        cache.RefreshAt = now + 2.5f;
        PendingGizmoQueries.Remove(cache.PendingId);

        string reqId = Guid.NewGuid().ToString("N")[..10];
        cache.PendingId = reqId;
        PendingGizmoQueries[reqId] = remotePawnId;
        RimSphereRuntime.Transport.Send(new RemoteCommandPacket
        {
            RequestId = reqId,
            SettlementKey = ReplicaClientManager.ActiveSettlementKey,
            Kind = RemoteCommandKind.QueryGizmos,
            PawnIds = new List<int> { remotePawnId }
        });
    }

    // Only project what the host actually offers. In particular, draft and fire-at-will
    // are ordinary host toggles, not additional hard-coded replica buttons.
    public static IEnumerable<Gizmo> BuildGizmosForReplicaPuppet(Pawn localPawn, ReplicaClientManager.PuppetVisualState state)
    {
        if (!localPawn.Spawned || !RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(localPawn.Map)) yield break;
        if (!GizmoCache.TryGetValue(state.RemoteThingId, out var entry))
            GizmoCache[state.RemoteThingId] = entry = new PawnCommands();
        byte status = (byte)(state.Flags & 7); // Draft, downed, dead.
        if (entry.Status != status)
        {
            entry.Status = status;
            entry.RefreshAt = 0f;
        }
        if ((status & 6) != 0) yield break;
        RequestGizmosForPuppet(state.RemoteThingId, entry);
        foreach (var desc in entry.Gizmos)
        {
            if (desc.GizmoKey == RemoteGizmoDescriptor.FireAtWillKey && (status & 1) == 0) continue;
            yield return BuildProjectedGizmo(state, desc);
        }
        if (ModsConfig.BiotechActive && localPawn.mechanitor != null && MechanitorUtility.IsMechanitor(localPawn))
        {
            foreach (var g in localPawn.mechanitor.GetGizmos())
                if (g is MechanitorBandwidthGizmo or MechanitorControlGroupGizmo)
                    yield return g;
        }
    }

    private sealed class ProjectedAction(RemoteGizmoDescriptor descriptor) : Command_Action
    {
        private readonly bool _ability = descriptor.GizmoKey.StartsWith("ability:", StringComparison.Ordinal);
        public override Texture2D BGTexture => _ability ? Command_Ability.BGTex : base.BGTexture;
        public override Texture2D BGTextureShrunk => _ability ? Command_Ability.BGTexShrunk : base.BGTextureShrunk;
        public override string TopRightLabel => descriptor.CooldownRemainingPct > 0.01f
            ? $"{descriptor.CooldownRemainingPct:P0}" : descriptor.TopRightLabel;
    }

    // Rebuild the visible command from the host's description.
    private static Gizmo BuildProjectedGizmo(ReplicaClientManager.PuppetVisualState state, RemoteGizmoDescriptor desc)
    {
        int pawnId = state.RemoteThingId;
        bool draft = desc.GizmoKey == RemoteGizmoDescriptor.DraftKey;
        bool toggleState = desc.GizmoKey switch
        {
            RemoteGizmoDescriptor.DraftKey => (state.Flags & 0x01) != 0,
            RemoteGizmoDescriptor.FireAtWillKey => (state.Flags & 0x20) != 0,
            _ => desc.ToggleState
        };
        string settlementKey = ReplicaClientManager.ActiveSettlementKey;

        void Trigger(float x = 0, float z = 0, int targetId = 0, int choice = 0, string choiceLabel = "")
        {
            if (!RimSphereRuntime.IsConnected || settlementKey != ReplicaClientManager.ActiveSettlementKey ||
                !state.LocalPawn.Spawned || Find.CurrentMap != state.LocalPawn.Map || !ReplicaClientManager.CurrentReplica(state.LocalPawn.Map) ||
                (choice != 0 && !Find.Selector.IsSelected(state.LocalPawn)) ||
                !ReplicaClientManager.TryGetPuppetState(state.LocalPawn, out var active) || !ReferenceEquals(active, state))
                return;

            var pkt = new RemoteCommandPacket
            {
                RequestId = Guid.NewGuid().ToString("N")[..10],
                SettlementKey = settlementKey,
                Kind = RemoteCommandKind.TriggerGizmo,
                PawnIds = new List<int> { pawnId },
                Label = desc.GizmoKey,
                IntValue = choice,
                DefName = choiceLabel,
                BoolFlag = !toggleState,
                ClickX = x,
                ClickZ = z
            };
            if (targetId > 0) pkt.ClickedThingIds.Add(targetId);
            RimSphereRuntime.Transport.Send(pkt);
            // Keep the previous controls visible until the host's post-action query returns.
            if (GizmoCache.TryGetValue(pawnId, out var cached))
            {
                cached.RefreshAt = 0f;
                PendingGizmoQueries.Remove(cached.PendingId);
            }
        }

        void ExecuteAction()
        {
            if (desc.Choices.Count != 0)
            {
                CloseRemoteMenu();
                PendingMenus.Clear();
                var menu = desc.Choices.Select((item, index) => new FloatMenuOption(item.Label,
                    item.Disabled ? null : () => Trigger(choice: index + 1, choiceLabel: item.Label))).ToList();
                _remoteMenu = new FloatMenu(menu, desc.Label);
                Find.WindowStack.Add(_remoteMenu);
                return;
            }
            if (desc.TargetMode == GizmoTargetMode.Immediate)
            {
                Trigger();
                return;
            }
            var parameters = desc.GizmoKey.StartsWith("ability:", StringComparison.Ordinal)
                ? DefDatabase<AbilityDef>.GetNamedSilentFail(desc.GizmoKey["ability:".Length..])?.verbProperties?.targetParams
                : null;
            bool vef = desc.GizmoKey.StartsWith("vef:", StringComparison.Ordinal);
            parameters ??= new TargetingParameters
            {
                canTargetLocations = desc.TargetMode == GizmoTargetMode.TargetCell,
                canTargetPawns = !vef || desc.TargetMode == GizmoTargetMode.TargetPawn,
                canTargetBuildings = vef ? desc.TargetMode == GizmoTargetMode.TargetThing : desc.TargetMode != GizmoTargetMode.TargetPawn,
                canTargetItems = vef ? desc.TargetMode == GizmoTargetMode.TargetThing : desc.TargetMode != GizmoTargetMode.TargetPawn
            };
            Find.Targeter.BeginTargeting(parameters, target =>
            {
                if (!target.IsValid || Find.CurrentMap != state.LocalPawn.Map) return;
                int targetId = 0;
                if (target.HasThing && !ReplicaClientManager.TryGetRemoteId(target.Thing, out targetId))
                {
                    Messages.Message(RimText.Get("所选目标尚未同步，请重新选择。"), MessageTypeDefOf.RejectInput, false);
                    return;
                }
                Trigger(target.Cell.x + 0.5f, target.Cell.z + 0.5f, targetId);
            });
        }

        if (Compat.SmartCombatTray.Matches(desc.GizmoKey))
            return new Compat.SmartCombatTray(state.LocalPawn, desc, index => Trigger(choice: index + 1, choiceLabel: desc.Choices[index].Label));

        Command result = Compat.WeaponCommands.IsAttackKey(desc.GizmoKey)
            ? new ProjectedAttack(state.LocalPawn, desc, (x, z, id) => Trigger(x, z, id))
            : desc.TargetMode == GizmoTargetMode.Toggle
            ? new Command_Toggle { isActive = () => toggleState, toggleAction = () => Trigger() }
            : new ProjectedAction(desc) { action = ExecuteAction };

        result.defaultLabel = draft ? (toggleState ? "CommandUndraftLabel" : "CommandDraftLabel").Translate().ToString()
            : desc.GizmoKey == RemoteGizmoDescriptor.FireAtWillKey ? "CommandFireAtWillLabel".Translate().ToString() : desc.Label;
        result.defaultDesc = desc.Description;
        result.icon = RemoteGizmoIcons.Resolve(desc);
        result.Order = desc.Order;
        result.shrinkable = desc.Shrinkable;
        result.iconDrawScale = desc.IconScale;
        result.iconAngle = desc.IconAngle;
        uint color = desc.IconColor;
        result.defaultIconColor = new Color32((byte)(color >> 24), (byte)(color >> 16), (byte)(color >> 8), (byte)color);
        if (!string.IsNullOrEmpty(desc.HotKeyDefName))
            result.hotKey = DefDatabase<KeyBindingDef>.GetNamedSilentFail(desc.HotKeyDefName);
        result.groupable = desc.Groupable;
        result.groupKey = desc.GroupKey;
        result.groupKeyIgnoreContent = desc.GroupKeyIgnoreContent;
        if (desc.Disabled) result.Disable(desc.DisabledReason);
        return result;
    }

    public static void SendFloatMenuQuery(List<Pawn> selectedReplicaPawns, Vector3 clickPos, bool rightClick = false)
    {
        if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(Find.CurrentMap)) return;

        var remoteIds = new List<int>();
        foreach (var p in selectedReplicaPawns)
        {
            if (p.Spawned && p.Map == Find.CurrentMap && ReplicaClientManager.TryGetRemoteId(p, out int rid) &&
                !remoteIds.Contains(rid))
                remoteIds.Add(rid);
        }
        if (remoteIds.Count == 0) return;

        int clickedPawn = 0;
        if (clickPos.ToIntVec3().InBounds(Find.CurrentMap))
        {
            var hits = GenUI.ThingsUnderMouse(clickPos, .8f, TargetingParameters.ForPawns());
            foreach (Thing hit in hits)
                if (hit is Pawn && hit.Spawned && !hit.Position.Fogged(hit.Map) &&
                    ReplicaClientManager.TryGetRemoteId(hit, out clickedPawn)) break;
        }
        string reqId = Guid.NewGuid().ToString("N")[..10];
        CloseRemoteMenu();
        PendingMenus.Clear();
        PendingMenus[reqId] = new PendingMenuQuery(remoteIds, clickPos.x, clickPos.z,
            ReplicaClientManager.ActiveMap!, ReplicaClientManager.ActiveSettlementKey);

        RimSphereRuntime.Transport.Send(new RemoteCommandPacket
        {
            RequestId = reqId,
            SettlementKey = ReplicaClientManager.ActiveSettlementKey,
            Kind = RemoteCommandKind.FloatMenuQuery,
            ClickedThingIds = clickedPawn > 0 ? [clickedPawn] : [],
            IntValue = rightClick ? RemoteGotoInput.RightClick : 0,
            BoolFlag = rightClick && KeyBindingDefOf.QueueOrder.IsDownEvent,
            PawnIds = remoteIds,
            ClickX = clickPos.x,
            ClickZ = clickPos.z
        });
    }

    public static bool TryForwardDesignator(Designator designator, IEnumerable<IntVec3> cells)
    {
        if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.HasActiveReplica) return false;
        if (!ReplicaClientManager.CurrentReplica(Find.CurrentMap)) return ReplicaClientManager.IsReplicaMap(Find.CurrentMap);
        if (WildlifeOrders.Forward(designator, cells)) return true;
        if (ReplicaItemSync.TryForwardDesignator(designator, cells)) return true;
        if (ReplicaZoneSync.TryForwardDesignator(designator, cells)) return true;

        var packed = new List<int>();
        foreach (IntVec3 c in cells)
        {
            packed.Add(RemoteCommandPacket.PackCell(c.x, c.z));
            if (packed.Count >= 512 && designator is Designator_Build) break;
        }
        if (packed.Count == 0) return true;

        if (designator is Designator_Build build && build.PlacingDef != null)
        {
            Rot4 rot = PlacingRotField?.GetValue(build) is Rot4 r ? r : Rot4.North;
            var order = new RemoteCommandPacket
            {
                RequestId = Guid.NewGuid().ToString("N")[..10],
                SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                Kind = DebugSettings.godMode ? RemoteCommandKind.DeveloperBuild : RemoteCommandKind.DesignateBuild,
                DefName = build.PlacingDef.defName,
                StuffDefName = build.StuffDef?.defName ?? string.Empty,
                Rotation = rot.AsByte,
                PackedCells = packed
            };
            if (order.IsDeveloperAction) DeveloperOrders.Send(order);
            else RimSphereRuntime.Transport.Send(order);
            return true;
        }

        string? orderKey = MapDesignatorToOrderKey(designator);
        if (orderKey != null)
        {
            foreach (var chunk in packed.Chunk(512))
            {
                RimSphereRuntime.Transport.Send(new RemoteCommandPacket
                {
                    RequestId = Guid.NewGuid().ToString("N")[..10],
                    SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                    Kind = RemoteCommandKind.DesignateOrder,
                    DefName = orderKey,
                    StuffDefName = ReplicaPlanSync.SelectedColor(designator),
                    PackedCells = chunk.ToList()
                });
            }
            return true;
        }

        Messages.Message(string.Format(RimText.Get("远程镜像暂不支持该工具：{0}"), designator.LabelCap), MessageTypeDefOf.RejectInput, false);
        return true;
    }

    private static string? MapDesignatorToOrderKey(Designator d) => d switch
    {
        Designator_Plan_Add => "PlanAdd",
        Designator_Plan_Remove => "PlanRemove",
        Designator_Cancel => "Cancel",
        Designator_Deconstruct => DesignationDefOf.Deconstruct.defName,
        Designator_Uninstall => DesignationDefOf.Uninstall.defName,
        Designator_MineVein => DesignationDefOf.MineVein.defName,
        Designator_Mine => DesignationDefOf.Mine.defName,
        Designator_PlantsCut => DesignationDefOf.CutPlant.defName,
        Designator_PlantsHarvest => DesignationDefOf.HarvestPlant.defName,
        Designator_PlantsHarvestWood => "HarvestWood",
        Designator_Haul => DesignationDefOf.Haul.defName,
        Designator_Hunt => DesignationDefOf.Hunt.defName,
        Designator_Tame => DesignationDefOf.Tame.defName,
        Designator_SmoothSurface => "SmoothSurface",
        Designator_AreaBuildRoof => "BuildRoof",
        Designator_AreaNoRoof => "NoRoof",
        _ => null
    };

    // Resolve the outstanding interaction on the viewer's map.
    public static void OnRemoteReply(RemoteReplyPacket reply)
    {
        if (World.TravelSync.Reply(reply)) return;
        if (HandleGotoFeedback(reply)) return;
        if (Compat.ComponentBridge.Receive(reply)) return;
        ReplicaZoneSync.OnReply(reply);
        if (PendingGizmoQueries.Remove(reply.RequestId, out int gizmoPawnId))
        {
            if (GizmoCache.TryGetValue(gizmoPawnId, out var entry) && entry.PendingId == reply.RequestId)
            {
                entry.Gizmos = reply.Success ? reply.Gizmos : new();
                entry.PendingId = string.Empty;
                entry.RefreshAt = Time.realtimeSinceStartup + (reply.Success ? 1.25f : 2.5f);
            }
            return;
        }

        if (PendingMenus.Remove(reply.RequestId, out var menuQuery))
        {
            if (reply.SettlementKey != menuQuery.Key || !StillSelected(menuQuery)) return;
            if (!reply.Success || reply.MenuOptions.Count == 0)
            {
                if (!string.IsNullOrEmpty(reply.Message))
                    Messages.Message(RimText.Received(reply.Message), MessageTypeDefOf.RejectInput, false);
                return;
            }

            var nativeOptions = new List<FloatMenuOption>();
            foreach (var opt in reply.MenuOptions)
            {
                string capturedLabel = opt.Label;
                Action? action = opt.Disabled
                    ? null
                    : () =>
                    {
                        if (!StillSelected(menuQuery)) return;
                        RimSphereRuntime.Transport.Send(new RemoteCommandPacket
                        {
                            RequestId = Guid.NewGuid().ToString("N")[..10],
                            SettlementKey = menuQuery.Key,
                            Kind = RemoteCommandKind.FloatMenuInvoke,
                            BoolFlag = KeyBindingDefOf.QueueOrder.IsDownEvent,
                            PawnIds = menuQuery.PawnIds,
                            ClickX = menuQuery.ClickX,
                            ClickZ = menuQuery.ClickZ,
                            ClickedThingIds = opt.TargetId != 0 ? [opt.TargetId] : [],
                            Label = capturedLabel
                        });
                    };

                nativeOptions.Add(RemoteMenuVisuals.Make(opt, action));
            }

            // Native menu mods inspect the exact type and givesColonistOrders.
            // FloatMenuMap would re-query the frozen local world every few frames.
            _remoteMenu = new FloatMenu(nativeOptions, reply.FloatMenuTitle, needSelection: true)
                { givesColonistOrders = true };
            Find.WindowStack.Add(_remoteMenu);
            return;
        }

        if (!string.IsNullOrEmpty(reply.Message))
        {
            Messages.Message(RimText.Received(reply.Message), reply.Success ? MessageTypeDefOf.NeutralEvent : MessageTypeDefOf.RejectInput, false);
        }
    }
}
