using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Client.Replica;
using RimSphere.Compat.Api;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Compat;

// Works with ordinary ThingComp inspection text and instance-bound toggles.
// Never search for a method named by a packet or invoke a client delegate on the host.
internal static class ComponentBridge
{
    private sealed class View
    {
        internal float Next;
        internal string Pending = "";
        internal bool Editing;
        internal Map? Map;
        internal int Id;
        internal string Key = "";
        internal string? Text;
        internal List<RemoteGizmoDescriptor> Buttons = [];
    }

    private static readonly Dictionary<Building, View> Views = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<string, Building> Requests = [];
    private static readonly List<Building> Expired = [];
    private static readonly Dictionary<Type, bool> ExtensionTypes = new();
    private static float nextPoll;
    private static int selectedOffset;
    private static readonly System.Reflection.MethodInfo Inspect = AccessTools.Method(typeof(ThingWithComps), "InspectStringPartsFromComps");

    private static bool Inspectable(Building b) =>
        b.Spawned && !b.Position.Fogged(b.Map) && (b.AllComps.Count > 0 || b.GetType() != typeof(Building));

    private static string ReadFullInspect(Building b)
    {
        string main = b.GetInspectString() ?? "";
        string low = b.GetInspectStringLowPriority() ?? "";
        string combined = string.IsNullOrWhiteSpace(low) ? main
            : string.IsNullOrWhiteSpace(main) ? low
            : main.TrimEnd() + "\n" + low;
        return Short(combined.Trim(), 3000);
    }

    private static bool Extension(ThingComp comp)
    {
        var type = comp.GetType();
        if (!ExtensionTypes.TryGetValue(type, out var extension))
            ExtensionTypes[type] = extension = type.Assembly != typeof(ThingComp).Assembly &&
                type.Assembly != typeof(ComponentBridge).Assembly;
        // Explicit adapters own their input. Do not project a second generic
        // button that could bypass the author's range and gameplay checks.
        return extension && RimSphereMod.Compat.SettingsFor(type) == null;
    }

    private static bool Mirror(Building b) =>
        b.Spawned && ReplicaClientManager.CurrentReplica(b.Map) &&
        (ReplicaClientManager.ShouldIsolatePureCoopReplica || UI.CoopAccess.IsManagingColony(ReplicaClientManager.ActiveSettlementKey));

    private static bool Supported(Building b) => b is not Building_Turret && b.Faction == Faction.OfPlayer &&
        b.AllComps.Any(c => c != null && Extension(c));

    // Both delegates must belong to the exact component. Exclude global commands,
    // developer gizmos, closures over a selection, and custom input overrides.
    private static bool Bound(Building b, Command_Toggle t, out ThingComp owner)
    {
        owner = null!;
        if (t.GetType() != typeof(Command_Toggle) || t.toggleAction?.Target is not ThingComp comp ||
            comp.parent != b || !ReferenceEquals(t.isActive?.Target, comp) || !Extension(comp) ||
            t.isActive.GetInvocationList().Length != 1 || t.toggleAction.GetInvocationList().Length != 1 ||
            !b.AllComps.Contains(comp)) return false;
        owner = comp;
        return true;
    }

    private static bool BoundAction(Building b, Command_Action t, out string key, out bool active)
    {
        key = "";
        active = false;
        if (t.GetType() != typeof(Command_Action) || t.action?.Target is not ThingComp c ||
            !Extension(c) || c.parent != b || t.action.GetInvocationList().Length != 1 ||
            !b.AllComps.Contains(c) || !ComponentFields.MatchSwitch(c, t, out string name, out active)) return false;
        key = $"toggle:field:{b.AllComps.IndexOf(c)}:{c.GetType().FullName}:{name}";
        return true;
    }

    private static string Short(string? value, int length) =>
        string.IsNullOrEmpty(value) ? "" : value.Length <= length ? value : value[..length];

    private static List<(Command Button, RemoteGizmoDescriptor State)> Read(Building b)
    {
        var buttons = new List<(Command Button, RemoteGizmoDescriptor State)>();
        var duplicates = new HashSet<string>();
        // Enumerate the building's final command list. Some workbenches hide
        // component commands while disabled, broken down or short of resources.
        try
        {
            int checkedCount = 0;
            foreach (var gizmo in b.GetGizmos())
            {
                if (++checkedCount > 128) return [];
                if (gizmo is not Command t) continue;
                try
                {
                    string key;
                    bool active;
                    if (t is Command_Toggle toggle && Bound(b, toggle, out var comp))
                    {
                        key = $"toggle:{b.AllComps.IndexOf(comp)}:{comp.GetType().FullName}:{toggle.toggleAction.Method.Name}:{t.groupKey}";
                        active = toggle.isActive();
                    }
                    else if (t is not Command_Action action || !BoundAction(b, action, out key, out active)) continue;
                    if (!t.Visible) continue;
                    if (key.Length > 512 || string.IsNullOrWhiteSpace(t.LabelCap) ||
                        t.LabelCap.StartsWith("DEV", StringComparison.OrdinalIgnoreCase)) continue;
                    if (buttons.Any(entry => entry.State.GizmoKey == key)) { duplicates.Add(key); continue; }
                    if (buttons.Count >= 24) continue;
                    buttons.Add((t, new RemoteGizmoDescriptor
                    {
                        GizmoKey = key, Label = Short(t.LabelCap, 128), Description = Short(t.Desc, 480),
                        Disabled = t.Disabled, DisabledReason = Short(t.disabledReason, 160),
                        IconPath = Short(RemoteGizmoIcons.Identify(t.icon), 384), Order = t.Order,
                        TargetMode = GizmoTargetMode.Toggle, ToggleState = active, Groupable = false
                    }));
                }
                catch (Exception e)
                {
                    Log.WarningOnce($"[RimSphere] 读取 {b.def.defName} 按钮失败：{e.Message}", b.def.GetHashCode());
                    return [];
                }
            }
        }
        catch (Exception e)
        {
            // Do not act on a partial list. There may be another identical option.
            Log.WarningOnce($"[RimSphere] {b.def.defName} 的操作面板暂不可用：{e.Message}", 509570);
            return [];
        }
        buttons.RemoveAll(row => duplicates.Contains(row.State.GizmoKey));
        return buttons;
    }

    // Resolve the target and the requested component operation.
    internal static RemoteReplyPacket Handle(Map map, RemoteCommandPacket cmd)
    {
        var reply = new RemoteReplyPacket { SettlementKey = cmd.SettlementKey, TargetPlayerId = cmd.SenderPlayerId,
            RequestId = cmd.RequestId };
        RemoteReplyPacket Fail(string reason) { reply.Message = reason; return reply; }
        if (cmd.ClickedThingIds.Count != 1 || cmd.PawnIds.Count != 0 || cmd.Kind is not
            (RemoteCommandKind.QueryComponents or RemoteCommandKind.EditComponent)) return Fail(RimText.Get("建筑操作无效。"));
        int id = cmd.ClickedThingIds[0];
        var b = map.listerBuildings.allBuildingsColonist.FirstOrDefault(x => x.thingIDNumber == id);
        if (b == null && cmd.Kind == RemoteCommandKind.QueryComponents)
            b = map.listerBuildings.allBuildingsNonColonist.FirstOrDefault(x => x.thingIDNumber == id);
        if (b == null || !b.Spawned || b.Map != map || b.def.defName != cmd.DefName || b.Position.Fogged(map) ||
            (cmd.Kind == RemoteCommandKind.EditComponent && b.Faction != Faction.OfPlayer))
            return Fail(RimText.Get("建筑已不存在或不属于你的殖民地。"));
        if (cmd.Kind == RemoteCommandKind.EditComponent)
        {
            if (cmd.Label.StartsWith(BuildingSetting.Prefix, StringComparison.Ordinal))
            {
                if (BuildingSettingsBridge.Execute(b, cmd) is { } reason) return Fail(reason);
            }
            else if (cmd.Label == ReplicaDoor.Command)
            {
                if (b is not Building_Door door || !ReplicaDoor.SetOnHost(door, cmd.BoolFlag))
                    return Fail(RimText.Get("这扇门当前无法更改保持敞开设置。"));
            }
            else if (ComponentSliders.Handles(cmd.Label))
            {
                string? reason = ComponentSliders.Execute(b, cmd);
                if (reason != null) return Fail(reason);
            }
            else
            {
                if (!Supported(b)) return Fail(RimText.Get("该建筑不支持此开关。"));
                var button = Read(b).SingleOrDefault(x => x.State.GizmoKey == cmd.Label).Button;
                if (button == null || !button.Visible || button.Disabled) return Fail(RimText.Get("开关状态变化，请重新选择。"));
                if (button is Command_Toggle toggle && Bound(b, toggle, out _))
                {
                    if (toggle.isActive() != cmd.BoolFlag) toggle.toggleAction();
                }
                else if (button is Command_Action action && BoundAction(b, action, out var key, out bool value) && key == cmd.Label)
                {
                    if (value != cmd.BoolFlag) action.action();
                }
                else return Fail(RimText.Get("开关状态变化，请重新选择。"));
            }
            ReplicaHostSampler.RequestPanelRefresh(map);
        }
        if (b.Spawned && b.Map == map)
        {
            if (Inspectable(b))
            {
                try { reply.ComponentText = ReadFullInspect(b); }
                catch (Exception ex) { Log.WarningOnce($"[RimSphere] {b.def.defName} 状态读取失败：{ex.GetBaseException().Message}", 509573); }
            }
            if (Supported(b))
                reply.Gizmos = Read(b).Select(x => x.State).ToList();
        }
        reply.Success = true;
        return reply;
    }

    internal static bool Send(Building b, string key, bool desired, int value)
    {
        if (!Mirror(b) || !RimSphereRuntime.IsConnected || Find.CurrentMap != b.Map ||
            !ReplicaClientManager.TryGetRemoteId(b, out int id)) return false;
        if (!ReplicaClientManager.CurrentPermissions.CanManageTurretsAndComponents())
        {
            Messages.Message(RimText.Get("房主没有开放建筑与模组组件操作权限。"), MessageTypeDefOf.RejectInput, false);
            return false;
        }
        return Submit(b, id, key, desired, value);
    }

    private static bool Submit(Building b, int id, string? key, bool desired, int value)
    {
        if (!Views.TryGetValue(b, out var view)) Views[b] = view = new();
        Requests.Remove(view.Pending);
        string request = "comp-" + Guid.NewGuid().ToString("N")[..12];
        view.Pending = request;
        view.Editing = key != null;
        view.Map = b.Map;
        view.Key = ReplicaClientManager.ActiveSettlementKey;
        view.Id = id;
        view.Next = Time.realtimeSinceStartup + 3f;
        Requests[request] = b;
        if (!RimSphereRuntime.Transport.Send(new RemoteCommandPacket
        {
            RequestId = request, SettlementKey = view.Key, ClickedThingIds = [id], DefName = b.def.defName,
            Kind = key == null ? RemoteCommandKind.QueryComponents : RemoteCommandKind.EditComponent,
            Label = key ?? "", BoolFlag = desired, IntValue = value
        }))
        {
            Requests.Remove(request);
            view.Pending = "";
            if (key != null) Messages.Message(RimText.Get("建筑操作未发出，请检查连接。"), MessageTypeDefOf.RejectInput, false);
            return false;
        }
        return true;
    }

    internal static void Tick()
    {
        if (!ReplicaClientManager.ShouldIsolatePureCoopReplica || Find.Selector == null) return;
        float now = Time.realtimeSinceStartup;
        if (now < nextPoll) return;
        nextPoll = now + .125f;
        Expired.Clear();
        foreach (var (b, view) in Views)
        {
            if (!Mirror(b) || b.Map != Find.CurrentMap || view.Key != ReplicaClientManager.ActiveSettlementKey ||
                (!Find.Selector.IsSelected(b) && (view.Pending == "" || now >= view.Next)))
                Expired.Add(b);
        }
        foreach (var b in Expired) if (Views.Remove(b, out var removed)) Requests.Remove(removed.Pending);
        int sent = 0;
        var selected = Find.Selector.SelectedObjectsListForReading;
        for (int i = 0, count = Math.Min(128, selected.Count); i < count; ++i)
        {
            if (selectedOffset >= selected.Count) selectedOffset = 0;
            var obj = selected[selectedOffset++];
            if (obj is not Building b || !Mirror(b) || b.Map != Find.CurrentMap ||
                !ReplicaClientManager.TryGetRemoteId(b, out int id) || !Inspectable(b)) continue;
            if (Views.TryGetValue(b, out var view) && now < view.Next) continue;
            Submit(b, id, null, false, 0);
            if (++sent >= 2) break;
        }
    }

    internal static bool Receive(RemoteReplyPacket reply)
    {
        if (!reply.RequestId.StartsWith("comp-", StringComparison.Ordinal)) return false;
        if (!Requests.Remove(reply.RequestId, out var b) || !Views.TryGetValue(b, out var view) ||
            view.Pending != reply.RequestId || view.Key != reply.SettlementKey ||
            view.Key != ReplicaClientManager.ActiveSettlementKey || !Mirror(b) || view.Map != b.Map ||
            !ReplicaClientManager.TryGetRemoteId(b, out int id) || id != view.Id) return true;
        view.Pending = "";
        view.Next = Time.realtimeSinceStartup + (reply.Success ? 0.8f : 3f);
        if (reply.Success)
        {
            // Base-game sliders share this request path but use their own
            // inspection text. Only substitute a queried component report.
            view.Text = Inspectable(b) && reply.ComponentText != null ? Short(reply.ComponentText, 3000) : null;
            view.Buttons = Supported(b) ? reply.Gizmos.Where(g => g.GizmoKey.StartsWith("toggle:", StringComparison.Ordinal) &&
                g.TargetMode == GizmoTargetMode.Toggle).Take(24).ToList() : [];
        }
        else
        {
            view.Text = null;
            view.Buttons.Clear();
            // Background queries must not produce a repeating in-game message.
            if (view.Editing && !string.IsNullOrWhiteSpace(reply.Message))
                Messages.Message(RimText.Received(reply.Message), MessageTypeDefOf.RejectInput, false);
        }
        return true;
    }

    internal static void Clear()
    {
        Views.Clear();
        Requests.Clear();
        Expired.Clear();
        nextPoll = 0;
        selectedOffset = 0;
    }

    [HarmonyPatch(typeof(InspectPaneFiller), nameof(InspectPaneFiller.DrawInspectStringFor))]
    private static class InspectBuildingPatch
    {
        public static bool Prefix(ISelectable __0, Rect __1)
        {
            if (__0 is not Building b || !Mirror(b) || b.Map != Find.CurrentMap || b.Position.Fogged(b.Map) ||
                !Views.TryGetValue(b, out var view) || view.Text == null) return true;
            InspectPaneFiller.DrawInspectString(view.Text, __1);
            return false;
        }
    }

    [HarmonyPatch(typeof(ThingWithComps), nameof(ThingWithComps.GetGizmos))]
    private static class ButtonPatch
    {
        public static void Postfix(ThingWithComps __instance, ref IEnumerable<Gizmo> __result)
        {
            if (__instance is Building b && Mirror(b) && Supported(b)) __result = Project(b, __result);
        }

        private static IEnumerable<Gizmo> Project(Building b, IEnumerable<Gizmo> buttons)
        {
            foreach (var g in buttons)
            {
                if (g is Command_Toggle t && Bound(b, t, out _)) continue;
                if (g is Command_Action a && BoundAction(b, a, out _, out _)) continue;
                yield return g;
            }
            if (!Views.TryGetValue(b, out var view)) yield break;
            foreach (var row in view.Buttons)
            {
                var remote = new Command_Toggle
                {
                    defaultLabel = row.Label, defaultDesc = row.Description, Order = row.Order,
                    icon = RemoteGizmoIcons.Resolve(row), groupable = false,
                    isActive = () => row.ToggleState,
                    toggleAction = () =>
                    {
                        if (Views.GetValueOrDefault(b) == view && view.Buttons.Contains(row) && Find.Selector.IsSelected(b))
                            Send(b, row.GizmoKey, !row.ToggleState, 0);
                    }
                };
                if (row.Disabled) remote.Disable(row.DisabledReason);
                yield return remote;
            }
        }
    }
}
