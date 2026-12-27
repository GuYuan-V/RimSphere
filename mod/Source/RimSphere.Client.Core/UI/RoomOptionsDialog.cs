using RimSphere.Protocol;
using RimSphere.Transport;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

// All three hosting paths share the same visibility and mod-policy controls.
// Steam exposure always requires a fresh opt-in; local settings persist in server.json.
internal sealed class RoomOptionsDialog : Window
{
    private enum Tab { Basic, Mods }

    private readonly Action<string>? _started;
    private readonly bool _autoConnect, _newWorld;
    private Tab _tab = Tab.Basic;
    private string _name, _description, _port, _maxPlayers, _password, _address = "";
    private bool _lan, _steam, _blockDevMode, _enforceModPolicy, _exemptAdmins, _changePassword;
    private readonly List<string> _blockedMods;
    private readonly List<string> _optionalMods;
    private Dictionary<string, ModCatalogHelper.ModEntry>? _modLookup;
    private string _banInput = "";
    private string _allowInput = "";
    private Vector2 _banScroll, _allowScroll;

    private bool Existing => _started == null;
    public override Vector2 InitialSize => Existing ? new(580f, 344f) : new(680f, 620f);

    internal static void Host(Action<string> started, bool autoConnect = true, bool newWorld = false)
    {
        try
        {
            var options = RimSphereRuntime.ReadHostOptions();
            Find.WindowStack.Add(new RoomOptionsDialog(options, started, autoConnect, newWorld));
        }
        catch
        {
            Messages.Message("无法读取服务端设置，请检查 Server/server.json。原文件已保留。", MessageTypeDefOf.RejectInput, false);
        }
    }

    internal static void ToggleListing()
    {
        if (SteamRoomDirectory.IsAdvertising) { SteamRoomDirectory.Stop(); return; }
        if (!RimSphereRuntime.CanAdvertiseRoom) return;
        Find.WindowStack.Add(new RoomOptionsDialog(new(RimSphereRuntime.RoomName,
            RimSphereRuntime.RoomDescription, 0, RimSphereRuntime.LanVisible, null), null, true, false));
    }

    private RoomOptionsDialog(RimSphereRuntime.HostOptions options, Action<string>? started, bool autoConnect, bool newWorld)
    {
        _name = options.Name;
        _description = options.Description;
        _port = options.Port.ToString();
        _maxPlayers = options.MaxPlayers.ToString();
        _password = options.Password ?? "";
        _lan = options.Lan;
        _blockDevMode = options.BlockDevMode;
        _enforceModPolicy = options.EnforceModPolicy;
        _exemptAdmins = options.ExemptAdminsFromBlockedMods;
        _blockedMods = new List<string>(options.BlockedModIds ?? []);
        _optionalMods = new List<string>(options.ClientOptionalAllowlist ?? []);
        _started = started;
        _autoConnect = autoConnect;
        _newWorld = newWorld;
        if (Existing && PublicRoomListing.TryEndpoint(RimSphereRuntime.ConnectionAddress, out _, out _))
            _address = RimSphereRuntime.ConnectionAddress;
        _steam = Existing;
        doCloseX = true;
        closeOnAccept = false;
        absorbInputAroundWindow = true;
    }

    public override void DoWindowContents(Rect rect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0, 0, rect.width, 32f), Existing ? "在 Steam 公开服务器" : "开启服务端 — 房间与模组设置");
        Text.Font = GameFont.Small;

        if (Existing)
        {
            var list = new Listing_Standard();
            list.Begin(new Rect(0, 38f, rect.width, rect.height - 86f));
            list.GapLine();
            list.Label(_name.Truncate(rect.width));
            list.Label(_description.Truncate(rect.width));
            list.Gap(8f);
            _address = list.TextEntryLabeled("公网域名或 IP 和端口", _address);
            list.Label("例如 play.example.com:25670。其他玩家能看到名称、介绍和填写的地址。请确认该地址可以从外网连接。");
            list.End();
        }
        else
        {
            Rect tabRow = new(0, 36f, rect.width, 30f);
            if (Widgets.ButtonText(tabRow.LeftHalf().ContractedBy(2f, 0f), _tab == Tab.Basic ? "【基础房间设置】" : "基础房间设置"))
                _tab = Tab.Basic;
            if (Widgets.ButtonText(tabRow.RightHalf().ContractedBy(2f, 0f), _tab == Tab.Mods ? $"【模组管控与策略 ({_blockedMods.Count})】" : $"模组管控与策略 ({_blockedMods.Count})"))
                _tab = Tab.Mods;

            Rect body = new(0, 74f, rect.width, rect.height - 124f);
            if (_tab == Tab.Basic) DrawBasicTab(body);
            else DrawModsTab(body);
        }

        if (Widgets.ButtonText(new Rect(0, rect.height - 38f, 96f, 36f), "取消")) Close();
        if (!Existing)
        {
            if (Widgets.ButtonText(new Rect(104f, rect.height - 38f, 96f, 36f), "导出配置"))
                ServerConfigTransferDialog.OpenExport(BuildPortableConfig());
            if (Widgets.ButtonText(new Rect(206f, rect.height - 38f, 96f, 36f), "导入配置"))
                ServerConfigTransferDialog.OpenImport(ApplyImportedConfig);
        }
        if (!Widgets.ButtonText(new Rect(rect.width - 184f, rect.height - 38f, 184f, 36f),
                Existing ? "公开到 Steam" : "开启服务端")) return;
        if (_steam && !PublicRoomListing.TryEndpoint(_address, out _, out _))
        { Reject("请输入可从外网连接的域名或公网 IP，可附加端口。"); return; }
        if (Existing)
        {
            if (!RimSphereRuntime.CanAdvertiseRoom || RimSphereRuntime.RoomName != _name)
            { Reject("服务器已变更，请重新选择。"); return; }
            RimSphereRuntime.Advertise(_address);
            Close();
            return;
        }
        if (_name.Trim().Length == 0 || _name.Trim() != PublicRoomListing.Text(_name, PublicRoomListing.NameLimit))
        { Reject("请填写 1 到 48 个字符的服务器名称，不要使用尖括号。"); return; }
        if (_description.Trim() != PublicRoomListing.Text(_description, PublicRoomListing.DescriptionLimit))
        { Reject("介绍最多 160 个字符，不要使用尖括号。"); return; }
        if (!int.TryParse(_port, out int port) || port is < 1 or > 65535)
        { Reject("端口范围为 1 到 65535。"); return; }
        if (!int.TryParse(_maxPlayers, out int maxPlayers) || maxPlayers is < 1 or > 256)
        { Reject("最大人数范围为 1 到 256。"); return; }

        var choice = new RimSphereRuntime.HostOptions(
            _name.Trim(),
            _description.Trim(),
            port,
            _lan,
            _steam ? _address.Trim() : null,
            _blockDevMode,
            maxPlayers,
            _password,
            _changePassword,
            _enforceModPolicy,
            _exemptAdmins,
            _blockedMods,
            _optionalMods);
        if (!RimSphereRuntime.LaunchConfigured(out string msg, _autoConnect, _newWorld, choice))
        { Reject(msg); return; }
        Close();
        _started!(RimSphereRuntime.GetHostLocalConnectAddress());
        Messages.Message(msg, MessageTypeDefOf.NeutralEvent, false);
    }

    private void DrawBasicTab(Rect rect)
    {
        var list = new Listing_Standard();
        list.Begin(rect);
        _name = list.TextEntryLabeled("服务器名称", _name);
        _description = list.TextEntryLabeled("服务器介绍", _description);
        _port = list.TextEntryLabeled("游戏端口", _port);
        _maxPlayers = list.TextEntryLabeled("最大人数 (1-256)", _maxPlayers);
        bool hasPwd = _password.Length > 0;
        list.CheckboxLabeled(hasPwd ? "修改房间密码（当前已设置密码）" : "设置房间密码（当前无密码）", ref _changePassword);
        if (_changePassword)
        {
            Rect pwdRow = list.GetRect(28f);
            Widgets.Label(pwdRow.LeftPart(0.32f), "新密码（留空则清除）");
            _password = GUI.PasswordField(pwdRow.RightPart(0.66f), _password, '*');
        }
        list.GapLine();
        list.CheckboxLabeled("在局域网服务器列表中显示", ref _lan);
        list.CheckboxLabeled("禁止普通玩家使用开发者模式（防独立服刷物资）", ref _blockDevMode);
        list.CheckboxLabeled("强制核对核心模组一致（开启后按房主当前核心模组清单校验）", ref _enforceModPolicy);
        if (_autoConnect) list.CheckboxLabeled("在 Steam 公网列表中显示本次房间", ref _steam);
        list.Gap(8f);
        if (_steam)
        {
            _address = list.TextEntryLabeled("公网域名或 IP 和端口", _address);
            list.Label("例如 play.example.com:25670。其他玩家能看到名称、介绍和填写的地址。");
        }
        else
        {
            list.Label(_lan ? "同一局域网的玩家可以搜索到房间。外网玩家可以使用地址直连。"
                : "房间不出现在服务器列表中。知道地址的玩家仍可直连。");
        }
        list.End();
    }

    private void DrawModsTab(Rect rect)
    {
        float y = rect.y;
        Widgets.CheckboxLabeled(new Rect(rect.x, y, rect.width * 0.48f, 24f), "强制核对核心模组", ref _enforceModPolicy);
        Widgets.CheckboxLabeled(new Rect(rect.x + rect.width * 0.50f, y, rect.width * 0.50f, 24f), "管理员豁免禁用模组检查", ref _exemptAdmins);
        y += 28f;

        GUI.color = new Color(1f, 0.72f, 0.72f);
        Widgets.Label(new Rect(rect.x, y, rect.width, 22f), "禁用客户端模组（命中后拒绝启用了该模组的玩家，未安装者不受影响）：");
        GUI.color = Color.white;
        y += 24f;

        if (Widgets.ButtonText(new Rect(rect.x, y, rect.width, 26f), "打开模组选择窗口（支持搜索 / 图标 / 工坊ID / 已启用与未启用）..."))
            OpenModPicker("选择要禁用的客户端模组", isBanMode: true, _blockedMods);
        y += 30f;

        Rect banAddRow = new(rect.x, y, rect.width, 26f);
        _banInput = Widgets.TextField(banAddRow.LeftPart(0.80f), _banInput);
        if (Widgets.ButtonText(banAddRow.RightPart(0.18f), "添加禁用") && !string.IsNullOrWhiteSpace(_banInput))
        {
            AddUnique(_blockedMods, _banInput);
            _banInput = "";
        }
        TooltipHandler.TipRegion(banAddRow, "可输入 PackageId 或 Steam 创意工坊数字 ID（本机已安装时自动解析为 PackageId）");
        y += 30f;

        _modLookup ??= ModCatalogHelper.BuildLookupByPackageId();
        float listH = Math.Max(110f, (rect.yMax - y - 106f) * 0.55f);
        DrawEditableList(new Rect(rect.x, y, rect.width, listH), _blockedMods, ref _banScroll, "当前未禁用任何客户端模组。", _modLookup);
        y += listH + 10f;

        GUI.color = new Color(0.68f, 0.92f, 0.80f);
        Widgets.Label(new Rect(rect.x, y, rect.width, 22f), "允许客户端可选模组白名单（纯 UI/汉化/镜头等允许与服务端不同）：");
        GUI.color = Color.white;
        y += 24f;

        Rect allowAddRow = new(rect.x, y, rect.width, 26f);
        _allowInput = Widgets.TextField(allowAddRow.LeftPart(0.56f), _allowInput);
        if (Widgets.ButtonText(new Rect(allowAddRow.x + allowAddRow.width * 0.58f, y, allowAddRow.width * 0.16f, 26f), "添加允许") &&
            !string.IsNullOrWhiteSpace(_allowInput))
        {
            AddUnique(_optionalMods, _allowInput);
            _allowInput = "";
        }
        if (Widgets.ButtonText(new Rect(allowAddRow.x + allowAddRow.width * 0.76f, y, allowAddRow.width * 0.24f, 26f), "打开选择窗口..."))
            OpenModPicker("选择允许客户端可选模组", isBanMode: false, _optionalMods);
        y += 30f;

        float allowH = Math.Max(90f, rect.yMax - y);
        DrawEditableList(new Rect(rect.x, y, rect.width, allowH), _optionalMods, ref _allowScroll, "暂无额外白名单模组。", _modLookup);
    }

    private ServerConfigExport.PortableServerConfig BuildPortableConfig()
    {
        int port = int.TryParse(_port, out int p) && p is >= 1 and <= 65535 ? p : ProtocolConstants.DefaultPort;
        int maxPlayers = int.TryParse(_maxPlayers, out int mp) && mp is >= 1 and <= 256 ? mp : 32;
        return new ServerConfigExport.PortableServerConfig
        {
            ServerName = string.IsNullOrWhiteSpace(_name) ? "星环共境" : _name.Trim(),
            ServerDescription = _description.Trim(),
            BindAddress = string.IsNullOrWhiteSpace(RimSphereRuntime.LocalServerBindAddress) ? "0.0.0.0" : RimSphereRuntime.LocalServerBindAddress,
            Port = port,
            MaxPlayers = maxPlayers,
            Password = _password,
            EnableLanDiscovery = _lan,
            BlockDevMode = _blockDevMode,
            EnforceModPolicy = _enforceModPolicy,
            ModPolicy = new ModPolicyConfig
            {
                ExemptAdminsFromBlockedMods = _exemptAdmins,
                BlockedModIds = new HashSet<string>(_blockedMods, StringComparer.OrdinalIgnoreCase),
                ClientOptionalAllowlist = new HashSet<string>(_optionalMods, StringComparer.OrdinalIgnoreCase)
            }
        };
    }

    private void ApplyImportedConfig(ServerConfigExport.PortableServerConfig cfg)
    {
        _name = cfg.ServerName;
        _description = cfg.ServerDescription;
        _port = cfg.Port.ToString();
        _maxPlayers = cfg.MaxPlayers.ToString();
        if (!string.IsNullOrEmpty(cfg.Password))
        {
            _password = cfg.Password;
            _changePassword = true;
        }
        _lan = cfg.EnableLanDiscovery;
        _blockDevMode = cfg.BlockDevMode;
        _enforceModPolicy = cfg.EnforceModPolicy;
        _exemptAdmins = cfg.ModPolicy.ExemptAdminsFromBlockedMods;
        _blockedMods.Clear();
        _blockedMods.AddRange(cfg.ModPolicy.BlockedModIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        _optionalMods.Clear();
        _optionalMods.AddRange(cfg.ModPolicy.ClientOptionalAllowlist.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
    }

    internal static void AddUnique(List<string> target, string rawId)
    {
        string id = ModCatalogHelper.ResolveInput(rawId);
        if (id.Length == 0) return;
        if (!target.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)))
        {
            target.Add(id);
            target.Sort(StringComparer.OrdinalIgnoreCase);
        }
    }

    internal static void OpenModPicker(string title, bool isBanMode, List<string> target, Action? onChanged = null) =>
        Find.WindowStack?.Add(new ModPickerDialog(title, isBanMode, target, onChanged));

    internal static void DrawEditableList(
        Rect area,
        List<string> items,
        ref Vector2 scroll,
        string emptyText,
        Dictionary<string, ModCatalogHelper.ModEntry>? lookup = null)
    {
        Widgets.DrawMenuSection(area);
        Rect inner = area.ContractedBy(4f);
        if (items.Count == 0)
        {
            GUI.color = new Color(0.75f, 0.78f, 0.82f);
            Widgets.Label(inner, emptyText);
            GUI.color = Color.white;
            return;
        }
        const float rowH = 30f;
        Rect view = new(0, 0, inner.width - 16f, Math.Max(inner.height, items.Count * rowH));
        Widgets.BeginScrollView(inner, ref scroll, view);
        int first = Math.Max(0, (int)MathF.Floor((scroll.y - rowH) / rowH));
        int last = Math.Min(items.Count - 1, (int)MathF.Ceiling((scroll.y + inner.height + rowH) / rowH));
        for (int i = first; i <= last; i++)
        {
            string pkg = items[i];
            Rect row = new(0, i * rowH, view.width, rowH - 2f);
            if (i % 2 == 0) Widgets.DrawBoxSolid(row, new Color(0.14f, 0.16f, 0.20f, 0.35f));

            ModCatalogHelper.ModEntry? entry = null;
            lookup?.TryGetValue(pkg, out entry);

            Rect iconRect = new(row.x + 2f, row.y + 2f, 24f, 24f);
            ModCatalogHelper.DrawIconBox(iconRect, entry?.Meta, pkg, entry?.Name ?? pkg);

            float textX = iconRect.xMax + 6f;
            float textW = row.width - textX - 66f;
            Text.Anchor = TextAnchor.MiddleLeft;
            string line = entry != null
                ? $"{entry.Name} ({pkg}){(entry.WorkshopId > 0 ? $" [工坊:{entry.WorkshopId}]" : "")}"
                : $"{pkg} [本机未安装]";
            GUI.color = entry != null ? Color.white : new Color(0.78f, 0.80f, 0.84f);
            Widgets.Label(new Rect(textX, row.y, textW, row.height), line.Truncate(textW));
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;

            if (lookup != null && Mouse.IsOver(row))
                TooltipHandler.TipRegion(row, ModCatalogHelper.BuildTooltipForId(pkg, lookup));

            if (Widgets.ButtonText(new Rect(row.xMax - 60f, row.y + 2f, 58f, row.height - 4f), "移除"))
            {
                items.RemoveAt(i);
                break;
            }
        }
        Widgets.EndScrollView();
    }

    private static void Reject(string message) => Messages.Message(message, MessageTypeDefOf.RejectInput, false);
}

internal sealed class RoomPasswordDialog(string name, Action<string> connect) : Window
{
    private string _password = "";
    public override Vector2 InitialSize => new(464f, 182f);
    public override void DoWindowContents(Rect rect)
    {
        Widgets.Label(new Rect(0, 0, rect.width, 30f), $"进入「{name}」需要房间密码".Truncate(rect.width));
        _password = GUI.PasswordField(new Rect(0, 36f, rect.width, 32f), _password, '*');
        if (Widgets.ButtonText(new Rect(0, 88f, 120f, 34f), "取消")) Close();
        if (Widgets.ButtonText(new Rect(rect.width - 144f, 88f, 144f, 34f), "连接") && _password.Length > 0)
        {
            Close();
            connect(_password);
        }
    }
}
