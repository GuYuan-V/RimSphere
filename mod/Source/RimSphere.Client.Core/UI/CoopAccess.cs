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
    private static readonly CoopContinuity Visits = new();
    private static string _recoveringOwner = "";
    private static System.WeakReference<Game>? _ownerGame;

    private static bool SendPermissions(PermissionUpdatePacket update)
    {
        if (!RimSphereRuntime.Transport.Send(update)) return false;
        // Do not restore an older, broader grant if the link breaks before acknowledgement.
        Visits.Suspend(update.TargetPlayerId);
        return true;
    }

    internal static void CheckOwner(string playerId)
    {
        if (_recoveringOwner.Length > 0 && _recoveringOwner != playerId) Visits.Clear();
        _recoveringOwner = "";
    }
    private static Rights? _clipboard;
    private static string _guestKey = "";
    private static int _session;
    private static bool _restricted;
    [ThreadStatic] private static bool _remote;
    internal static bool InRemoteScope => _remote;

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
        long now = Environment.TickCount64;
        if (_ownerGame == null || !_ownerGame.TryGetTarget(out var owner) || owner != Current.Game)
            Visits.Clear();
        if (Current.Game != null) _ownerGame = new(Current.Game);
        Visits.Prune(now);
        if (Current.Game?.GetComponent<RimSphereGameComponent>() is { CoopOpen: true } comp &&
            comp.SettlementKey == request.TargetSettlementKey && !Members.ContainsKey(request.RequesterPlayerId) &&
            Visits.Take(request, now) is { } previous && previous != Rights.None)
        {
            RimSphereRuntime.Transport.Send(new CoopJoinDecisionPacket
            {
                RequesterPlayerId = request.RequesterPlayerId, TargetSettlementKey = request.TargetSettlementKey,
                Approved = true, GrantedPermissions = previous,
                HostWorld = World.SharedWorldSync.Capture(Current.Game.World.info)
            });
            RimSphereLog.Info("COOP", "已请求恢复短暂掉线的原共管成员，等待服务器复核。");
            return false;
        }
        Visits.Requested(request, now);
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

    internal static bool TryGetMemberPermissions(string playerId, string settlementKey, out Rights perms)
    {
        perms = Rights.None;
        if (string.IsNullOrWhiteSpace(playerId) ||
            !Members.TryGetValue(playerId, out var grant) ||
            !string.Equals(grant.SettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase))
            return false;
        perms = grant.Permissions;
        return true;
    }

    internal static bool CanRequestGravshipLaunch(string playerId, string settlementKey) =>
        TryGetMemberPermissions(playerId, settlementKey, out var perms) && perms.CanRequestGravshipLaunch();

    internal static bool CanShuttleAttackOrVisit(string playerId, string settlementKey) =>
        TryGetMemberPermissions(playerId, settlementKey, out var perms) && perms.CanShuttleAttackOrVisit();

    internal static bool RevokeGravshipLaunchPermission(string playerId, string settlementKey)
    {
        if (string.IsNullOrWhiteSpace(playerId) ||
            !Members.TryGetValue(playerId, out var grant) ||
            !string.Equals(grant.SettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase) ||
            !grant.Permissions.CanRequestGravshipLaunch())
            return false;
        var next = grant.Permissions & ~Rights.RequestGravshipLaunch;
        return SendPermissions(new PermissionUpdatePacket
        {
            SettlementKey = settlementKey,
            TargetPlayerId = playerId,
            Permissions = next
        });
    }

    internal static void Clear(bool reconnecting = false)
    {
        _session++;
        if (reconnecting)
        {
            if (RimSphereRuntime.LocalPlayerId.Length > 0) _recoveringOwner = RimSphereRuntime.LocalPlayerId;
            foreach (string id in Members.Keys) Visits.Interrupted(id, Environment.TickCount64);
        }
        else
        {
            Visits.Clear();
            _recoveringOwner = "";
            _ownerGame = null;
        }
        Members.Clear();
        World.GravshipCoopGuard.Clear();
        Left();
    }

    internal static void Left()
    {
        _guestKey = "";
        World.SharedWorldSync.HostWorld = null;
        ReplicaClientManager.CurrentPermissions = Rights.View;
        UpdateTools();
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
            Visits.Confirm(update);
            Find.WindowStack?.WindowOfType<Editor>()?.Confirm(update);
        }
    }

    internal static void UpdatePlayers(List<PlayerInfoDto> players)
    {
        Visits.Prune(Environment.TickCount64);
        foreach (var id in Members.Keys.ToArray())
            if (!players.Any(p => p.Online && p.PlayerId == id && p.ActiveColonyKey == Members[id].SettlementKey))
            {
                if (players.Any(p => p.Online && p.PlayerId == id)) Visits.Forget(id);
                else Visits.Interrupted(id, Environment.TickCount64);
                Members.Remove(id);
            }
        if (_guestKey.Length > 0 && players.Any(p => p.PlayerId == RimSphereRuntime.LocalPlayerId &&
            p.ActiveColonyKey != _guestKey)) Left();
    }

    private static string Summary(Rights flags)
    {
        var g = flags.ToGranular();
        List<string> labels = new();
        if (g.HasFlag(Rights.ControlHostPawns)) labels.Add("小人");
        if (g.HasFlag(Rights.BuildAndPlan)) labels.Add("建造");
        if (g.HasFlag(Rights.ManageResearch)) labels.Add("科研");
        if (g.HasFlag(Rights.ManageWorkSchedule) || g.HasFlag(Rights.ManageZonesAndStorage) || g.HasFlag(Rights.ManageBillsAndForbid))
            labels.Add("后勤");
        if (g.HasFlag(Rights.AcceptQuests) || g.HasFlag(Rights.CancelQuests)) labels.Add("任务");
        if (g.HasFlag(Rights.RequestGravshipLaunch)) labels.Add("飞船");
        if (g.HasFlag(Rights.UseShuttle) || g.HasFlag(Rights.ShuttleHostileAttack)) labels.Add("穿梭机");
        if (g.HasFlag(Rights.DeveloperTools)) labels.Add("开发者");
        return labels.Count == 0 ? "仅观看" : string.Join("、", labels);
    }

    private static string DetailedSummary(Rights flags)
    {
        var g = flags.ToGranular();
        List<string> labels = new();
        if (g.HasFlag(Rights.ControlHostPawns)) labels.Add("操控房主小人");
        if (g.HasFlag(Rights.ControlOwnGuests)) labels.Add("操控支援小人");
        if (g.HasFlag(Rights.BuildAndPlan)) labels.Add("建造与指令");
        if (g.HasFlag(Rights.ManageResearch)) labels.Add("研究管理");
        if (g.HasFlag(Rights.ManageTurretsAndComponents)) labels.Add("炮塔与组件");
        if (g.HasFlag(Rights.ManageWorkSchedule)) labels.Add("工作与作息");
        if (g.HasFlag(Rights.ManageZonesAndStorage)) labels.Add("区域/储存/床位");
        if (g.HasFlag(Rights.ManageBillsAndForbid)) labels.Add("清单与禁解");
        if (g.HasFlag(Rights.AcceptQuests)) labels.Add("接受任务");
        if (g.HasFlag(Rights.CancelQuests)) labels.Add("忽略/删除任务");
        if (g.HasFlag(Rights.RequestGravshipLaunch)) labels.Add("申请发射逆重飞船");
        if (g.HasFlag(Rights.UseShuttle)) labels.Add("穿梭机操控");
        if (g.HasFlag(Rights.ShuttleHostileAttack)) labels.Add("穿梭机进攻/访问");
        if (g.HasFlag(Rights.DeveloperTools)) labels.Add("开发者工具");
        return labels.Count == 0 ? "仅观看画面" : string.Join("、", labels);
    }

    internal static void DrawPlayer(Rect row, PlayerInfoDto player, Action<PlayerInfoDto>? onWhisper = null, bool isWhisperTarget = false)
    {
        bool self = player.PlayerId == RimSphereRuntime.LocalPlayerId;
        string label = "• " + player.DisplayName + (self ? " [你]" : "");
        string tipExtra = "";
        if (self && _guestKey.Length > 0)
        {
            label += " · " + Summary(ReplicaClientManager.CurrentPermissions);
            tipExtra = "\n权限：" + DetailedSummary(ReplicaClientManager.CurrentPermissions);
        }
        else if (!self && Members.TryGetValue(player.PlayerId, out var grant) &&
            grant.SettlementKey == Current.Game?.GetComponent<RimSphereGameComponent>()?.SettlementKey &&
            grant.SettlementKey == player.ActiveColonyKey)
        {
            label += " · " + Summary(grant.Permissions);
            tipExtra = "\n权限：" + DetailedSummary(grant.Permissions);
        }
        else if (player.Role is PlayerRole.Admin or PlayerRole.SuperAdmin) label += " [管理]";
        else if (player.Mode == PlayMode.PureCoop) label += " [共管]";

        int ping = self ? RimSphereRuntime.Transport.PingMs : player.PingMs;
        string tip = $"{label}\n延迟：{ping} ms{tipExtra}";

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
            Rect permRect = new Rect(right - permW, row.y + 1f, permW, Math.Max(20f, row.height - 2f));
            if (Event.current.type == EventType.MouseDown && Event.current.button == 1 && Mouse.IsOver(permRect))
            {
                Event.current.Use();
                OpenQuickMemberPermissionMenu(memberGrant.SettlementKey, player.PlayerId, player.DisplayName, memberGrant.Permissions);
            }
            else if (Widgets.ButtonText(permRect, "权限"))
            {
                Find.WindowStack.Add(new Editor(memberGrant.SettlementKey, player.PlayerId, player.DisplayName,
                    memberGrant.Permissions, false));
            }
            TooltipHandler.TipRegion(permRect, "左键打开权限编辑；右键快速复制/粘贴或套用方案");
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
        private static float _lastWarnAt;

        private static bool Prefix(bool value)
        {
            if (!_restricted && !_remote) return true;
            if (_restricted && !_remote && value && Time.realtimeSinceStartup - _lastWarnAt > 1.5f)
            {
                _lastWarnAt = Time.realtimeSinceStartup;
                string reason = RimSphereRuntime.Welcomed &&
                                RimSphereRuntime.ServerBlockDevMode &&
                                RimSphereRuntime.LocalRole < PlayerRole.Admin
                    ? "服务器已禁止普通玩家使用开发者模式（需管理员权限，或在服务器设置中允许开发者模式）。"
                    : "当前处于他人殖民地共管/镜像画面，请切回自己基地或让房主在共管权限中勾选「开发者工具」后再开启。";
                Messages.Message(reason, MessageTypeDefOf.RejectInput, false);
            }
            return false;
        }
    }

    internal static void UpdateTools()
    {
        bool serverLocked = RimSphereRuntime.Welcomed &&
            RimSphereRuntime.ServerBlockDevMode &&
            RimSphereRuntime.LocalRole < PlayerRole.Admin;
        bool viewingForeign = ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            ReplicaClientManager.IsReplicaMap(Find.CurrentMap) ||
            (RimSphereRuntime.Welcomed && RimSphereRuntime.ActiveMode == PlayMode.PureCoop);
        bool restrict = serverLocked || (viewingForeign && (_guestKey.Length == 0 ||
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

    private static List<string> PresetStore =>
        (RimSphereMod.Settings ?? throw new InvalidOperationException("Settings unavailable")).PermissionPresets ??= new List<string>();

    private static void OpenQuickMemberPermissionMenu(string key, string playerId, string displayName, Rights current)
    {
        var opts = new List<FloatMenuOption>
        {
            new("复制该玩家权限", () =>
            {
                _clipboard = (current.ToGranular() & ~Rights.DeveloperTools).SyncLegacyBits();
                Messages.Message($"已复制「{displayName}」的权限配置。", MessageTypeDefOf.NeutralEvent, false);
            })
        };
        if (_clipboard is { } copied)
        {
            opts.Add(new("粘贴权限给该玩家", () =>
            {
                var next = (copied.ToGranular() & ~Rights.DeveloperTools).SyncLegacyBits();
                if (SendPermissions(new PermissionUpdatePacket
                    { SettlementKey = key, TargetPlayerId = playerId, Permissions = next }))
                    Messages.Message($"已向「{displayName}」应用粘贴的权限。", MessageTypeDefOf.NeutralEvent, false);
            }));
        }
        foreach (var preset in PermissionPresetCodec.LoadCustom(RimSphereMod.Settings?.PermissionPresets))
        {
            var p = preset;
            opts.Add(new($"套用方案：★ {p.Name}", () =>
            {
                if (SendPermissions(new PermissionUpdatePacket
                    { SettlementKey = key, TargetPlayerId = playerId, Permissions = p.Flags }))
                    Messages.Message($"已为「{displayName}」套用方案「{p.Name}」。", MessageTypeDefOf.NeutralEvent, false);
            }));
        }
        foreach (var preset in PermissionPresetCodec.BuiltInPresets)
        {
            var p = preset;
            opts.Add(new($"套用方案：{p.Name}", () =>
            {
                if (SendPermissions(new PermissionUpdatePacket
                    { SettlementKey = key, TargetPlayerId = playerId, Permissions = p.Flags }))
                    Messages.Message($"已为「{displayName}」套用方案「{p.Name}」。", MessageTypeDefOf.NeutralEvent, false);
            }));
        }
        Find.WindowStack?.Add(new FloatMenu(opts));
    }

    private sealed class Editor(string key, string id, string player, Rights initial, bool joining) : Window
    {
        private readonly int _opened = _session;
        private Rights _chosen = (initial.ToGranular() & (joining ? ~Rights.DeveloperTools : ~Rights.None)).SyncLegacyBits();
        private bool _answered;
        private float _waitingUntil;
        private Vector2 _scroll;
        public override void OnAcceptKeyPressed() => Event.current?.Use();
        public override Vector2 InitialSize => new(620f, 580f);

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
            Widgets.Label(new Rect(0, 0, rect.width, 34f),
                ((joining ? "共管申请 · " : "共管权限 · ") + player).Truncate(rect.width));
            Text.Font = GameFont.Small;

            // Quick preset & copy/paste toolbar
            float tx = 0f;
            const float barY = 38f;
            const float barH = 28f;
            if (Widgets.ButtonText(new Rect(tx, barY, 118f, barH), "套用方案 ▾"))
                OpenPresetMenu();
            tx += 124f;
            if (Widgets.ButtonText(new Rect(tx, barY, 92f, barH), "保存方案"))
                Find.WindowStack?.Add(new SavePresetDialog(_chosen));
            tx += 98f;
            if (Widgets.ButtonText(new Rect(tx, barY, 92f, barH), "管理方案"))
                Find.WindowStack?.Add(new ManagePresetsDialog(flags => ApplyPreset(flags)));
            tx += 98f;
            if (Widgets.ButtonText(new Rect(tx, barY, 72f, barH), "复制"))
            {
                _clipboard = (_chosen.ToGranular() & ~Rights.DeveloperTools).SyncLegacyBits();
                Messages.Message("已复制权限配置。", MessageTypeDefOf.NeutralEvent, false);
            }
            tx += 78f;
            bool hasClip = _clipboard.HasValue;
            if (!hasClip) GUI.color = Color.grey;
            if (Widgets.ButtonText(new Rect(tx, barY, 72f, barH), "粘贴") && hasClip)
            {
                ApplyPreset(_clipboard!.Value);
                Messages.Message("已粘贴权限配置。", MessageTypeDefOf.NeutralEvent, false);
            }
            GUI.color = Color.white;
            if (Mouse.IsOver(new Rect(tx, barY, 72f, barH)))
                TooltipHandler.TipRegion(new Rect(tx, barY, 72f, barH),
                    hasClip ? "粘贴已复制的权限：" + DetailedSummary(_clipboard!.Value) : "剪贴板为空，先点击「复制」");

            // Scrollable granular permission sections
            Rect listArea = new(0, 74f, rect.width, rect.height - 122f);
            float viewHeight = 660f;
            Rect view = new(0, 0, listArea.width - 18f, Math.Max(listArea.height, viewHeight));
            Widgets.DrawMenuSection(listArea);
            Widgets.BeginScrollView(listArea.ContractedBy(4f), ref _scroll, view);
            float y = 4f;
            y = DrawSection(view.width, y, "角色与战斗",
                Rights.ControlHostPawns | Rights.ControlOwnGuests,
                (Rights.ControlHostPawns, "操控房主小人（征召/移动/攻击/右键/装备/医疗/活动区/远行队）"),
                (Rights.ControlOwnGuests, "操控自己的支援小人"));
            y = DrawSection(view.width, y, "建造、科研与防御",
                Rights.BuildAndPlan | Rights.ManageResearch | Rights.ManageTurretsAndComponents,
                (Rights.BuildAndPlan, "建造与指令（拆除/砍伐/采矿/狩猎/驯服等）"),
                (Rights.ManageResearch, "选择、切换与暂停研究项目"),
                (Rights.ManageTurretsAndComponents, "炮塔与建筑/Mod 组件（含保持敞开）"));
            y = DrawSection(view.width, y, "后勤与日常",
                Rights.ManageWorkSchedule | Rights.ManageZonesAndStorage | Rights.ManageBillsAndForbid,
                (Rights.ManageWorkSchedule, "工作优先级与作息时间表"),
                (Rights.ManageZonesAndStorage, "区域/货架/床位/水培/温控/电源"),
                (Rights.ManageBillsAndForbid, "清单/禁止与允许/交易（另需操控小人）"));
            y = DrawSection(view.width, y, "任务与载具",
                Rights.AcceptQuests | Rights.CancelQuests | Rights.RequestGravshipLaunch | Rights.UseShuttle | Rights.ShuttleHostileAttack,
                (Rights.AcceptQuests, "自行接受任务与选择奖励"),
                (Rights.CancelQuests, "忽略、恢复与删除任务"),
                (Rights.RequestGravshipLaunch, "申请发射逆重飞船（仍需房主最终确认）"),
                (Rights.UseShuttle, "操控穿梭机（登机/加油/平和飞行/返航）"),
                (Rights.ShuttleHostileAttack, "穿梭机进攻/访问据点、任务点与轨道站点"));

            {
                Widgets.DrawLineHorizontal(8f, y + 2f, view.width - 16f);
                y += 10f;
                GUI.color = new Color(1f, 0.84f, 0.56f);
                Widgets.Label(new Rect(8f, y, view.width - 16f, 22f), "高级");
                GUI.color = Color.white;
                y += 24f;
                bool blocked = RimSphereRuntime.ServerBlockDevMode &&
                    !RimSphereRuntime.Players.Any(p => p.PlayerId == id && p.Role >= PlayerRole.Admin);
                if (blocked) _chosen &= ~Rights.DeveloperTools;
                bool enabled = GUI.enabled;
                GUI.enabled = enabled && !blocked;
                DrawToggleRow(view.width, y, Rights.DeveloperTools, "本次共管允许开发者工具和神之手（可修改存档）");
                GUI.enabled = enabled;
                y += 26f;
                GUI.color = new Color(0.80f, 0.86f, 0.94f);
                Widgets.Label(new Rect(8f, y, view.width - 16f, 48f), blocked
                    ? "服务器禁止普通玩家使用开发者模式。管理员可在服务器设置中解除限制。"
                    : "允许生成物品、调整需求、即时建造和单体抓放。只授予信任的玩家，离开共管即失效。");
                GUI.color = Color.white;
            }
            Widgets.EndScrollView();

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
                if (Widgets.ButtonText(new Rect(rect.xMax - 144f, rect.yMax - 36f, 144f, 36f),
                    waiting ? "等待确认…" : "同意加入") && !waiting)
                {
                    _answered = Decide(true);
                    if (_answered)
                    {
                        // The server establishes membership first. A separate targeted
                        // grant is never inferred from a preset or a legacy approval.
                        if (_chosen.HasFlag(Rights.DeveloperTools) &&
                            !SendPermissions(new PermissionUpdatePacket
                            {
                                SettlementKey = key, TargetPlayerId = id, Permissions = _chosen
                            }))
                            Messages.Message("成员加入后请重新授予开发者权限。", MessageTypeDefOf.RejectInput, false);
                        Close();
                    }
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
                    SendPermissions(new PermissionUpdatePacket
                    {
                        SettlementKey = key, TargetPlayerId = id, RevokeMembership = true
                    });
                    Visits.Forget(id);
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
                    SendPermissions(new PermissionUpdatePacket
                    {
                        SettlementKey = key, TargetPlayerId = id, RevokeMembership = true
                    });
                    Visits.Forget(id);
                    Members.Remove(id);
                    Messages.Message($"已将「{player}」移出共管并加入黑名单。", MessageTypeDefOf.NeutralEvent, false);
                    Close();
                    return;
                }
                GUI.color = Color.white;
                if (Widgets.ButtonText(new Rect(rect.xMax - 132f, rect.yMax - 36f, 132f, 36f),
                    waiting ? "等待确认…" : "应用权限") && !waiting)
                {
                    var normalized = (_chosen.ToGranular() | Rights.View).SyncLegacyBits();
                    if (SendPermissions(new PermissionUpdatePacket
                        { SettlementKey = key, TargetPlayerId = id, Permissions = normalized }))
                        _waitingUntil = Time.realtimeSinceStartup + 4f;
                }
            }
        }

        private float DrawSection(float width, float y, string title, Rights groupMask, params (Rights Flag, string Label)[] items)
        {
            Rect header = new(8f, y, width - 16f, 24f);
            GUI.color = new Color(0.76f, 0.90f, 1f);
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(header.x, header.y, header.width - 116f, header.height), title);
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;
            if (Widgets.ButtonText(new Rect(header.xMax - 110f, header.y + 1f, 52f, 22f), "全选"))
                _chosen = (_chosen | groupMask | Rights.View | Rights.Granular).SyncLegacyBits();
            if (Widgets.ButtonText(new Rect(header.xMax - 54f, header.y + 1f, 52f, 22f), "清空"))
                _chosen = ((_chosen & ~groupMask) | Rights.View | Rights.Granular).SyncLegacyBits();
            y += 26f;
            foreach (var (flag, label) in items)
            {
                DrawToggleRow(width, y, flag, label);
                y += 25f;
            }
            Widgets.DrawLineHorizontal(8f, y + 2f, width - 16f);
            return y + 8f;
        }

        private void DrawToggleRow(float width, float y, Rights flag, string label)
        {
            bool value = _chosen.HasFlag(flag);
            bool next = value;
            Widgets.CheckboxLabeled(new Rect(14f, y, width - 28f, 24f), label, ref next);
            if (next != value)
            {
                _chosen = (next ? _chosen | flag : _chosen & ~flag) | Rights.View | Rights.Granular;
                _chosen = _chosen.SyncLegacyBits();
            }
        }

        private void ApplyPreset(Rights flags)
        {
            var next = flags.ToGranular() | Rights.View | Rights.Granular;
            if (joining) next &= ~Rights.DeveloperTools;
            _chosen = next.SyncLegacyBits();
        }

        private void OpenPresetMenu()
        {
            var opts = new List<FloatMenuOption>();
            foreach (var preset in PermissionPresetCodec.LoadCustom(RimSphereMod.Settings?.PermissionPresets))
            {
                var p = preset;
                opts.Add(new($"★ {p.Name}", () => ApplyPreset(p.Flags)));
            }
            foreach (var preset in PermissionPresetCodec.BuiltInPresets)
            {
                var p = preset;
                opts.Add(new(p.Name, () => ApplyPreset(p.Flags)));
            }
            Find.WindowStack?.Add(new FloatMenu(opts));
        }

        public void Confirm(PermissionUpdatePacket update)
        {
            if (joining || update.TargetPlayerId != id || update.SettlementKey != key || _waitingUntil == 0) return;
            if (_chosen.HasFlag(Rights.DeveloperTools) && !update.Permissions.HasFlag(Rights.DeveloperTools))
                Messages.Message("服务器禁止使用开发者工具，其他权限已更新。", MessageTypeDefOf.RejectInput, false);
            Close();
        }

        private bool Decide(bool accept, string? rejectReason = null) => RimSphereRuntime.Transport.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = key, RequesterPlayerId = id, Approved = accept,
            GrantedPermissions = accept ? ((_chosen.ToGranular() | Rights.View) & ~Rights.DeveloperTools).SyncLegacyBits() : Rights.None,
            HostWorld = accept && Current.Game?.World?.info is { } info ? World.SharedWorldSync.Capture(info) : null,
            Reason = accept ? "" : (rejectReason ?? "房主拒绝了共管请求。")
        });

        public override void PostClose()
        {
            if (joining && !_answered && Valid) Decide(false);
            base.PostClose();
        }
    }

    private sealed class SavePresetDialog(Rights flags) : Window
    {
        private string _name = "";
        public override Vector2 InitialSize => new(400f, 170f);
        public override void DoWindowContents(Rect rect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0, 0, rect.width, 30f), "保存权限方案");
            Text.Font = GameFont.Small;
            Widgets.Label(new Rect(0, 34f, rect.width, 22f), "方案名称（同名将覆盖已有自定义方案）：");
            _name = Widgets.TextField(new Rect(0, 58f, rect.width, 28f), _name);
            if (Widgets.ButtonText(new Rect(0, rect.yMax - 34f, 96f, 34f), "取消")) Close();
            if (Widgets.ButtonText(new Rect(rect.xMax - 110f, rect.yMax - 34f, 110f, 34f), "保存"))
            {
                if (PermissionPresetCodec.Upsert(PresetStore, _name, flags, out string saved))
                {
                    RimSphereMod.Settings?.Write();
                    Messages.Message($"已保存权限方案「{saved}」。", MessageTypeDefOf.PositiveEvent, false);
                    Close();
                }
                else
                {
                    Messages.Message("请输入有效名称（且自定义方案上限为 32 个）。", MessageTypeDefOf.RejectInput, false);
                }
            }
        }
    }

    private sealed class ManagePresetsDialog(Action<Rights> onApply) : Window
    {
        private Vector2 _scroll;
        public override Vector2 InitialSize => new(480f, 400f);
        public override void DoWindowContents(Rect rect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0, 0, rect.width, 32f), "管理自定义权限方案");
            Text.Font = GameFont.Small;
            var presets = PermissionPresetCodec.LoadCustom(RimSphereMod.Settings?.PermissionPresets);
            Rect body = new(0, 40f, rect.width, rect.height - 86f);
            if (presets.Count == 0)
            {
                Widgets.Label(body, "暂无自定义方案。可在权限编辑窗口点击「保存方案」创建。");
            }
            else
            {
                Rect view = new(0, 0, body.width - 16f, Math.Max(body.height, presets.Count * 34f));
                Widgets.BeginScrollView(body, ref _scroll, view);
                for (int i = 0; i < presets.Count; i++)
                {
                    var p = presets[i];
                    Rect row = new(0, i * 34f, view.width, 30f);
                    Rect labelRect = new(row.x, row.y, row.width - 190f, row.height);
                    Text.Anchor = TextAnchor.MiddleLeft;
                    Widgets.Label(labelRect, p.Name.Truncate(labelRect.width));
                    Text.Anchor = TextAnchor.UpperLeft;
                    TooltipHandler.TipRegion(labelRect, DetailedSummary(p.Flags));
                    if (Widgets.ButtonText(new Rect(row.xMax - 184f, row.y + 2f, 56f, 26f), "套用"))
                    {
                        onApply(p.Flags);
                        Close();
                        break;
                    }
                    if (Widgets.ButtonText(new Rect(row.xMax - 124f, row.y + 2f, 62f, 26f), "重命名"))
                    {
                        Find.WindowStack?.Add(new RenamePresetDialog(p.Name));
                        break;
                    }
                    if (Widgets.ButtonText(new Rect(row.xMax - 58f, row.y + 2f, 56f, 26f), "删除"))
                    {
                        PermissionPresetCodec.Remove(PresetStore, p.Name);
                        RimSphereMod.Settings?.Write();
                        break;
                    }
                }
                Widgets.EndScrollView();
            }
            if (Widgets.ButtonText(new Rect(rect.xMax - 96f, rect.yMax - 34f, 96f, 34f), "关闭")) Close();
        }
    }

    private sealed class RenamePresetDialog(string oldName) : Window
    {
        private readonly string _oldName = oldName;
        private string _name = oldName;
        public override Vector2 InitialSize => new(380f, 160f);
        public override void DoWindowContents(Rect rect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0, 0, rect.width, 30f), "重命名方案");
            Text.Font = GameFont.Small;
            _name = Widgets.TextField(new Rect(0, 44f, rect.width, 28f), _name);
            if (Widgets.ButtonText(new Rect(0, rect.yMax - 34f, 92f, 34f), "取消")) Close();
            if (Widgets.ButtonText(new Rect(rect.xMax - 104f, rect.yMax - 34f, 104f, 34f), "确定"))
            {
                if (PermissionPresetCodec.Rename(PresetStore, _oldName, _name, out string finalName))
                {
                    RimSphereMod.Settings?.Write();
                    Messages.Message($"方案已重命名为「{finalName}」。", MessageTypeDefOf.PositiveEvent, false);
                    Close();
                }
                else
                {
                    Messages.Message("名称无效或已存在同名方案。", MessageTypeDefOf.RejectInput, false);
                }
            }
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
