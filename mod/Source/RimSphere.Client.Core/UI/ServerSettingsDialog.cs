using System.Text.Json;
using RimSphere.Protocol;
using RimSphere.Transport;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

/// <summary>
/// Live in-game Administrator server settings dialog backed by /config get and /config set.
/// Changes are persisted into server.json and immediately enforced across connected clients.
/// </summary>
internal sealed class ServerSettingsDialog : Window
{
    private enum Tab { Basic, Mods, Admins }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly HashSet<string> PendingGetIds = new(StringComparer.Ordinal);
    private static readonly HashSet<string> PendingSetIds = new(StringComparer.Ordinal);
    private static readonly HashSet<string> PendingResetIds = new(StringComparer.Ordinal);
    private static readonly HashSet<string> PendingAdminIds = new(StringComparer.Ordinal);

    private Tab _tab = Tab.Basic;
    private bool _loading = true;
    private bool _saving;
    private string _status = "正在向服务器读取当前配置...";

    private string _serverName = "";
    private string _serverDesc = "";
    private string _maxPlayers = "32";
    private bool _hasPassword;
    private bool _changePassword;
    private string _newPassword = "";
    private bool _lanDiscovery = true;
    private bool _advertisePublic;
    private string _publicAddress = "";
    private string _publicDirectoryUrl = "";
    private bool _enableDirHost;
    private string _dirPort = ProtocolConstants.DefaultDirectoryPort.ToString();
    private Vector2 _basicScroll;
    private float _basicContentH = 620f;
    private string _worldSummary = "未初始化（等待首位玩家创世）";
    private float _resetConfirmUntil;
    private bool _blockDevMode;
    private bool _allowPvpWar = true;
    private bool _enforceModPolicy = true;
    private bool _requireLoadOrder = true;
    private bool _autoAllowOptional = true;
    private bool _exemptAdmins = true;
    private string _coopCooldown = "30";
    private string _newColonyProt = "24";
    private string _warPrep = "15";

    private List<string> _blockedMods = new();
    private readonly Dictionary<string, HashSet<string>> _scopedTargets = new(StringComparer.OrdinalIgnoreCase);
    private List<KnownPlayerRefDto> _knownPlayers = new();
    private List<string> _adminIds = new();
    private string _adminInput = "";
    private Vector2 _adminScroll;
    private List<string> _optionalMods = new();
    private Dictionary<string, ModCatalogHelper.ModEntry>? _modLookup;
    private int _serverRequiredModsCount;
    private bool _updateRequiredMods;
    private List<ModDescriptor> _pendingRequiredMods = new();
    private string _banInput = "";
    private string _allowInput = "";
    private Vector2 _banScroll, _allowScroll;

    public override Vector2 InitialSize => new(720f, 620f);

    internal static void Open()
    {
        if (!RimSphereRuntime.IsConnected || RimSphereRuntime.LocalRole < PlayerRole.Admin)
        {
            Messages.Message("只有服务器管理员才能打开服务器设置。", MessageTypeDefOf.RejectInput, false);
            return;
        }
        if (Find.WindowStack?.WindowOfType<ServerSettingsDialog>() != null) return;
        Find.WindowStack?.Add(new ServerSettingsDialog());
    }

    public ServerSettingsDialog()
    {
        doCloseX = true;
        closeOnAccept = false;
        absorbInputAroundWindow = true;
        RequestLoad();
    }

    private void RequestLoad()
    {
        _loading = true;
        _status = "正在读取服务器当前配置...";
        string reqId = "cfg_get_" + Guid.NewGuid().ToString("N")[..10];
        PendingGetIds.Add(reqId);
        RimSphereRuntime.Transport.Send(new AdminCommandPacket { RequestId = reqId, CommandLine = "/config get" });
    }

    internal static bool TryHandleResponse(AdminResponsePacket resp)
    {
        if (PendingGetIds.Remove(resp.RequestId))
        {
            var dlg = Find.WindowStack?.WindowOfType<ServerSettingsDialog>();
            if (dlg != null) dlg.ApplyLoadedConfig(resp);
            return true;
        }
        if (PendingSetIds.Remove(resp.RequestId))
        {
            var dlg = Find.WindowStack?.WindowOfType<ServerSettingsDialog>();
            if (dlg != null) dlg.ApplySaveResult(resp);
            else Messages.Message(resp.Output, resp.Ok ? MessageTypeDefOf.PositiveEvent : MessageTypeDefOf.RejectInput, false);
            return true;
        }
        if (PendingResetIds.Remove(resp.RequestId))
        {
            var dlg = Find.WindowStack?.WindowOfType<ServerSettingsDialog>();
            if (dlg != null)
            {
                dlg._status = resp.Output;
                if (resp.Ok) dlg.RequestLoad();
            }
            Messages.Message(resp.Output, resp.Ok ? MessageTypeDefOf.PositiveEvent : MessageTypeDefOf.RejectInput, false);
            return true;
        }
        if (PendingAdminIds.Remove(resp.RequestId))
        {
            var dlg = Find.WindowStack?.WindowOfType<ServerSettingsDialog>();
            if (dlg != null)
            {
                dlg._status = resp.Output;
                if (resp.Ok) dlg.RequestLoad();
            }
            Messages.Message(resp.Output, resp.Ok ? MessageTypeDefOf.PositiveEvent : MessageTypeDefOf.RejectInput, false);
            return true;
        }
        return false;
    }

    private void ApplyLoadedConfig(AdminResponsePacket resp)
    {
        _loading = false;
        if (!resp.Ok)
        {
            _status = $"读取失败：{resp.Output}";
            return;
        }
        try
        {
            var dto = JsonSerializer.Deserialize<ServerLiveConfigDto>(resp.Output, JsonOpts);
            if (dto == null) { _status = "服务器返回了空配置。"; return; }
            _serverName = dto.ServerName;
            _serverDesc = dto.ServerDescription;
            _maxPlayers = dto.MaxPlayers.ToString();
            _hasPassword = dto.HasPassword;
            _changePassword = false;
            _newPassword = "";
            _lanDiscovery = dto.EnableLanDiscovery;
            _advertisePublic = dto.AdvertiseToPublicDirectory;
            _publicAddress = dto.PublicAddress ?? "";
            _publicDirectoryUrl = dto.PublicDirectoryUrl ?? "";
            _enableDirHost = dto.EnablePublicDirectoryHost;
            _dirPort = (dto.PublicDirectoryPort is >= 1 and <= 65535 ? dto.PublicDirectoryPort : ProtocolConstants.DefaultDirectoryPort).ToString();
            _blockDevMode = dto.BlockDevMode;
            _allowPvpWar = dto.AllowPvpWar;
            _enforceModPolicy = dto.EnforceModPolicy;
            _requireLoadOrder = dto.RequireCoreLoadOrderMatch;
            _autoAllowOptional = dto.AutoAllowClientOptionalMods;
            _exemptAdmins = dto.ExemptAdminsFromBlockedMods;
            _coopCooldown = dto.CoopJoinRejectCooldownSeconds.ToString();
            _newColonyProt = dto.NewColonyProtectionHours.ToString();
            _warPrep = dto.WarPrepMinutes.ToString();
            _blockedMods = (dto.BlockedModIds ?? []).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            _scopedTargets.Clear();
            foreach (var (pkg, players) in ModPolicyConfig.NormalizeScopedBlockedMods(dto.ScopedBlockedMods,
                         new HashSet<string>(_blockedMods, StringComparer.OrdinalIgnoreCase)))
            {
                _scopedTargets[pkg] = players;
                if (!_blockedMods.Any(x => string.Equals(x, pkg, StringComparison.OrdinalIgnoreCase)))
                    _blockedMods.Add(pkg);
            }
            _blockedMods.Sort(StringComparer.OrdinalIgnoreCase);
            _knownPlayers = dto.KnownPlayers ?? new();
            _adminIds = (dto.AdminPlayerIds ?? []).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            _optionalMods = (dto.ClientOptionalAllowlist ?? []).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            _serverRequiredModsCount = dto.RequiredModsCount;
            _worldSummary = string.IsNullOrWhiteSpace(dto.WorldSummary)
                ? (dto.WorldInitialized ? "已初始化" : "未初始化（等待首位玩家创世）")
                : dto.WorldSummary;
            _updateRequiredMods = false;
            _pendingRequiredMods = new();
            _status = "已加载最新配置。";
        }
        catch (Exception ex)
        {
            _status = $"解析配置失败：{ex.Message}";
        }
    }

    private void ApplySaveResult(AdminResponsePacket resp)
    {
        _saving = false;
        _status = resp.Output;
        Messages.Message(resp.Output, resp.Ok ? MessageTypeDefOf.PositiveEvent : MessageTypeDefOf.RejectInput, false);
        if (resp.Ok)
        {
            _hasPassword = _changePassword ? _newPassword.Length > 0 : _hasPassword;
            _changePassword = false;
            _newPassword = "";
            if (_updateRequiredMods)
            {
                _serverRequiredModsCount = _pendingRequiredMods.Count;
                _updateRequiredMods = false;
                _pendingRequiredMods = new();
            }
        }
    }

    public override void DoWindowContents(Rect rect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0, 0, rect.width - 90f, 32f), "服务器设置");
        Text.Font = GameFont.Small;
        if (Widgets.ButtonText(new Rect(rect.width - 84f, 2f, 84f, 28f), "刷新"))
            RequestLoad();

        Rect tabRow = new(0, 36f, rect.width, 30f);
        float thirdW = (tabRow.width - 8f) / 3f;
        if (Widgets.ButtonText(new Rect(tabRow.x, tabRow.y, thirdW, tabRow.height), _tab == Tab.Basic ? "【基础设置】" : "基础设置"))
            _tab = Tab.Basic;
        if (Widgets.ButtonText(new Rect(tabRow.x + thirdW + 4f, tabRow.y, thirdW, tabRow.height), _tab == Tab.Mods ? $"【模组管理 ({_blockedMods.Count})】" : $"模组管理 ({_blockedMods.Count})"))
            _tab = Tab.Mods;
        int adminCount = Math.Max(_adminIds.Count, _knownPlayers.Count(p => p.Role >= PlayerRole.Admin));
        if (Widgets.ButtonText(new Rect(tabRow.x + (thirdW + 4f) * 2f, tabRow.y, thirdW, tabRow.height), _tab == Tab.Admins ? $"【管理员 ({adminCount})】" : $"管理员 ({adminCount})"))
            _tab = Tab.Admins;

        Rect body = new(0, 74f, rect.width, rect.height - 150f);
        if (_loading)
        {
            Widgets.Label(body, _status);
        }
        else if (_tab == Tab.Basic) DrawBasicTab(body);
        else if (_tab == Tab.Mods) DrawModsTab(body);
        else DrawAdminsTab(body);

        GUI.color = _status.Contains("失败") ? new Color(1f, 0.6f, 0.6f) : new Color(0.8f, 0.92f, 1f);
        Widgets.Label(new Rect(0, rect.height - 66f, rect.width, 24f), _status.Truncate(rect.width));
        GUI.color = Color.white;

        if (Widgets.ButtonText(new Rect(0, rect.height - 38f, 92f, 36f), "关闭")) Close();
        if (!_loading)
        {
            if (Widgets.ButtonText(new Rect(100f, rect.height - 38f, 98f, 36f), "导出配置"))
                ServerConfigTransferDialog.OpenExport(BuildPortableConfig());
            if (Widgets.ButtonText(new Rect(204f, rect.height - 38f, 98f, 36f), "导入配置"))
                ServerConfigTransferDialog.OpenImport(ApplyImportedConfig);
        }
        if (!_loading && Widgets.ButtonText(new Rect(rect.width - 140f, rect.height - 38f, 140f, 36f),
                _saving ? "正在保存..." : "保存") && !_saving)
        {
            Save();
        }
    }

    private void DrawBasicTab(Rect rect)
    {
        Rect view = new(0, 0, rect.width - 18f, Math.Max(rect.height, _basicContentH));
        Widgets.BeginScrollView(rect, ref _basicScroll, view);
        var list = new Listing_Standard();
        list.Begin(view);
        _serverName = list.TextEntryLabeled("服务器名称", _serverName);
        _serverDesc = list.TextEntryLabeled("服务器介绍", _serverDesc);
        _maxPlayers = list.TextEntryLabeled("最大人数", _maxPlayers);
        list.CheckboxLabeled(_hasPassword ? "修改密码（当前已设置）" : "设置密码", ref _changePassword);
        if (_changePassword)
        {
            Rect pwdRow = list.GetRect(28f);
            Widgets.Label(pwdRow.LeftPart(0.32f), "新密码（留空清除）");
            _newPassword = GUI.PasswordField(pwdRow.RightPart(0.66f), _newPassword, '*');
        }
        list.GapLine();
        list.CheckboxLabeled("局域网发现", ref _lanDiscovery);
        list.CheckboxLabeled("公开到公网服务器列表", ref _advertisePublic);
        _publicAddress = list.TextEntryLabeled("公网地址", _publicAddress);
        _publicDirectoryUrl = list.TextEntryLabeled("公网目录地址", _publicDirectoryUrl);
        list.CheckboxLabeled("本机同时运行目录服务", ref _enableDirHost);
        _dirPort = list.TextEntryLabeled("目录服务端口", _dirPort);
        list.GapLine();
        list.CheckboxLabeled("禁止普通玩家使用开发者模式", ref _blockDevMode);
        list.CheckboxLabeled("允许玩家开启敌对并互相进攻（PVP）", ref _allowPvpWar);
        list.CheckboxLabeled("核对核心模组一致", ref _enforceModPolicy);
        list.CheckboxLabeled("要求加载顺序一致", ref _requireLoadOrder);
        list.CheckboxLabeled("放行纯 UI / 汉化模组", ref _autoAllowOptional);
        list.GapLine();
        _coopCooldown = list.TextEntryLabeled("共管申请被拒冷却（秒）", _coopCooldown);
        _newColonyProt = list.TextEntryLabeled("新殖民地保护期（小时）", _newColonyProt);
        _warPrep = list.TextEntryLabeled("宣战备战倒计时（分钟）", _warPrep);
        list.GapLine();
        list.Label($"当前世界：{_worldSummary}");
        if (RimSphereRuntime.LocalRole >= PlayerRole.SuperAdmin)
        {
            bool armed = _resetConfirmUntil > Time.realtimeSinceStartup;
            GUI.color = armed ? new Color(1f, 0.45f, 0.45f) : new Color(1f, 0.72f, 0.65f);
            if (list.ButtonText(armed ? "确认清空世界存档？（再次点击执行）" : "清空世界存档"))
            {
                if (!armed)
                {
                    _resetConfirmUntil = Time.realtimeSinceStartup + 5f;
                    _status = "再次点击「确认清空世界存档？」将清空所有殖民地与世界参数（保留玩家账号与权限）。";
                }
                else
                {
                    _resetConfirmUntil = 0f;
                    string reqId = "world_rst_" + Guid.NewGuid().ToString("N")[..10];
                    PendingResetIds.Add(reqId);
                    _status = "正在清空服务器世界存档...";
                    RimSphereRuntime.Transport.Send(new AdminCommandPacket { RequestId = reqId, CommandLine = "/reset-world confirm" });
                }
            }
            GUI.color = Color.white;
        }
        _basicContentH = list.CurHeight + 16f;
        list.End();
        Widgets.EndScrollView();
    }

    private void DrawModsTab(Rect rect)
    {
        float y = rect.y;
        Widgets.CheckboxLabeled(new Rect(rect.x, y, rect.width * 0.48f, 24f), "核对核心模组", ref _enforceModPolicy);
        Widgets.CheckboxLabeled(new Rect(rect.x + rect.width * 0.50f, y, rect.width * 0.50f, 24f), "管理员豁免禁用检查", ref _exemptAdmins);
        y += 28f;

        // Live RequiredMods sync bar (server stores manifest only, never mod files!)
        Rect reqBar = new(rect.x, y, rect.width, 28f);
        string reqText = _updateRequiredMods
            ? $"待同步核心模组：{_pendingRequiredMods.Count} 个（保存后生效）"
            : $"服务端核心模组：{_serverRequiredModsCount} 个";
        GUI.color = _updateRequiredMods ? new Color(1f, 0.88f, 0.56f) : new Color(0.76f, 0.88f, 1f);
        Text.Anchor = TextAnchor.MiddleLeft;
        Widgets.Label(new Rect(reqBar.x, reqBar.y, reqBar.width - 280f, reqBar.height), reqText.Truncate(reqBar.width - 280f));
        Text.Anchor = TextAnchor.UpperLeft;
        GUI.color = Color.white;
        TooltipHandler.TipRegion(reqBar, "服务端只保存模组清单，无需安装游戏或模组文件。");
        if (Widgets.ButtonText(new Rect(reqBar.xMax - 274f, y, 152f, 26f), "同步本机核心模组"))
        {
            var policy = new ModPolicyConfig
            {
                AutoAllowClientOptionalMods = _autoAllowOptional,
                BlockedModIds = new HashSet<string>(_blockedMods, StringComparer.OrdinalIgnoreCase),
                ClientOptionalAllowlist = new HashSet<string>(_optionalMods, StringComparer.OrdinalIgnoreCase)
            };
            _pendingRequiredMods = MultiModScanner.CaptureActiveMods(policy)
                .Where(m => m.Category != ModCategory.ClientOptional && !policy.IsBlocked(m.PackageId))
                .ToList();
            _updateRequiredMods = true;
            _status = $"已采集本机 {_pendingRequiredMods.Count} 个核心模组，点击「保存」提交。";
        }
        if (Widgets.ButtonText(new Rect(reqBar.xMax - 116f, y, 116f, 26f), "清空必装清单"))
        {
            _pendingRequiredMods = new();
            _updateRequiredMods = true;
            _status = "已标记清空必装清单，点击「保存」提交。";
        }
        y += 32f;
        if (_serverRequiredModsCount == 0 && !_updateRequiredMods)
        {
            GUI.color = new Color(1f, 0.82f, 0.48f);
            Widgets.Label(new Rect(rect.x, y, rect.width, 22f), "提示：未锁定核心模组时，玩家可携带修改/编辑器模组进入。建议同步核心模组或添加禁用模组。".Truncate(rect.width));
            GUI.color = Color.white;
            y += 22f;
        }

        GUI.color = new Color(1f, 0.72f, 0.72f);
        Widgets.Label(new Rect(rect.x, y, rect.width, 22f), "禁用模组");
        GUI.color = Color.white;
        y += 24f;

        if (Widgets.ButtonText(new Rect(rect.x, y, rect.width, 26f), "选择模组..."))
            RoomOptionsDialog.OpenModPicker("选择禁用模组", isBanMode: true, _blockedMods);
        y += 30f;

        Rect banRow = new(rect.x, y, rect.width, 26f);
        _banInput = Widgets.TextField(banRow.LeftPart(0.80f), _banInput);
        if (Widgets.ButtonText(banRow.RightPart(0.18f), "添加") && !string.IsNullOrWhiteSpace(_banInput))
        {
            RoomOptionsDialog.AddUnique(_blockedMods, _banInput);
            _banInput = "";
        }
        TooltipHandler.TipRegion(banRow, "输入 PackageId 或工坊 ID");
        y += 30f;

        _modLookup ??= ModCatalogHelper.BuildLookupByPackageId();
        float banH = Math.Max(95f, (rect.yMax - y - 102f) * 0.54f);
        RoomOptionsDialog.DrawScopedBlockedList(new Rect(rect.x, y, rect.width, banH), _blockedMods, _scopedTargets, ref _banScroll,
            "暂无禁用模组。", _modLookup, RoomOptionsDialog.MergeKnownPlayers(_knownPlayers));
        y += banH + 10f;

        GUI.color = new Color(0.68f, 0.92f, 0.80f);
        Widgets.Label(new Rect(rect.x, y, rect.width, 22f), "允许的可选模组");
        GUI.color = Color.white;
        y += 24f;

        Rect allowRow = new(rect.x, y, rect.width, 26f);
        _allowInput = Widgets.TextField(allowRow.LeftPart(0.56f), _allowInput);
        if (Widgets.ButtonText(new Rect(allowRow.x + allowRow.width * 0.58f, y, allowRow.width * 0.16f, 26f), "添加") &&
            !string.IsNullOrWhiteSpace(_allowInput))
        {
            RoomOptionsDialog.AddUnique(_optionalMods, _allowInput);
            _allowInput = "";
        }
        if (Widgets.ButtonText(new Rect(allowRow.x + allowRow.width * 0.76f, y, allowRow.width * 0.24f, 26f), "选择模组..."))
            RoomOptionsDialog.OpenModPicker("选择允许的可选模组", isBanMode: false, _optionalMods);
        y += 30f;

        RoomOptionsDialog.DrawEditableList(new Rect(rect.x, y, rect.width, Math.Max(78f, rect.yMax - y)), _optionalMods, ref _allowScroll, "暂无额外允许的模组。", _modLookup);
    }

    private void SendAdminRoleCommand(string playerId, bool grant)
    {
        string id = (playerId ?? string.Empty).Trim();
        if (id.Length == 0) return;
        string reqId = "adm_" + Guid.NewGuid().ToString("N")[..10];
        PendingAdminIds.Add(reqId);
        _status = grant ? $"正在将 {id} 设为管理员..." : $"正在撤销 {id} 的管理员权限...";
        RimSphereRuntime.Transport.Send(new AdminCommandPacket
        {
            RequestId = reqId,
            CommandLine = grant ? $"/admin add {id}" : $"/admin remove {id}"
        });
    }

    private void DrawAdminsTab(Rect rect)
    {
        float y = rect.y;
        bool isSuper = RimSphereRuntime.LocalRole >= PlayerRole.SuperAdmin;
        if (isSuper)
        {
            Rect addRow = new(rect.x, y, rect.width, 28f);
            _adminInput = Widgets.TextField(addRow.LeftPart(0.74f), _adminInput);
            if (Widgets.ButtonText(addRow.RightPart(0.24f), "添加管理员") && !string.IsNullOrWhiteSpace(_adminInput))
            {
                SendAdminRoleCommand(_adminInput, grant: true);
                _adminInput = "";
            }
            TooltipHandler.TipRegion(addRow, "输入玩家 ID 或 17 位 SteamID64");
            y += 34f;
        }
        else
        {
            GUI.color = new Color(1f, 0.85f, 0.56f);
            Widgets.Label(new Rect(rect.x, y, rect.width, 24f), "只有超级管理员可以添加或撤销管理员。");
            GUI.color = Color.white;
            y += 28f;
        }

        // Merge live online players, server known players, and configured admin IDs.
        var adminSet = new HashSet<string>(_adminIds, StringComparer.OrdinalIgnoreCase);
        var merged = new Dictionary<string, (string Name, bool Online, PlayerRole Role, bool InConfig)>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in _knownPlayers)
        {
            if (string.IsNullOrWhiteSpace(k.PlayerId)) continue;
            merged[k.PlayerId] = (k.DisplayName, k.Online, k.Role, PlayerIdentityRules.MatchesAdminEntry(adminSet, k.PlayerId));
        }
        foreach (var p in RimSphereRuntime.Players)
        {
            if (string.IsNullOrWhiteSpace(p.PlayerId)) continue;
            merged[p.PlayerId] = (p.DisplayName, p.Online, p.Role, PlayerIdentityRules.MatchesAdminEntry(adminSet, p.PlayerId));
        }
        foreach (var id in _adminIds)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            var single = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id };
            string matchKey = merged.Keys.FirstOrDefault(k => PlayerIdentityRules.MatchesAdminEntry(single, k)) ?? id;
            if (!merged.ContainsKey(matchKey))
                merged[matchKey] = ("尚未登录", false, PlayerRole.SuperAdmin, true);
        }

        var rows = merged
            .OrderByDescending(kv => kv.Value.Role)
            .ThenByDescending(kv => kv.Value.Online)
            .ThenBy(kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Rect listRect = new(rect.x, y, rect.width, Math.Max(80f, rect.yMax - y));
        Widgets.DrawMenuSection(listRect);
        Rect inner = listRect.ContractedBy(6f);
        if (rows.Count == 0)
        {
            Widgets.Label(inner, "暂无玩家记录。");
            return;
        }

        float rowH = 30f;
        Rect view = new(0f, 0f, inner.width - 16f, Math.Max(inner.height, rows.Count * rowH));
        Widgets.BeginScrollView(inner, ref _adminScroll, view);
        float ry = 0f;
        foreach (var (pid, info) in rows)
        {
            bool hasAdmin = info.Role >= PlayerRole.Admin || info.InConfig;
            string roleTag = info.Role >= PlayerRole.SuperAdmin || info.InConfig ? "超级管理员"
                : info.Role == PlayerRole.Admin ? "管理员"
                : info.Role == PlayerRole.Moderator ? "协管"
                : "普通玩家";
            string stateTag = info.Online ? "在线" : "离线";
            Rect row = new(0f, ry, view.width, 28f);
            GUI.color = hasAdmin ? new Color(0.76f, 0.96f, 0.80f) : Color.white;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(4f, ry, view.width - 110f, 26f),
                $"[{roleTag}] {info.Name} ({pid}) · {stateTag}".Truncate(view.width - 110f));
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;

            if (isSuper)
            {
                bool isSelf = string.Equals(pid, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);
                bool canRevoke = !isSelf || rows.Count(r => r.Value.Role >= PlayerRole.Admin || r.Value.InConfig) > 1;
                if (hasAdmin)
                {
                    bool prevEn = GUI.enabled;
                    GUI.enabled = prevEn && canRevoke;
                    if (Widgets.ButtonText(new Rect(view.width - 96f, ry + 1f, 92f, 24f), "撤销管理员"))
                        SendAdminRoleCommand(pid, grant: false);
                    GUI.enabled = prevEn;
                }
                else
                {
                    if (Widgets.ButtonText(new Rect(view.width - 96f, ry + 1f, 92f, 24f), "设为管理员"))
                        SendAdminRoleCommand(pid, grant: true);
                }
            }
            ry += rowH;
        }
        Widgets.EndScrollView();
    }

    private ServerConfigExport.PortableServerConfig BuildPortableConfig()
    {
        int.TryParse(_coopCooldown, out int cooldown);
        int.TryParse(_newColonyProt, out int prot);
        int.TryParse(_warPrep, out int prep);
        int maxPlayers = int.TryParse(_maxPlayers, out int mp) && mp is >= 1 and <= 256 ? mp : 32;
        RoomOptionsDialog.SplitBlockedMods(_blockedMods, _scopedTargets, out var globalBans, out var scopedBans);
        return new ServerConfigExport.PortableServerConfig
        {
            ServerName = string.IsNullOrWhiteSpace(_serverName) ? "星环共境" : _serverName.Trim(),
            ServerDescription = _serverDesc.Trim(),
            BindAddress = "0.0.0.0",
            Port = RimSphereRuntime.LocalServerPort is >= 1 and <= 65535 ? RimSphereRuntime.LocalServerPort : ProtocolConstants.DefaultPort,
            MaxPlayers = maxPlayers,
            Password = _changePassword ? _newPassword : string.Empty,
            EnableLanDiscovery = _lanDiscovery,
            AdvertiseToPublicDirectory = _advertisePublic,
            PublicAddress = _publicAddress.Trim(),
            PublicDirectoryUrl = _publicDirectoryUrl.Trim(),
            EnablePublicDirectoryHost = _enableDirHost,
            PublicDirectoryPort = int.TryParse(_dirPort, out int dp) && dp is >= 1 and <= 65535 ? dp : ProtocolConstants.DefaultDirectoryPort,
            BlockDevMode = _blockDevMode,
            AllowPvpWar = _allowPvpWar,
            EnforceModPolicy = _enforceModPolicy,
            CoopJoinRejectCooldownSeconds = Math.Clamp(cooldown, 0, 3600),
            NewColonyProtectionHours = Math.Clamp(prot, 0, 720),
            WarPrepMinutes = Math.Clamp(prep, 0, 1440),
            ModPolicy = new ModPolicyConfig
            {
                RequireCoreLoadOrderMatch = _requireLoadOrder,
                AutoAllowClientOptionalMods = _autoAllowOptional,
                ExemptAdminsFromBlockedMods = _exemptAdmins,
                BlockedModIds = new HashSet<string>(globalBans, StringComparer.OrdinalIgnoreCase),
                ScopedBlockedMods = ModPolicyConfig.NormalizeScopedBlockedMods(scopedBans),
                ClientOptionalAllowlist = new HashSet<string>(_optionalMods, StringComparer.OrdinalIgnoreCase)
            }
        };
    }

    private void ApplyImportedConfig(ServerConfigExport.PortableServerConfig cfg)
    {
        _serverName = cfg.ServerName;
        _serverDesc = cfg.ServerDescription;
        _maxPlayers = cfg.MaxPlayers.ToString();
        if (!string.IsNullOrEmpty(cfg.Password))
        {
            _newPassword = cfg.Password;
            _changePassword = true;
        }
        _lanDiscovery = cfg.EnableLanDiscovery;
        _advertisePublic = cfg.AdvertiseToPublicDirectory;
        _publicAddress = cfg.PublicAddress ?? "";
        _publicDirectoryUrl = cfg.PublicDirectoryUrl ?? "";
        _enableDirHost = cfg.EnablePublicDirectoryHost;
        _dirPort = (cfg.PublicDirectoryPort is >= 1 and <= 65535 ? cfg.PublicDirectoryPort : ProtocolConstants.DefaultDirectoryPort).ToString();
        _blockDevMode = cfg.BlockDevMode;
        _allowPvpWar = cfg.AllowPvpWar;
        _enforceModPolicy = cfg.EnforceModPolicy;
        _requireLoadOrder = cfg.ModPolicy.RequireCoreLoadOrderMatch;
        _autoAllowOptional = cfg.ModPolicy.AutoAllowClientOptionalMods;
        _exemptAdmins = cfg.ModPolicy.ExemptAdminsFromBlockedMods;
        _coopCooldown = cfg.CoopJoinRejectCooldownSeconds.ToString();
        _newColonyProt = cfg.NewColonyProtectionHours.ToString();
        _warPrep = cfg.WarPrepMinutes.ToString();
        _blockedMods = cfg.ModPolicy.BlockedModIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        _scopedTargets.Clear();
        foreach (var (pkg, players) in ModPolicyConfig.NormalizeScopedBlockedMods(cfg.ModPolicy.ScopedBlockedMods, cfg.ModPolicy.BlockedModIds))
        {
            _scopedTargets[pkg] = players;
            if (!_blockedMods.Any(x => string.Equals(x, pkg, StringComparison.OrdinalIgnoreCase)))
                _blockedMods.Add(pkg);
        }
        _blockedMods.Sort(StringComparer.OrdinalIgnoreCase);
        _optionalMods = cfg.ModPolicy.ClientOptionalAllowlist.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        if (cfg.RequiredMods.Count > 0)
        {
            _pendingRequiredMods = cfg.RequiredMods.ToList();
            _updateRequiredMods = true;
        }
        _status = "已导入配置，点击「保存」生效。";
    }

    private void Save()
    {
        if (string.IsNullOrWhiteSpace(_serverName)) { _status = "失败：服务器名称不能为空。"; return; }
        if (!int.TryParse(_maxPlayers, out int maxPlayers) || maxPlayers is < 1 or > 256)
        { _status = "失败：最大人数必须为 1~256。"; return; }
        int.TryParse(_coopCooldown, out int cooldown);
        int.TryParse(_newColonyProt, out int prot);
        int.TryParse(_warPrep, out int prep);
        int dirPort = int.TryParse(_dirPort, out int dp2) && dp2 is >= 1 and <= 65535 ? dp2 : ProtocolConstants.DefaultDirectoryPort;

        RoomOptionsDialog.SplitBlockedMods(_blockedMods, _scopedTargets, out var globalBans, out var scopedBans);
        var dto = new ServerLiveConfigDto
        {
            ServerName = _serverName.Trim(),
            ServerDescription = _serverDesc.Trim(),
            MaxPlayers = maxPlayers,
            ChangePassword = _changePassword,
            Password = _newPassword,
            EnableLanDiscovery = _lanDiscovery,
            AdvertiseToPublicDirectory = _advertisePublic,
            PublicAddress = _publicAddress.Trim(),
            PublicDirectoryUrl = _publicDirectoryUrl.Trim(),
            EnablePublicDirectoryHost = _enableDirHost,
            PublicDirectoryPort = dirPort,
            BlockDevMode = _blockDevMode,
            AllowPvpWar = _allowPvpWar,
            EnforceModPolicy = _enforceModPolicy,
            RequireCoreLoadOrderMatch = _requireLoadOrder,
            AutoAllowClientOptionalMods = _autoAllowOptional,
            ExemptAdminsFromBlockedMods = _exemptAdmins,
            BlockedModIds = globalBans,
            ScopedBlockedMods = scopedBans,
            ClientOptionalAllowlist = _optionalMods,
            CoopJoinRejectCooldownSeconds = Math.Clamp(cooldown, 0, 3600),
            NewColonyProtectionHours = Math.Clamp(prot, 0, 720),
            WarPrepMinutes = Math.Clamp(prep, 0, 1440),
            UpdateRequiredMods = _updateRequiredMods,
            RequiredMods = _updateRequiredMods ? _pendingRequiredMods : null
        };

        _saving = true;
        _status = "正在提交服务器配置...";
        string reqId = "cfg_set_" + Guid.NewGuid().ToString("N")[..10];
        PendingSetIds.Add(reqId);
        RimSphereRuntime.Transport.Send(new AdminCommandPacket
        {
            RequestId = reqId,
            CommandLine = "/config set " + JsonSerializer.Serialize(dto, JsonOpts)
        });
    }
}
