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
    private bool _lan, _steam, _blockDevMode, _allowPvpWar = true, _enforceModPolicy, _exemptAdmins, _changePassword;
    private bool _advertisePublic, _enableDirHost;
    private string _publicAddress = "", _publicDirectoryUrl = "", _dirPort = ProtocolConstants.DefaultDirectoryPort.ToString();
    private Vector2 _basicScroll;
    private float _basicContentH = 560f;
    private readonly List<string> _blockedMods;
    private readonly Dictionary<string, HashSet<string>> _scopedTargets = new(StringComparer.OrdinalIgnoreCase);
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
            Messages.Message(RimText.Get("无法读取服务端设置，请检查 Server/server.json。原文件已保留。"), MessageTypeDefOf.RejectInput, false);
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
        _advertisePublic = options.AdvertiseToPublicDirectory;
        _publicAddress = options.PublicAddress ?? "";
        _publicDirectoryUrl = options.PublicDirectoryUrl ?? "";
        _enableDirHost = options.EnablePublicDirectoryHost;
        _dirPort = (options.PublicDirectoryPort is >= 1 and <= 65535 ? options.PublicDirectoryPort : ProtocolConstants.DefaultDirectoryPort).ToString();
        _blockDevMode = options.BlockDevMode;
        _allowPvpWar = options.AllowPvpWar;
        _enforceModPolicy = options.EnforceModPolicy;
        _exemptAdmins = options.ExemptAdminsFromBlockedMods;
        _blockedMods = new List<string>(options.BlockedModIds ?? []);
        if (options.ScopedBlockedMods != null)
        {
            foreach (var (pkg, players) in ModPolicyConfig.NormalizeScopedBlockedMods(options.ScopedBlockedMods))
            {
                _scopedTargets[pkg] = players;
                if (!_blockedMods.Any(x => string.Equals(x, pkg, StringComparison.OrdinalIgnoreCase)))
                    _blockedMods.Add(pkg);
            }
            _blockedMods.Sort(StringComparer.OrdinalIgnoreCase);
        }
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
        Widgets.Label(new Rect(0, 0, rect.width, 32f), Existing ? RimText.Get("在 Steam 公开服务器") : RimText.Get("开启服务端"));
        Text.Font = GameFont.Small;

        if (Existing)
        {
            var list = new Listing_Standard();
            list.Begin(new Rect(0, 38f, rect.width, rect.height - 86f));
            list.GapLine();
            list.Label(_name.Truncate(rect.width));
            list.Label(_description.Truncate(rect.width));
            list.Gap(8f);
            _address = list.TextEntryLabeled(RimText.Get("公网域名或 IP 和端口"), _address);
            list.Label(RimText.Get("例如 play.example.com:25670。请确认该地址可从外网连接。"));
            list.End();
        }
        else
        {
            Rect tabRow = new(0, 36f, rect.width, 30f);
            if (Widgets.ButtonText(tabRow.LeftHalf().ContractedBy(2f, 0f), _tab == Tab.Basic ? RimText.Get("【基础设置】") : RimText.Get("基础设置")))
                _tab = Tab.Basic;
            if (Widgets.ButtonText(tabRow.RightHalf().ContractedBy(2f, 0f), _tab == Tab.Mods ? string.Format(RimText.Get("【模组管理 ({0})】"), _blockedMods.Count) : string.Format(RimText.Get("模组管理 ({0})"), _blockedMods.Count)))
                _tab = Tab.Mods;

            Rect body = new(0, 74f, rect.width, rect.height - 124f);
            if (_tab == Tab.Basic) DrawBasicTab(body);
            else DrawModsTab(body);
        }

        if (Widgets.ButtonText(new Rect(0, rect.height - 38f, 96f, 36f), RimText.Get("取消"))) Close();
        if (!Existing)
        {
            if (Widgets.ButtonText(new Rect(104f, rect.height - 38f, 96f, 36f), RimText.Get("导出配置")))
                ServerConfigTransferDialog.OpenExport(BuildPortableConfig());
            if (Widgets.ButtonText(new Rect(206f, rect.height - 38f, 96f, 36f), RimText.Get("导入配置")))
                ServerConfigTransferDialog.OpenImport(ApplyImportedConfig);
        }
        if (!Widgets.ButtonText(new Rect(rect.width - 184f, rect.height - 38f, 184f, 36f),
                Existing ? RimText.Get("公开到 Steam") : RimText.Get("开启服务端"))) return;
        if (_steam && !PublicRoomListing.TryEndpoint(_address, out _, out _))
        { Reject(RimText.Get("请输入可从外网连接的域名或公网 IP，可附加端口。")); return; }
        if (Existing)
        {
            if (!RimSphereRuntime.CanAdvertiseRoom || RimSphereRuntime.RoomName != _name)
            { Reject(RimText.Get("服务器已变更，请重新选择。")); return; }
            RimSphereRuntime.Advertise(_address);
            Close();
            return;
        }
        if (_name.Trim().Length == 0 || _name.Trim() != PublicRoomListing.Text(_name, PublicRoomListing.NameLimit))
        { Reject(RimText.Get("请填写 1 到 48 个字符的服务器名称，不要使用尖括号。")); return; }
        if (_description.Trim() != PublicRoomListing.Text(_description, PublicRoomListing.DescriptionLimit))
        { Reject(RimText.Get("介绍最多 160 个字符，不要使用尖括号。")); return; }
        if (!int.TryParse(_port, out int port) || port is < 1 or > 65535)
        { Reject(RimText.Get("端口范围为 1 到 65535。")); return; }
        if (!int.TryParse(_maxPlayers, out int maxPlayers) || maxPlayers is < 1 or > 256)
        { Reject(RimText.Get("最大人数范围为 1 到 256。")); return; }
        if (!int.TryParse(_dirPort, out int dirPort) || dirPort is < 1 or > 65535)
        { Reject(RimText.Get("目录服务端口范围为 1 到 65535。")); return; }
        if (_enableDirHost && dirPort == port)
        { Reject(RimText.Get("目录服务端口不能与游戏端口相同。")); return; }

        SplitBlockedMods(_blockedMods, _scopedTargets, out var globalBans, out var scopedBans);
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
            globalBans,
            _optionalMods,
            scopedBans,
            _advertisePublic,
            _publicAddress.Trim(),
            _publicDirectoryUrl.Trim(),
            _enableDirHost,
            dirPort,
            _allowPvpWar);
        if (!RimSphereRuntime.LaunchConfigured(out string msg, _autoConnect, _newWorld, choice))
        { Reject(msg); return; }
        Close();
        _started!(RimSphereRuntime.GetHostLocalConnectAddress());
        Messages.Message(msg, MessageTypeDefOf.NeutralEvent, false);
    }

    private void DrawBasicTab(Rect rect)
    {
        Rect view = new(0, 0, rect.width - 18f, Math.Max(rect.height, _basicContentH));
        Widgets.BeginScrollView(rect, ref _basicScroll, view);
        var list = new Listing_Standard();
        list.Begin(view);
        _name = list.TextEntryLabeled(RimText.Get("服务器名称"), _name);
        _description = list.TextEntryLabeled(RimText.Get("服务器介绍"), _description);
        _port = list.TextEntryLabeled(RimText.Get("游戏端口"), _port);
        _maxPlayers = list.TextEntryLabeled(RimText.Get("最大人数"), _maxPlayers);
        bool hasPwd = _password.Length > 0;
        list.CheckboxLabeled(hasPwd ? RimText.Get("修改密码（当前已设置）") : RimText.Get("设置密码"), ref _changePassword);
        if (_changePassword)
        {
            Rect pwdRow = list.GetRect(28f);
            Widgets.Label(pwdRow.LeftPart(0.32f), RimText.Get("新密码（留空清除）"));
            _password = GUI.PasswordField(pwdRow.RightPart(0.66f), _password, '*');
        }
        list.GapLine();
        list.CheckboxLabeled(RimText.Get("局域网发现"), ref _lan);
        list.CheckboxLabeled(RimText.Get("公开到公网服务器列表"), ref _advertisePublic);
        _publicAddress = list.TextEntryLabeled(RimText.Get("公网地址"), _publicAddress);
        _publicDirectoryUrl = list.TextEntryLabeled(RimText.Get("公网目录地址"), _publicDirectoryUrl);
        list.CheckboxLabeled(RimText.Get("本机同时运行目录服务"), ref _enableDirHost);
        _dirPort = list.TextEntryLabeled(RimText.Get("目录服务端口"), _dirPort);
        list.GapLine();
        list.CheckboxLabeled(RimText.Get("禁止普通玩家使用开发者模式"), ref _blockDevMode);
        list.CheckboxLabeled(RimText.Get("全局敌对模式（允许玩家间互相进攻）"), ref _allowPvpWar);
        list.CheckboxLabeled(RimText.Get("核对核心模组一致"), ref _enforceModPolicy);
        if (_autoConnect) list.CheckboxLabeled(RimText.Get("在 Steam 公开列表显示"), ref _steam);
        list.Gap(8f);
        if (_steam)
        {
            _address = list.TextEntryLabeled(RimText.Get("公网域名或 IP 和端口"), _address);
            list.Label(RimText.Get("例如 play.example.com:25670。其他玩家能看到名称、介绍和填写的地址。"));
        }
        else
        {
            list.Label(_lan ? RimText.Get("同一局域网的玩家可以搜索到房间。外网玩家可以使用地址直连。")
                : RimText.Get("房间不出现在局域网列表中。知道地址的玩家仍可直连。"));
        }
        _basicContentH = list.CurHeight + 16f;
        list.End();
        Widgets.EndScrollView();
    }

    private void DrawModsTab(Rect rect)
    {
        float y = rect.y;
        Widgets.CheckboxLabeled(new Rect(rect.x, y, rect.width * 0.48f, 24f), RimText.Get("核对核心模组"), ref _enforceModPolicy);
        Widgets.CheckboxLabeled(new Rect(rect.x + rect.width * 0.50f, y, rect.width * 0.50f, 24f), RimText.Get("管理员豁免禁用检查"), ref _exemptAdmins);
        y += 28f;

        GUI.color = new Color(1f, 0.72f, 0.72f);
        Widgets.Label(new Rect(rect.x, y, rect.width, 22f), RimText.Get("禁用模组"));
        GUI.color = Color.white;
        y += 24f;

        if (Widgets.ButtonText(new Rect(rect.x, y, rect.width, 26f), RimText.Get("选择模组...")))
            OpenModPicker(RimText.Get("选择禁用模组"), isBanMode: true, _blockedMods);
        y += 30f;

        Rect banAddRow = new(rect.x, y, rect.width, 26f);
        _banInput = Widgets.TextField(banAddRow.LeftPart(0.80f), _banInput);
        if (Widgets.ButtonText(banAddRow.RightPart(0.18f), RimText.Get("添加")) && !string.IsNullOrWhiteSpace(_banInput))
        {
            AddUnique(_blockedMods, _banInput);
            _banInput = "";
        }
        TooltipHandler.TipRegion(banAddRow, RimText.Get("输入 PackageId 或工坊 ID"));
        y += 30f;

        _modLookup ??= ModCatalogHelper.BuildLookupByPackageId();
        float listH = Math.Max(110f, (rect.yMax - y - 106f) * 0.55f);
        DrawScopedBlockedList(new Rect(rect.x, y, rect.width, listH), _blockedMods, _scopedTargets, ref _banScroll,
            RimText.Get("暂无禁用模组。"), _modLookup, MergeKnownPlayers(null));
        y += listH + 10f;

        GUI.color = new Color(0.68f, 0.92f, 0.80f);
        Widgets.Label(new Rect(rect.x, y, rect.width, 22f), RimText.Get("允许的可选模组"));
        GUI.color = Color.white;
        y += 24f;

        Rect allowAddRow = new(rect.x, y, rect.width, 26f);
        _allowInput = Widgets.TextField(allowAddRow.LeftPart(0.56f), _allowInput);
        if (Widgets.ButtonText(new Rect(allowAddRow.x + allowAddRow.width * 0.58f, y, allowAddRow.width * 0.16f, 26f), RimText.Get("添加")) &&
            !string.IsNullOrWhiteSpace(_allowInput))
        {
            AddUnique(_optionalMods, _allowInput);
            _allowInput = "";
        }
        if (Widgets.ButtonText(new Rect(allowAddRow.x + allowAddRow.width * 0.76f, y, allowAddRow.width * 0.24f, 26f), RimText.Get("选择模组...")))
            OpenModPicker(RimText.Get("选择允许的可选模组"), isBanMode: false, _optionalMods);
        y += 30f;

        float allowH = Math.Max(90f, rect.yMax - y);
        DrawEditableList(new Rect(rect.x, y, rect.width, allowH), _optionalMods, ref _allowScroll, RimText.Get("暂无额外允许的模组。"), _modLookup);
    }

    private ServerConfigExport.PortableServerConfig BuildPortableConfig()
    {
        int port = int.TryParse(_port, out int p) && p is >= 1 and <= 65535 ? p : ProtocolConstants.DefaultPort;
        int maxPlayers = int.TryParse(_maxPlayers, out int mp) && mp is >= 1 and <= 256 ? mp : 32;
        SplitBlockedMods(_blockedMods, _scopedTargets, out var globalBans, out var scopedBans);
        return new ServerConfigExport.PortableServerConfig
        {
            ServerName = string.IsNullOrWhiteSpace(_name) ? RimText.Get("星环共境") : _name.Trim(),
            ServerDescription = _description.Trim(),
            BindAddress = string.IsNullOrWhiteSpace(RimSphereRuntime.LocalServerBindAddress) ? "0.0.0.0" : RimSphereRuntime.LocalServerBindAddress,
            Port = port,
            MaxPlayers = maxPlayers,
            Password = _password,
            EnableLanDiscovery = _lan,
            AdvertiseToPublicDirectory = _advertisePublic,
            PublicAddress = _publicAddress.Trim(),
            PublicDirectoryUrl = _publicDirectoryUrl.Trim(),
            EnablePublicDirectoryHost = _enableDirHost,
            PublicDirectoryPort = int.TryParse(_dirPort, out int dp) && dp is >= 1 and <= 65535 ? dp : ProtocolConstants.DefaultDirectoryPort,
            BlockDevMode = _blockDevMode,
            AllowPvpWar = _allowPvpWar,
            EnforceModPolicy = _enforceModPolicy,
            ModPolicy = new ModPolicyConfig
            {
                ExemptAdminsFromBlockedMods = _exemptAdmins,
                BlockedModIds = new HashSet<string>(globalBans, StringComparer.OrdinalIgnoreCase),
                ScopedBlockedMods = ModPolicyConfig.NormalizeScopedBlockedMods(scopedBans),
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
        _advertisePublic = cfg.AdvertiseToPublicDirectory;
        _publicAddress = cfg.PublicAddress ?? "";
        _publicDirectoryUrl = cfg.PublicDirectoryUrl ?? "";
        _enableDirHost = cfg.EnablePublicDirectoryHost;
        _dirPort = (cfg.PublicDirectoryPort is >= 1 and <= 65535 ? cfg.PublicDirectoryPort : ProtocolConstants.DefaultDirectoryPort).ToString();
        _blockDevMode = cfg.BlockDevMode;
        _allowPvpWar = cfg.AllowPvpWar;
        _enforceModPolicy = cfg.EnforceModPolicy;
        _exemptAdmins = cfg.ModPolicy.ExemptAdminsFromBlockedMods;
        _blockedMods.Clear();
        _scopedTargets.Clear();
        _blockedMods.AddRange(cfg.ModPolicy.BlockedModIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        foreach (var (pkg, players) in ModPolicyConfig.NormalizeScopedBlockedMods(cfg.ModPolicy.ScopedBlockedMods, cfg.ModPolicy.BlockedModIds))
        {
            _scopedTargets[pkg] = players;
            if (!_blockedMods.Any(x => string.Equals(x, pkg, StringComparison.OrdinalIgnoreCase)))
                _blockedMods.Add(pkg);
        }
        _blockedMods.Sort(StringComparer.OrdinalIgnoreCase);
        _optionalMods.Clear();
        _optionalMods.AddRange(cfg.ModPolicy.ClientOptionalAllowlist.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
    }

    internal static void SplitBlockedMods(
        List<string> combined,
        Dictionary<string, HashSet<string>> scopedTargets,
        out List<string> globalBans,
        out Dictionary<string, List<string>> scopedBans)
    {
        globalBans = new List<string>();
        scopedBans = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in combined)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string pkg = raw.Trim().ToLowerInvariant();
            if (scopedTargets.TryGetValue(pkg, out var targets) && targets is { Count: > 0 })
                scopedBans[pkg] = targets.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
            else
                globalBans.Add(pkg);
        }
        globalBans = globalBans.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static List<KnownPlayerRefDto> MergeKnownPlayers(IReadOnlyList<KnownPlayerRefDto>? serverKnown)
    {
        var map = new Dictionary<string, KnownPlayerRefDto>(StringComparer.OrdinalIgnoreCase);
        if (serverKnown != null)
        {
            foreach (var p in serverKnown)
            {
                if (string.IsNullOrWhiteSpace(p.PlayerId)) continue;
                map[p.PlayerId] = new KnownPlayerRefDto
                {
                    PlayerId = p.PlayerId,
                    DisplayName = string.IsNullOrWhiteSpace(p.DisplayName) ? p.PlayerId : p.DisplayName,
                    Online = p.Online
                };
            }
        }
        foreach (var p in RimSphereRuntime.Players)
        {
            if (string.IsNullOrWhiteSpace(p.PlayerId)) continue;
            map[p.PlayerId] = new KnownPlayerRefDto
            {
                PlayerId = p.PlayerId,
                DisplayName = string.IsNullOrWhiteSpace(p.DisplayName) ? p.PlayerId : p.DisplayName,
                Online = p.Online
            };
        }
        return map.Values
            .OrderByDescending(p => p.Online)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static void DrawScopedBlockedList(
        Rect area,
        List<string> items,
        Dictionary<string, HashSet<string>> scopedTargets,
        ref Vector2 scroll,
        string emptyText,
        Dictionary<string, ModCatalogHelper.ModEntry>? lookup,
        List<KnownPlayerRefDto> knownPlayers)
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

            bool isScoped = scopedTargets.TryGetValue(pkg, out var targets) && targets is { Count: > 0 };
            const float scopeW = 92f;
            const float removeW = 58f;
            float textX = iconRect.xMax + 6f;
            float textW = Math.Max(40f, row.width - textX - scopeW - removeW - 12f);
            Text.Anchor = TextAnchor.MiddleLeft;
            string line = entry != null
                ? $"{entry.Name} ({pkg}){(entry.WorkshopId > 0 ? string.Format(RimText.Get(" [工坊:{0}]"), entry.WorkshopId) : "")}"
                : string.Format(RimText.Get("{0} [本机未安装]"), pkg);
            GUI.color = entry != null ? Color.white : new Color(0.78f, 0.80f, 0.84f);
            Rect labelRect = new(textX, row.y, textW, row.height);
            Widgets.Label(labelRect, line.Truncate(textW));
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;

            if (lookup != null && Mouse.IsOver(labelRect))
                TooltipHandler.TipRegion(labelRect, ModCatalogHelper.BuildTooltipForId(pkg, lookup));

            Rect scopeRect = new(row.xMax - removeW - scopeW - 6f, row.y + 2f, scopeW, row.height - 4f);
            if (isScoped) GUI.color = new Color(1f, 0.86f, 0.56f);
            string scopeText = isScoped ? string.Format(RimText.Get("指定 {0} 人"), targets!.Count) : RimText.Get("全部玩家");
            if (Widgets.ButtonText(scopeRect, scopeText))
            {
                string title = entry != null ? $"{entry.Name} ({pkg})" : pkg;
                Find.WindowStack?.Add(new ModScopePlayerDialog(title, pkg, scopedTargets, knownPlayers));
            }
            GUI.color = Color.white;
            if (Mouse.IsOver(scopeRect))
            {
                string tip = isScoped
                    ? RimText.Get("仅对以下玩家禁用：\n") + string.Join("\n", targets!.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    : RimText.Get("对所有非豁免玩家禁用。点击可切换为指定玩家。");
                TooltipHandler.TipRegion(scopeRect, tip);
            }

            if (Widgets.ButtonText(new Rect(row.xMax - removeW, row.y + 2f, removeW, row.height - 4f), RimText.Get("移除")))
            {
                scopedTargets.Remove(pkg);
                items.RemoveAt(i);
                break;
            }
        }
        Widgets.EndScrollView();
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
                ? $"{entry.Name} ({pkg}){(entry.WorkshopId > 0 ? string.Format(RimText.Get(" [工坊:{0}]"), entry.WorkshopId) : "")}"
                : string.Format(RimText.Get("{0} [本机未安装]"), pkg);
            GUI.color = entry != null ? Color.white : new Color(0.78f, 0.80f, 0.84f);
            Widgets.Label(new Rect(textX, row.y, textW, row.height), line.Truncate(textW));
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;

            if (lookup != null && Mouse.IsOver(row))
                TooltipHandler.TipRegion(row, ModCatalogHelper.BuildTooltipForId(pkg, lookup));

            if (Widgets.ButtonText(new Rect(row.xMax - 60f, row.y + 2f, 58f, row.height - 4f), RimText.Get("移除")))
            {
                items.RemoveAt(i);
                break;
            }
        }
        Widgets.EndScrollView();
    }

    private static void Reject(string message) => Messages.Message(message, MessageTypeDefOf.RejectInput, false);
}

internal sealed class ModScopePlayerDialog : Window
{
    private readonly string _title;
    private readonly string _packageId;
    private readonly Dictionary<string, HashSet<string>> _store;
    private readonly List<KnownPlayerRefDto> _players;
    private readonly HashSet<string> _selected;
    private bool _onlySelected;
    private string _manualId = "";
    private Vector2 _scroll;

    public override Vector2 InitialSize => new(520f, 480f);

    public ModScopePlayerDialog(
        string title,
        string packageId,
        Dictionary<string, HashSet<string>> store,
        List<KnownPlayerRefDto> knownPlayers)
    {
        _title = title;
        _packageId = packageId.Trim().ToLowerInvariant();
        _store = store;
        _onlySelected = store.TryGetValue(_packageId, out var existing) && existing is { Count: > 0 };
        _selected = _onlySelected
            ? new HashSet<string>(existing!, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var merged = new Dictionary<string, KnownPlayerRefDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in knownPlayers)
            if (!string.IsNullOrWhiteSpace(p.PlayerId)) merged[p.PlayerId] = p;
        foreach (var sid in _selected)
        {
            if (!merged.ContainsKey(sid))
                merged[sid] = new KnownPlayerRefDto { PlayerId = sid, DisplayName = sid, Online = false };
        }
        _players = merged.Values
            .OrderByDescending(p => p.Online)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        doCloseX = true;
        absorbInputAroundWindow = true;
    }

    public override void DoWindowContents(Rect rect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0, 0, rect.width, 32f), (RimText.Get("禁用范围 · ") + _title).Truncate(rect.width));
        Text.Font = GameFont.Small;

        Rect modeRow = new(0, 38f, rect.width, 28f);
        if (Widgets.ButtonText(modeRow.LeftHalf().ContractedBy(2f, 0f), !_onlySelected ? RimText.Get("【全部非豁免玩家】") : RimText.Get("全部非豁免玩家")))
            _onlySelected = false;
        if (Widgets.ButtonText(modeRow.RightHalf().ContractedBy(2f, 0f), _onlySelected ? string.Format(RimText.Get("【仅指定玩家 ({0})】"), _selected.Count) : string.Format(RimText.Get("仅指定玩家 ({0})"), _selected.Count)))
            _onlySelected = true;

        Rect body = new(0, 74f, rect.width, rect.height - 122f);
        if (!_onlySelected)
        {
            Widgets.DrawMenuSection(body);
            GUI.color = new Color(0.84f, 0.88f, 0.94f);
            Widgets.Label(body.ContractedBy(14f), RimText.Get("当前设置为「对全部非豁免玩家禁用」。\n\n开启「管理员豁免禁用检查」时，管理员不受此禁用影响。\n切换到「仅指定玩家」后，可勾选特定玩家（如玩家 1、2、3），其他玩家仍可正常使用此模组。"));
            GUI.color = Color.white;
        }
        else
        {
            Rect addRow = new(body.x, body.y, body.width, 26f);
            _manualId = Widgets.TextField(addRow.LeftPart(0.76f), _manualId);
            if (Widgets.ButtonText(addRow.RightPart(0.22f), RimText.Get("添加玩家ID")) && !string.IsNullOrWhiteSpace(_manualId))
            {
                string id = _manualId.Trim();
                _selected.Add(id);
                if (!_players.Any(p => string.Equals(p.PlayerId, id, StringComparison.OrdinalIgnoreCase)))
                    _players.Insert(0, new KnownPlayerRefDto { PlayerId = id, DisplayName = id, Online = false });
                _manualId = "";
            }
            TooltipHandler.TipRegion(addRow, RimText.Get("输入 PlayerId 或 17 位 Steam64 ID"));

            Rect listBox = new(body.x, body.y + 34f, body.width, body.height - 34f);
            Widgets.DrawMenuSection(listBox);
            Rect inner = listBox.ContractedBy(6f);
            if (_players.Count == 0)
            {
                Widgets.Label(inner, RimText.Get("暂无已知玩家记录，可在上方手动输入 PlayerId 或 Steam64 ID。"));
            }
            else
            {
                Rect view = new(0, 0, inner.width - 16f, Math.Max(inner.height, _players.Count * 28f));
                Widgets.BeginScrollView(inner, ref _scroll, view);
                for (int i = 0; i < _players.Count; i++)
                {
                    var p = _players[i];
                    bool check = _selected.Contains(p.PlayerId);
                    bool next = check;
                    string label = string.Equals(p.DisplayName, p.PlayerId, StringComparison.OrdinalIgnoreCase)
                        ? p.PlayerId
                        : $"{p.DisplayName}（{p.PlayerId}）";
                    if (p.Online) label += RimText.Get(" [在线]");
                    Widgets.CheckboxLabeled(new Rect(4f, i * 28f, view.width - 8f, 24f), label.Truncate(view.width - 36f), ref next);
                    if (next != check)
                    {
                        if (next) _selected.Add(p.PlayerId);
                        else _selected.Remove(p.PlayerId);
                    }
                }
                Widgets.EndScrollView();
            }
        }

        if (Widgets.ButtonText(new Rect(0, rect.yMax - 36f, 96f, 36f), RimText.Get("取消"))) Close();
        if (Widgets.ButtonText(new Rect(rect.xMax - 120f, rect.yMax - 36f, 120f, 36f), RimText.Get("确定")))
        {
            if (_onlySelected)
            {
                if (_selected.Count == 0)
                {
                    Messages.Message(RimText.Get("请至少选择或添加 1 名玩家，或切换为「全部非豁免玩家」。"), MessageTypeDefOf.RejectInput, false);
                    return;
                }
                _store[_packageId] = new HashSet<string>(_selected, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                _store.Remove(_packageId);
            }
            Close();
        }
    }
}

internal sealed class RoomPasswordDialog(string name, Action<string> connect) : Window
{
    private string _password = "";
    public override Vector2 InitialSize => new(464f, 182f);
    public override void DoWindowContents(Rect rect)
    {
        Widgets.Label(new Rect(0, 0, rect.width, 30f), string.Format(RimText.Get("进入「{0}」需要房间密码"), name).Truncate(rect.width));
        _password = GUI.PasswordField(new Rect(0, 36f, rect.width, 32f), _password, '*');
        if (Widgets.ButtonText(new Rect(0, 88f, 120f, 34f), RimText.Get("取消"))) Close();
        if (Widgets.ButtonText(new Rect(rect.width - 144f, 88f, 144f, 34f), RimText.Get("连接")) && _password.Length > 0)
        {
            Close();
            connect(_password);
        }
    }
}
