using System.Text.Json;
using RimSphere.Protocol;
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
    private enum Tab { Basic, Mods }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly HashSet<string> PendingGetIds = new(StringComparer.Ordinal);
    private static readonly HashSet<string> PendingSetIds = new(StringComparer.Ordinal);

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
    private bool _blockDevMode;
    private bool _enforceModPolicy = true;
    private bool _requireLoadOrder = true;
    private bool _autoAllowOptional = true;
    private bool _exemptAdmins = true;
    private string _coopCooldown = "30";
    private string _newColonyProt = "24";
    private string _warPrep = "15";

    private List<string> _blockedMods = new();
    private List<string> _optionalMods = new();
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
            _blockDevMode = dto.BlockDevMode;
            _enforceModPolicy = dto.EnforceModPolicy;
            _requireLoadOrder = dto.RequireCoreLoadOrderMatch;
            _autoAllowOptional = dto.AutoAllowClientOptionalMods;
            _exemptAdmins = dto.ExemptAdminsFromBlockedMods;
            _coopCooldown = dto.CoopJoinRejectCooldownSeconds.ToString();
            _newColonyProt = dto.NewColonyProtectionHours.ToString();
            _warPrep = dto.WarPrepMinutes.ToString();
            _blockedMods = (dto.BlockedModIds ?? []).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            _optionalMods = (dto.ClientOptionalAllowlist ?? []).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            _status = "已加载最新配置，修改后点击「保存并立即生效」。";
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
        }
    }

    public override void DoWindowContents(Rect rect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0, 0, rect.width - 90f, 32f), "服务器设置（管理员实时生效）");
        Text.Font = GameFont.Small;
        if (Widgets.ButtonText(new Rect(rect.width - 84f, 2f, 84f, 28f), "刷新"))
            RequestLoad();

        Rect tabRow = new(0, 36f, rect.width, 30f);
        if (Widgets.ButtonText(tabRow.LeftHalf().ContractedBy(2f, 0f), _tab == Tab.Basic ? "【基础与规则设置】" : "基础与规则设置"))
            _tab = Tab.Basic;
        if (Widgets.ButtonText(tabRow.RightHalf().ContractedBy(2f, 0f), _tab == Tab.Mods ? $"【模组禁用与白名单 ({_blockedMods.Count})】" : $"模组禁用与白名单 ({_blockedMods.Count})"))
            _tab = Tab.Mods;

        Rect body = new(0, 74f, rect.width, rect.height - 150f);
        if (_loading)
        {
            Widgets.Label(body, _status);
        }
        else if (_tab == Tab.Basic) DrawBasicTab(body);
        else DrawModsTab(body);

        GUI.color = _status.Contains("失败") ? new Color(1f, 0.6f, 0.6f) : new Color(0.8f, 0.92f, 1f);
        Widgets.Label(new Rect(0, rect.height - 66f, rect.width, 24f), _status.Truncate(rect.width));
        GUI.color = Color.white;

        if (Widgets.ButtonText(new Rect(0, rect.height - 38f, 110f, 36f), "关闭")) Close();
        if (!_loading && Widgets.ButtonText(new Rect(rect.width - 196f, rect.height - 38f, 196f, 36f),
                _saving ? "正在保存..." : "保存并立即生效") && !_saving)
        {
            Save();
        }
    }

    private void DrawBasicTab(Rect rect)
    {
        var list = new Listing_Standard();
        list.Begin(rect);
        _serverName = list.TextEntryLabeled("服务器名称", _serverName);
        _serverDesc = list.TextEntryLabeled("服务器介绍", _serverDesc);
        _maxPlayers = list.TextEntryLabeled("最大人数 (1-256)", _maxPlayers);
        list.CheckboxLabeled(_hasPassword ? "修改密码（当前已启用密码）" : "设置密码（当前无密码）", ref _changePassword);
        if (_changePassword)
        {
            Rect pwdRow = list.GetRect(28f);
            Widgets.Label(pwdRow.LeftPart(0.32f), "新密码（留空则清除）");
            _newPassword = GUI.PasswordField(pwdRow.RightPart(0.66f), _newPassword, '*');
        }
        list.GapLine();
        list.CheckboxLabeled("开启局域网发现 (EnableLanDiscovery)", ref _lanDiscovery);
        list.CheckboxLabeled("禁止普通玩家使用开发者模式（立即广播并锁定）", ref _blockDevMode);
        list.CheckboxLabeled("强制核对核心模组一致 (EnforceModPolicy)", ref _enforceModPolicy);
        list.CheckboxLabeled("要求核心模组加载顺序一致", ref _requireLoadOrder);
        list.CheckboxLabeled("自动放行纯 UI / 汉化 / 贴图模组", ref _autoAllowOptional);
        list.GapLine();
        _coopCooldown = list.TextEntryLabeled("共管申请被拒冷却（秒）", _coopCooldown);
        _newColonyProt = list.TextEntryLabeled("新殖民地保护期（小时）", _newColonyProt);
        _warPrep = list.TextEntryLabeled("宣战备战倒计时（分钟）", _warPrep);
        list.End();
    }

    private void DrawModsTab(Rect rect)
    {
        float y = rect.y;
        Widgets.CheckboxLabeled(new Rect(rect.x, y, rect.width * 0.48f, 24f), "强制核对核心模组", ref _enforceModPolicy);
        Widgets.CheckboxLabeled(new Rect(rect.x + rect.width * 0.50f, y, rect.width * 0.50f, 24f), "管理员豁免禁用模组检查", ref _exemptAdmins);
        y += 28f;

        GUI.color = new Color(1f, 0.72f, 0.72f);
        Widgets.Label(new Rect(rect.x, y, rect.width, 22f), "禁用客户端模组（保存后将立即踢出已启用这些模组的非豁免玩家）：");
        GUI.color = Color.white;
        y += 24f;

        if (Widgets.ButtonText(new Rect(rect.x, y, 174f, 26f), "+ 禁用神之手 (godhands)"))
            RoomOptionsDialog.AddUnique(_blockedMods, "palpha.godhands");
        if (Widgets.ButtonText(new Rect(rect.x + 180f, y, 204f, 26f), "+ 禁用角色编辑器 (CEditor)"))
            RoomOptionsDialog.AddUnique(_blockedMods, "void.charactereditor");
        if (Widgets.ButtonText(new Rect(rect.x + 390f, y, rect.width - 390f, 26f), "从本机启用模组选择..."))
            RoomOptionsDialog.OpenModPickerMenu(_blockedMods);
        y += 30f;

        Rect banRow = new(rect.x, y, rect.width, 26f);
        _banInput = Widgets.TextField(banRow.LeftPart(0.80f), _banInput);
        if (Widgets.ButtonText(banRow.RightPart(0.18f), "添加禁用") && !string.IsNullOrWhiteSpace(_banInput))
        {
            RoomOptionsDialog.AddUnique(_blockedMods, _banInput);
            _banInput = "";
        }
        y += 30f;

        float banH = Math.Max(110f, (rect.yMax - y - 106f) * 0.55f);
        RoomOptionsDialog.DrawEditableList(new Rect(rect.x, y, rect.width, banH), _blockedMods, ref _banScroll, "当前未禁用任何客户端模组。");
        y += banH + 10f;

        GUI.color = new Color(0.68f, 0.92f, 0.80f);
        Widgets.Label(new Rect(rect.x, y, rect.width, 22f), "允许客户端可选模组白名单（ClientOptionalAllowlist）：");
        GUI.color = Color.white;
        y += 24f;

        Rect allowRow = new(rect.x, y, rect.width, 26f);
        _allowInput = Widgets.TextField(allowRow.LeftPart(0.62f), _allowInput);
        if (Widgets.ButtonText(new Rect(allowRow.x + allowRow.width * 0.64f, y, allowRow.width * 0.16f, 26f), "添加允许") &&
            !string.IsNullOrWhiteSpace(_allowInput))
        {
            RoomOptionsDialog.AddUnique(_optionalMods, _allowInput);
            _allowInput = "";
        }
        if (Widgets.ButtonText(new Rect(allowRow.x + allowRow.width * 0.82f, y, allowRow.width * 0.18f, 26f), "从本机添加"))
            RoomOptionsDialog.OpenModPickerMenu(_optionalMods);
        y += 30f;

        RoomOptionsDialog.DrawEditableList(new Rect(rect.x, y, rect.width, Math.Max(80f, rect.yMax - y)), _optionalMods, ref _allowScroll, "暂无额外白名单模组。");
    }

    private void Save()
    {
        if (string.IsNullOrWhiteSpace(_serverName)) { _status = "失败：服务器名称不能为空。"; return; }
        if (!int.TryParse(_maxPlayers, out int maxPlayers) || maxPlayers is < 1 or > 256)
        { _status = "失败：最大人数必须为 1~256。"; return; }
        int.TryParse(_coopCooldown, out int cooldown);
        int.TryParse(_newColonyProt, out int prot);
        int.TryParse(_warPrep, out int prep);

        var dto = new ServerLiveConfigDto
        {
            ServerName = _serverName.Trim(),
            ServerDescription = _serverDesc.Trim(),
            MaxPlayers = maxPlayers,
            ChangePassword = _changePassword,
            Password = _newPassword,
            EnableLanDiscovery = _lanDiscovery,
            BlockDevMode = _blockDevMode,
            EnforceModPolicy = _enforceModPolicy,
            RequireCoreLoadOrderMatch = _requireLoadOrder,
            AutoAllowClientOptionalMods = _autoAllowOptional,
            ExemptAdminsFromBlockedMods = _exemptAdmins,
            BlockedModIds = _blockedMods,
            ClientOptionalAllowlist = _optionalMods,
            CoopJoinRejectCooldownSeconds = Math.Clamp(cooldown, 0, 3600),
            NewColonyProtectionHours = Math.Clamp(prot, 0, 720),
            WarPrepMinutes = Math.Clamp(prep, 0, 1440)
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
