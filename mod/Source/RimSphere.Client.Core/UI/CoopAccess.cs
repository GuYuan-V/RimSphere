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

    internal static bool Request(CoopJoinRequestPacket request)
    {
        if (IsBlocked(request.RequesterPlayerId))
        {
            RimSphereRuntime.Transport.Send(new CoopJoinDecisionPacket
            {
                TargetSettlementKey = request.TargetSettlementKey,
                RequesterPlayerId = request.RequesterPlayerId,
                Approved = false,
                GrantedPermissions = Rights.None,
                Reason = "房主已将你加入共管黑名单。"
            });
            RimSphereLog.Info("COOP", $"已静默拒绝黑名单玩家「{request.RequesterName}」({request.RequesterPlayerId}) 的共管申请");
            return false;
        }
        if (Find.WindowStack?.Windows.OfType<Editor>().Any(e =>
                e.IsPendingRequestFor(request.TargetSettlementKey, request.RequesterPlayerId)) == true)
            return false;
        Find.WindowStack?.Add(new Editor(request.TargetSettlementKey, request.RequesterPlayerId,
            request.RequesterName, Rights.DefaultCoopMember, true));
        return true;
    }

    internal static int BlockedCount => RimSphereMod.Settings?.BlockedCoopPlayers?.Count ?? 0;

    internal static bool IsBlocked(string playerId)
    {
        if (string.IsNullOrWhiteSpace(playerId)) return false;
        var list = RimSphereMod.Settings?.BlockedCoopPlayers;
        if (list == null || list.Count == 0) return false;
        string prefix = playerId + "\t";
        return list.Any(entry =>
            string.Equals(entry, playerId, StringComparison.OrdinalIgnoreCase) ||
            entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    internal static List<(string PlayerId, string DisplayName)> GetBlockedPlayers()
    {
        var result = new List<(string PlayerId, string DisplayName)>();
        var list = RimSphereMod.Settings?.BlockedCoopPlayers;
        if (list == null) return result;
        foreach (string entry in list)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            int tab = entry.IndexOf('\t');
            if (tab < 0) result.Add((entry, entry));
            else result.Add((entry[..tab], string.IsNullOrWhiteSpace(entry[(tab + 1)..]) ? entry[..tab] : entry[(tab + 1)..]));
        }
        return result;
    }

    internal static void BlockPlayer(string playerId, string displayName)
    {
        if (string.IsNullOrWhiteSpace(playerId) || RimSphereMod.Settings == null) return;
        var list = RimSphereMod.Settings.BlockedCoopPlayers ??= new List<string>();
        string prefix = playerId + "\t";
        list.RemoveAll(entry =>
            string.Equals(entry, playerId, StringComparison.OrdinalIgnoreCase) ||
            entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        string safeName = (displayName ?? playerId).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (safeName.Length == 0) safeName = playerId;
        list.Add($"{playerId}\t{safeName}");
        RimSphereMod.Settings.Write();
    }

    internal static void UnblockPlayer(string playerId)
    {
        if (string.IsNullOrWhiteSpace(playerId) || RimSphereMod.Settings?.BlockedCoopPlayers == null) return;
        string prefix = playerId + "\t";
        int removed = RimSphereMod.Settings.BlockedCoopPlayers.RemoveAll(entry =>
            string.Equals(entry, playerId, StringComparison.OrdinalIgnoreCase) ||
            entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) RimSphereMod.Settings.Write();
    }

    internal static void OpenBlocklist()
    {
        if (Find.WindowStack?.WindowOfType<BlocklistDialog>() != null) return;
        Find.WindowStack?.Add(new BlocklistDialog());
    }

    internal static bool CanRequestGravshipLaunch(string playerId, string settlementKey) =>
        !string.IsNullOrWhiteSpace(playerId) &&
        Members.TryGetValue(playerId, out var grant) &&
        string.Equals(grant.SettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase) &&
        grant.Permissions.HasFlag(Rights.RequestGravshipLaunch);

    internal static bool RevokeGravshipLaunchPermission(string playerId, string settlementKey)
    {
        if (string.IsNullOrWhiteSpace(playerId) ||
            !Members.TryGetValue(playerId, out var grant) ||
            !string.Equals(grant.SettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase) ||
            !grant.Permissions.HasFlag(Rights.RequestGravshipLaunch))
            return false;
        var next = grant.Permissions & ~Rights.RequestGravshipLaunch;
        return RimSphereRuntime.Transport.Send(new PermissionUpdatePacket
        {
            SettlementKey = settlementKey,
            TargetPlayerId = playerId,
            Permissions = next
        });
    }

    internal static void Clear()
    {
        _session++;
        Members.Clear();
        World.GravshipCoopGuard.Clear();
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
        if (flags.HasFlag(Rights.RequestGravshipLaunch)) labels.Add("飞船/穿梭机进攻");
        if (flags.HasFlag(Rights.DeveloperTools)) labels.Add("开发者");
        return labels.Count == 0 ? "仅观看" : string.Join("、", labels);
    }

    internal static void DrawPlayer(Rect row, PlayerInfoDto player, Action<PlayerInfoDto>? onWhisper = null, bool isWhisperTarget = false)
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
        }
        else if (player.Role is PlayerRole.Admin or PlayerRole.SuperAdmin) label += " [管理]";
        else if (player.Mode == PlayMode.PureCoop) label += " [共管]";

        int ping = self ? RimSphereRuntime.Transport.PingMs : player.PingMs;
        string tip = $"{label}\n延迟：{ping} ms";

        float right = row.xMax;
        if (!self && onWhisper != null && player.Online)
        {
            const float btnW = 46f;
            Rect wRect = new Rect(right - btnW, row.y + 1f, btnW, Math.Max(20f, row.height - 2f));
            GUI.color = isWhisperTarget ? new Color(0.75f, 0.92f, 1f) : Color.white;
            if (Widgets.ButtonText(wRect, isWhisperTarget ? "选中" : "私聊"))
                onWhisper(player);
            GUI.color = Color.white;
            right -= btnW + 4f;
        }
        if (!self && Members.TryGetValue(player.PlayerId, out var memberGrant) &&
            memberGrant.SettlementKey == Current.Game?.GetComponent<RimSphereGameComponent>()?.SettlementKey &&
            memberGrant.SettlementKey == player.ActiveColonyKey)
        {
            const float permW = 46f;
            if (Widgets.ButtonText(new Rect(right - permW, row.y + 1f, permW, Math.Max(20f, row.height - 2f)), "权限"))
                Find.WindowStack.Add(new Editor(memberGrant.SettlementKey, player.PlayerId, player.DisplayName,
                    memberGrant.Permissions, false));
            right -= permW + 4f;
        }
        if (player.Online || self)
        {
            const float pingW = 44f;
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleRight;
            GUI.color = ping < 80 ? new Color(0.55f, 0.96f, 0.62f)
                : ping < 180 ? new Color(1f, 0.84f, 0.42f)
                : new Color(1f, 0.48f, 0.45f);
            Widgets.Label(new Rect(right - pingW, row.y, pingW, row.height), $"{ping}ms");
            Text.Anchor = TextAnchor.UpperLeft;
            Text.Font = GameFont.Small;
            GUI.color = Color.white;
            right -= pingW + 4f;
        }

        Rect textRect = new Rect(row.x, row.y, Math.Max(30f, right - row.x), row.height);
        Text.Anchor = TextAnchor.MiddleLeft;
        GUI.color = isWhisperTarget ? new Color(0.80f, 0.95f, 1f) : Color.white;
        Widgets.Label(textRect, label.Truncate(textRect.width));
        Text.Anchor = TextAnchor.UpperLeft;
        GUI.color = Color.white;
        TooltipHandler.TipRegion(textRect, tip);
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
        bool serverLocked = RimSphereRuntime.Welcomed &&
            RimSphereRuntime.ServerBlockDevMode &&
            RimSphereRuntime.LocalRole < PlayerRole.Admin;
        bool guest = ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            RimSphereRuntime.Welcomed && (RimSphereRuntime.ActiveMode == PlayMode.PureCoop ||
                _guestKey.Length > 0 || ReplicaClientManager.HasActiveReplica);
        bool restrict = serverLocked || (guest && (_guestKey.Length == 0 ||
            (ReplicaClientManager.ActiveSettlementKey.Length != 0 && ReplicaClientManager.ActiveSettlementKey != _guestKey) ||
            !ReplicaClientManager.CurrentPermissions.HasFlag(Rights.DeveloperTools)));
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
        public override Vector2 InitialSize => new(540f, 476f);

        internal bool IsPendingRequestFor(string targetKey, string requesterId) =>
            joining && _opened == _session &&
            string.Equals(key, targetKey, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(id, requesterId, StringComparison.OrdinalIgnoreCase);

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
            Toggle(list, Rights.RequestGravshipLaunch, "允许申请发射逆重飞船及驾驶穿梭机进攻/访问据点与任务点");
            if (joining)
                list.Label("开发者工具和飞船/穿梭机进攻权限默认关闭。加入后可在玩家名字旁点「权限」单独开放。");
            else
            {
                Toggle(list, Rights.DeveloperTools, "允许本次共管使用本机开发者工具");
                list.Label("开发者工具只影响对方的本地画面，不能用来修改房主存档。");
            }
            list.End();
            bool waiting = _waitingUntil > Time.realtimeSinceStartup;
            if (joining)
            {
                if (Widgets.ButtonText(new Rect(0, rect.yMax - 36f, 104f, 36f), "拒绝"))
                {
                    Close();
                    return;
                }
                GUI.color = new Color(1f, 0.72f, 0.72f);
                if (Widgets.ButtonText(new Rect(112f, rect.yMax - 36f, 146f, 36f), "拒绝并拉黑"))
                {
                    GUI.color = Color.white;
                    BlockPlayer(id, player);
                    _answered = Decide(false, "房主已将你加入共管黑名单。");
                    Messages.Message($"已将「{player}」加入共管黑名单，其后续申请将被自动屏蔽。", MessageTypeDefOf.NeutralEvent, false);
                    Close();
                    return;
                }
                GUI.color = Color.white;
                if (Widgets.ButtonText(new Rect(rect.xMax - 136f, rect.yMax - 36f, 136f, 36f),
                    waiting ? "等待确认…" : "同意加入") && !waiting)
                {
                    _answered = Decide(true);
                    if (_answered) Close();
                }
            }
            else
            {
                if (Widgets.ButtonText(new Rect(0, rect.yMax - 36f, 84f, 36f), "取消"))
                {
                    Close();
                    return;
                }
                GUI.color = new Color(1f, 0.85f, 0.62f);
                if (Widgets.ButtonText(new Rect(92f, rect.yMax - 36f, 104f, 36f), "移出共管"))
                {
                    GUI.color = Color.white;
                    RimSphereRuntime.Transport.Send(new PermissionUpdatePacket
                    {
                        SettlementKey = key, TargetPlayerId = id, RevokeMembership = true
                    });
                    Members.Remove(id);
                    Messages.Message($"已将「{player}」移出共管。", MessageTypeDefOf.NeutralEvent, false);
                    Close();
                    return;
                }
                GUI.color = new Color(1f, 0.72f, 0.72f);
                if (Widgets.ButtonText(new Rect(204f, rect.yMax - 36f, 118f, 36f), "移出并拉黑"))
                {
                    GUI.color = Color.white;
                    BlockPlayer(id, player);
                    RimSphereRuntime.Transport.Send(new PermissionUpdatePacket
                    {
                        SettlementKey = key, TargetPlayerId = id, RevokeMembership = true
                    });
                    Members.Remove(id);
                    Messages.Message($"已将「{player}」移出共管并加入黑名单。", MessageTypeDefOf.NeutralEvent, false);
                    Close();
                    return;
                }
                GUI.color = Color.white;
                if (Widgets.ButtonText(new Rect(rect.xMax - 124f, rect.yMax - 36f, 124f, 36f),
                    waiting ? "等待确认…" : "应用权限") && !waiting)
                {
                    if (RimSphereRuntime.Transport.Send(new PermissionUpdatePacket
                        { SettlementKey = key, TargetPlayerId = id, Permissions = _chosen }))
                        _waitingUntil = Time.realtimeSinceStartup + 4f;
                }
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

        private bool Decide(bool accept, string? rejectReason = null) => RimSphereRuntime.Transport.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = key, RequesterPlayerId = id, Approved = accept,
            GrantedPermissions = accept ? _chosen : Rights.None,
            HostWorld = accept && Current.Game?.World?.info is { } info ? World.SharedWorldSync.Capture(info) : null,
            Reason = accept ? "" : (rejectReason ?? "房主拒绝了共管请求。")
        });

        public override void PostClose()
        {
            if (joining && !_answered && Valid) Decide(false);
            base.PostClose();
        }
    }

    private sealed class BlocklistDialog : Window
    {
        private Vector2 _scroll;
        public override Vector2 InitialSize => new(460f, 380f);

        public BlocklistDialog()
        {
            doCloseX = true;
            absorbInputAroundWindow = true;
        }

        public override void DoWindowContents(Rect rect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0, 0, rect.width, 32f), "共管黑名单");
            Text.Font = GameFont.Small;
            GUI.color = new Color(0.82f, 0.86f, 0.92f);
            Widgets.Label(new Rect(0, 34f, rect.width, 24f), "黑名单内的玩家发起共管申请时会自动静默拒绝，不弹出提示。");
            GUI.color = Color.white;

            var blocked = GetBlockedPlayers();
            Rect body = new(0, 66f, rect.width, rect.height - 110f);
            if (blocked.Count == 0)
            {
                Widgets.Label(body, "当前没有拉黑任何玩家。");
            }
            else
            {
                Rect view = new(0, 0, body.width - 18f, Math.Max(body.height, blocked.Count * 32f));
                Widgets.BeginScrollView(body, ref _scroll, view);
                for (int i = 0; i < blocked.Count; i++)
                {
                    var (pid, name) = blocked[i];
                    Rect row = new(0, i * 32f, view.width, 28f);
                    string label = string.Equals(name, pid, StringComparison.OrdinalIgnoreCase)
                        ? pid
                        : $"{name}（{pid}）";
                    Rect textRect = new(row.x, row.y, row.width - 92f, row.height);
                    Text.Anchor = TextAnchor.MiddleLeft;
                    Widgets.Label(textRect, label.Truncate(textRect.width));
                    Text.Anchor = TextAnchor.UpperLeft;
                    TooltipHandler.TipRegion(textRect, label);
                    if (Widgets.ButtonText(new Rect(row.xMax - 86f, row.y, 86f, 26f), "解除拉黑"))
                    {
                        UnblockPlayer(pid);
                        Messages.Message($"已将「{name}」移出共管黑名单。", MessageTypeDefOf.NeutralEvent, false);
                        break;
                    }
                }
                Widgets.EndScrollView();
            }

            if (Widgets.ButtonText(new Rect(rect.xMax - 100f, rect.yMax - 34f, 100f, 34f), "关闭"))
                Close();
        }
    }
}
