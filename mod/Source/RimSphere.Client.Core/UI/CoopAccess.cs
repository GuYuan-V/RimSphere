using HarmonyLib;
using LudeonTK;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Client.UI;

// Only the server's acknowledgements populate the host's list of editable members.
internal static class CoopAccess
{
    private static readonly Dictionary<string, PermissionUpdatePacket> Members = new(StringComparer.OrdinalIgnoreCase);
    private static string _guestKey = "";
    private static int _session;
    private static bool _restricted;
    [ThreadStatic] private static bool _remote;

    internal static void Request(CoopJoinRequestPacket request) =>
        Find.WindowStack.Add(new Editor(request.TargetSettlementKey, request.RequesterPlayerId,
            request.RequesterName, Rights.DefaultCoopMember, true));

    internal static void Clear()
    {
        _session++;
        Members.Clear();
        Left();
    }

    internal static void Left()
    {
        _guestKey = "";
        World.SharedWorldSync.HostWorld = null;
        ReplicaClientManager.CurrentPermissions = Rights.View;
    }

    internal static bool IsManagingColony(string settlementKey) =>
        !string.IsNullOrEmpty(settlementKey) &&
        string.Equals(_guestKey, settlementKey, StringComparison.OrdinalIgnoreCase);

    internal static void Joined(CoopJoinDecisionPacket decision)
    {
        _guestKey = decision.TargetSettlementKey;
        World.SharedWorldSync.HostWorld = decision.HostWorld;
        ReplicaClientManager.CurrentPermissions = decision.GrantedPermissions & ~Rights.DeveloperTools;
        UpdateTools();
    }

    internal static void Confirmed(PermissionUpdatePacket update)
    {
        if (update.TargetPlayerId == RimSphereRuntime.LocalPlayerId)
        {
            if (_guestKey.Length == 0 || update.SettlementKey != _guestKey) return;
            ReplicaClientManager.CurrentPermissions = update.Permissions;
            UpdateTools();
            Messages.Message("房主已更新你的权限 · " + Summary(update.Permissions), MessageTypeDefOf.NeutralEvent, false);
        }
        else if (update.SettlementKey == Current.Game?.GetComponent<RimSphereGameComponent>()?.SettlementKey)
        {
            Members[update.TargetPlayerId] = update;
            Find.WindowStack?.WindowOfType<Editor>()?.Confirm(update);
        }
    }

    internal static void UpdatePlayers(List<PlayerInfoDto> players)
    {
        foreach (var id in Members.Keys.ToArray())
            if (!players.Any(p => p.Online && p.PlayerId == id && p.ActiveColonyKey == Members[id].SettlementKey))
                Members.Remove(id);
        if (_guestKey.Length > 0 && players.Any(p => p.PlayerId == RimSphereRuntime.LocalPlayerId &&
            p.ActiveColonyKey != _guestKey)) Left();
    }

    private static string Summary(Rights flags)
    {
        List<string> labels = new();
        if (flags.HasFlag(Rights.ControlHostPawns)) labels.Add("小人");
        if (flags.HasFlag(Rights.BuildAndPlan)) labels.Add("建造");
        if (flags.HasFlag(Rights.ManageLogistics)) labels.Add("后勤");
        if (flags.HasFlag(Rights.DeveloperTools)) labels.Add("开发者");
        return labels.Count == 0 ? "仅观看" : string.Join("、", labels);
    }

    internal static void DrawPlayer(Rect row, PlayerInfoDto player)
    {
        bool self = player.PlayerId == RimSphereRuntime.LocalPlayerId;
        string label = "• " + player.DisplayName + (self ? " [你]" : "");
        if (self && _guestKey.Length > 0)
            label += " · " + Summary(ReplicaClientManager.CurrentPermissions);
        else if (!self && Members.TryGetValue(player.PlayerId, out var grant) &&
            grant.SettlementKey == Current.Game?.GetComponent<RimSphereGameComponent>()?.SettlementKey &&
            grant.SettlementKey == player.ActiveColonyKey)
        {
            label += " · " + Summary(grant.Permissions);
            if (Widgets.ButtonText(new Rect(row.xMax - 66f, row.y, 66f, 25f), "权限"))
                Find.WindowStack.Add(new Editor(grant.SettlementKey, player.PlayerId, player.DisplayName,
                    grant.Permissions, false));
            row.width -= 70;
        }
        else if (player.Role is PlayerRole.Admin or PlayerRole.SuperAdmin) label += " [管理员]";
        else if (player.Mode == PlayMode.PureCoop) label += " [共管]";
        Widgets.Label(row, label.Truncate(row.width));
        TooltipHandler.TipRegion(row, label);
    }

    // Don't write Prefs.DevMode. Its setter also changes unrelated saved preferences.
    // Only the effective value changes, and only while viewing someone else's colony.
    [HarmonyPatch(typeof(Prefs), nameof(Prefs.DevMode), MethodType.Getter)]
    private static class DevelopmentMode
    {
        private static void Postfix(ref bool __result)
        {
            if (_restricted || _remote) __result = false;
        }
    }

    [HarmonyPatch(typeof(Prefs), nameof(Prefs.DevMode), MethodType.Setter)]
    private static class DevelopmentPreference
    {
        private static bool Prefix() => !_restricted && !_remote;
    }

    internal static void UpdateTools()
    {
        bool guest = ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            RimSphereRuntime.Welcomed && (RimSphereRuntime.ActiveMode == PlayMode.PureCoop ||
                _guestKey.Length > 0 || ReplicaClientManager.HasActiveReplica);
        bool restrict = guest && (_guestKey.Length == 0 ||
            (ReplicaClientManager.ActiveSettlementKey.Length != 0 && ReplicaClientManager.ActiveSettlementKey != _guestKey) ||
            !ReplicaClientManager.CurrentPermissions.HasFlag(Rights.DeveloperTools));
        if (_restricted == restrict) return;
        _restricted = restrict;
        if (!restrict) return;
        DebugSettings.godMode = false;
        DebugTools.curTool = null;
        DebugTools.curMeasureTool = null;
        Find.WindowStack?.TryRemove(typeof(Dialog_Debug));
        Find.WindowStack?.TryRemove(typeof(Dialog_DevPalette));
        Find.WindowStack?.TryRemove(typeof(EditWindow_TweakValues));
        Find.WindowStack?.TryRemove(typeof(EditWindow_DebugInspector));
    }

    // A host may be using god mode. A remote order must still run as an ordinary
    // game action, including when querying a mod's available commands.
    internal readonly struct RemoteScope : IDisposable
    {
        private readonly bool _previous, _god;
        public RemoteScope()
        {
            _previous = _remote;
            _god = DebugSettings.godMode;
            _remote = true;
            DebugSettings.godMode = false;
        }
        public void Dispose()
        {
            DebugSettings.godMode = _god;
            _remote = _previous;
        }
    }

    private sealed class Editor(string key, string id, string player, Rights initial, bool joining) : Window
    {
        private readonly int _opened = _session;
        private Rights _chosen = initial;
        private bool _answered;
        private float _waitingUntil;
        public override void OnAcceptKeyPressed() => Event.current?.Use();
        public override Vector2 InitialSize => new(530f, 422f);

        private bool Valid => _opened == _session && RimSphereRuntime.IsConnected &&
            Current.Game?.GetComponent<RimSphereGameComponent>()?.SettlementKey == key &&
            (joining || Members.TryGetValue(id, out var member) && member.SettlementKey == key);

        public override void DoWindowContents(Rect rect)
        {
            if (!Valid) { Close(); return; }
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0, 0, rect.width, 36f),
                ((joining ? "共管申请 · " : "共管权限 · ") + player).Truncate(rect.width));
            Text.Font = GameFont.Small;
            var list = new Listing_Standard();
            list.Begin(new Rect(0, 44f, rect.width, rect.height - 94f));
            if (list.ButtonText("仅观看")) _chosen = Rights.View;
            if (list.ButtonText("恢复普通共管权限")) _chosen = Rights.DefaultCoopMember;
            list.GapLine();
            Toggle(list, Rights.ControlHostPawns, "操控小人、征召和更换装备");
            Toggle(list, Rights.BuildAndPlan, "建造、规划区域、研究和炮塔");
            Toggle(list, Rights.ManageLogistics, "工作安排、物品、种植、储存和生产清单");
            if (joining)
                list.Label("开发者工具默认关闭。加入后，可在玩家名字旁点「权限」单独开放。");
            else
            {
                Toggle(list, Rights.DeveloperTools, "允许本次共管使用本机开发者工具");
                list.Label("开发者工具只影响对方的本地画面，不能用来修改房主存档。");
            }
            list.End();
            if (Widgets.ButtonText(new Rect(0, rect.yMax - 36f, 116f, 36f), joining ? "拒绝" : "取消"))
            {
                Close();
                return;
            }
            bool waiting = _waitingUntil > Time.realtimeSinceStartup;
            if (Widgets.ButtonText(new Rect(rect.xMax - 140f, rect.yMax - 36f, 140f, 36f),
                waiting ? "等待确认…" : joining ? "同意加入" : "应用权限") && !waiting)
            {
                if (joining)
                {
                    _answered = Decide(true);
                    if (_answered) Close();
                }
                else if (RimSphereRuntime.Transport.Send(new PermissionUpdatePacket
                         { SettlementKey = key, TargetPlayerId = id, Permissions = _chosen }))
                    _waitingUntil = Time.realtimeSinceStartup + 4f;
            }
        }

        public void Confirm(PermissionUpdatePacket update)
        {
            if (joining || update.TargetPlayerId != id || update.SettlementKey != key || _waitingUntil == 0) return;
            if (_chosen.HasFlag(Rights.DeveloperTools) && !update.Permissions.HasFlag(Rights.DeveloperTools))
                Messages.Message("服务器禁止使用开发者工具，其他权限已更新。", MessageTypeDefOf.RejectInput, false);
            Close();
        }

        private void Toggle(Listing_Standard list, Rights flag, string label)
        {
            bool value = _chosen.HasFlag(flag);
            list.CheckboxLabeled(label, ref value);
            _chosen = value ? _chosen | flag : _chosen & ~flag;
            if (flag == Rights.ControlHostPawns)
                _chosen = value ? _chosen | Rights.ControlOwnGuests : _chosen & ~Rights.ControlOwnGuests;
        }

        private bool Decide(bool accept) => RimSphereRuntime.Transport.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = key, RequesterPlayerId = id, Approved = accept,
            GrantedPermissions = accept ? _chosen : Rights.None,
            HostWorld = accept && Current.Game?.World?.info is { } info ? World.SharedWorldSync.Capture(info) : null,
            Reason = accept ? "" : "房主拒绝了共管请求。"
        });

        public override void PostClose()
        {
            if (joining && !_answered && Valid) Decide(false);
            base.PostClose();
        }
    }
}
