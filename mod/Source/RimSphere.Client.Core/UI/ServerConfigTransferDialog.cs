using System.Diagnostics;
using System.Text;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

internal sealed class ServerConfigTransferDialog : Window
{
    private readonly bool _isExport;
    private readonly ServerConfigExport.PortableServerConfig _exportBase;
    private readonly Action<ServerConfigExport.PortableServerConfig>? _onImported;

    private string _filePath;
    private string _bindAddress;
    private string _portText;
    private bool _includeRequiredMods = true;
    private bool _includeWorldParams;
    private bool _includeMyAdminId;
    private bool _includePassword;
    private readonly bool _hasWorld;
    private readonly bool _hasMyId;
    private readonly int _activeCoreModCount;
    private string _status = string.Empty;

    public override Vector2 InitialSize => new(660f, _isExport ? 510f : 330f);

    internal static string GetDefaultExportPath()
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(desktop))
                return Path.Combine(desktop, "RimSphere_ServerConfig", "server.json");
        }
        catch { }
        return Path.Combine(GenFilePaths.ConfigFolderPath, "RimSphere", "Exports", "server.json");
    }

    internal static void OpenExport(ServerConfigExport.PortableServerConfig baseConfig) =>
        Find.WindowStack?.Add(new ServerConfigTransferDialog(isExport: true, baseConfig, null));

    internal static void OpenImport(Action<ServerConfigExport.PortableServerConfig> onImported) =>
        Find.WindowStack?.Add(new ServerConfigTransferDialog(isExport: false, new ServerConfigExport.PortableServerConfig(), onImported));

    private ServerConfigTransferDialog(
        bool isExport,
        ServerConfigExport.PortableServerConfig exportBase,
        Action<ServerConfigExport.PortableServerConfig>? onImported)
    {
        _isExport = isExport;
        _exportBase = exportBase;
        _onImported = onImported;
        _filePath = GetDefaultExportPath();
        _bindAddress = string.IsNullOrWhiteSpace(exportBase.BindAddress) ? "0.0.0.0" : exportBase.BindAddress;
        _portText = (exportBase.Port is >= 1 and <= 65535 ? exportBase.Port : ProtocolConstants.DefaultPort).ToString();
        _hasWorld = Current.ProgramState == ProgramState.Playing && Current.Game?.World?.info != null;
        _includeWorldParams = _hasWorld;
        _hasMyId = !string.IsNullOrWhiteSpace(RimSphereRuntime.LocalPlayerId);
        _includeMyAdminId = _hasMyId;

        var policy = exportBase.ModPolicy ?? new ModPolicyConfig();
        _activeCoreModCount = MultiModScanner.CaptureActiveMods(policy)
            .Count(m => m.Category != ModCategory.ClientOptional && !policy.IsBlocked(m.PackageId));

        doCloseX = true;
        closeOnAccept = false;
        absorbInputAroundWindow = true;
    }

    public override void DoWindowContents(Rect rect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0, 0, rect.width - 36f, 32f),
            _isExport ? RimText.Get("导出配置") : RimText.Get("导入配置"));
        Text.Font = GameFont.Small;

        if (_isExport) DrawExportBody(rect);
        else DrawImportBody(rect);

        if (!string.IsNullOrEmpty(_status))
        {
            GUI.color = _status.Contains(RimText.Get("失败")) || _status.Contains(RimText.Get("错误"))
                ? new Color(1f, 0.6f, 0.6f)
                : new Color(0.74f, 0.96f, 0.80f);
            Widgets.Label(new Rect(0, rect.height - 70f, rect.width, 28f), _status);
            GUI.color = Color.white;
        }

        if (Widgets.ButtonText(new Rect(0, rect.height - 36f, 110f, 34f), RimText.Get("关闭")))
            Close();
    }

    // Preview the settings included in the export.
    private void DrawExportBody(Rect rect)
    {
        var list = new Listing_Standard();
        list.Begin(new Rect(0, 40f, rect.width, rect.height - 118f));

        GUI.color = new Color(0.78f, 0.89f, 1f);
        list.Label(RimText.Get("导出的 server.json 可用于备份或直接复制到独立服务端目录。"));
        GUI.color = Color.white;
        list.GapLine();

        _bindAddress = list.TextEntryLabeled(RimText.Get("监听地址"), _bindAddress);
        _portText = list.TextEntryLabeled(RimText.Get("端口"), _portText);
        list.Gap(4f);

        list.CheckboxLabeled(string.Format(RimText.Get("包含核心模组清单（{0} 个）"), _activeCoreModCount), ref _includeRequiredMods);
        if (_hasWorld)
            list.CheckboxLabeled(RimText.Get("包含当前星球参数"), ref _includeWorldParams);
        else
        {
            GUI.color = new Color(0.7f, 0.72f, 0.76f);
            list.Label(RimText.Get("当前未进入存档，将保留默认星球参数。"));
            GUI.color = Color.white;
        }
        if (_hasMyId)
            list.CheckboxLabeled(string.Format(RimText.Get("将我的 ID 设为管理员（{0}）"), RimSphereRuntime.LocalPlayerId), ref _includeMyAdminId);
        list.CheckboxLabeled(RimText.Get("包含房间密码"), ref _includePassword);
        list.Gap(6f);

        list.Label(RimText.Get("导出文件路径："));
        _filePath = list.TextEntry(_filePath);
        list.End();

        float y = rect.height - 36f;
        if (Widgets.ButtonText(new Rect(118f, y, 100f, 34f), RimText.Get("打开目录")))
            OpenExportFolder();
        if (Widgets.ButtonText(new Rect(224f, y, 108f, 34f), RimText.Get("复制 JSON")))
        {
            string json = BuildExportJson();
            GUIUtility.systemCopyBuffer = json;
            _status = string.Format(RimText.Get("已复制配置 JSON 到剪贴板（{0:N0} 字符）。"), json.Length);
        }
        if (Widgets.ButtonText(new Rect(338f, y, 142f, 34f), RimText.Get("另存时间戳备份")))
            WriteBackupFile();
        if (Widgets.ButtonText(new Rect(rect.width - 168f, y, 168f, 34f), RimText.Get("导出为 server.json")))
            WriteMainExportFile();
    }

    // Review the incoming settings before applying them.
    private void DrawImportBody(Rect rect)
    {
        var list = new Listing_Standard();
        list.Begin(new Rect(0, 42f, rect.width, rect.height - 122f));
        list.Label(RimText.Get("支持从 server.json 文件或剪贴板导入配置："));
        list.Gap(8f);
        list.Label(RimText.Get("配置文件路径："));
        _filePath = list.TextEntry(_filePath);
        list.Gap(8f);
        GUI.color = new Color(0.78f, 0.86f, 0.96f);
        list.Label(RimText.Get("导入后点击「保存」或「开启服务端」生效。"));
        GUI.color = Color.white;
        list.End();

        float y = rect.height - 36f;
        if (Widgets.ButtonText(new Rect(rect.width - 332f, y, 166f, 34f), RimText.Get("从剪贴板导入 JSON")))
            ImportFromText(GUIUtility.systemCopyBuffer, RimText.Get("剪贴板"));
        if (Widgets.ButtonText(new Rect(rect.width - 158f, y, 158f, 34f), RimText.Get("从文件导入")))
            ImportFromFile();
    }

    // Serialize the portable fields selected by the administrator.
    private string BuildExportJson()
    {
        int port = int.TryParse(_portText, out int p) && p is >= 1 and <= 65535 ? p : ProtocolConstants.DefaultPort;
        var cfg = new ServerConfigExport.PortableServerConfig
        {
            ServerName = _exportBase.ServerName,
            ServerDescription = _exportBase.ServerDescription,
            BindAddress = string.IsNullOrWhiteSpace(_bindAddress) ? "0.0.0.0" : _bindAddress.Trim(),
            Port = port,
            MaxPlayers = _exportBase.MaxPlayers,
            Password = _exportBase.Password,
            RequiredGameVersionPrefix = _exportBase.RequiredGameVersionPrefix,
            DatabasePath = _exportBase.DatabasePath,
            EnableLanDiscovery = _exportBase.EnableLanDiscovery,
            EnableMotionPreview = _exportBase.EnableMotionPreview,
            LanDiscoveryPort = _exportBase.LanDiscoveryPort,
            BlockDevMode = _exportBase.BlockDevMode,
            AllowPvpWar = _exportBase.AllowPvpWar,
            EnforceModPolicy = _exportBase.EnforceModPolicy,
            NewColonyProtectionHours = _exportBase.NewColonyProtectionHours,
            WarPrepMinutes = _exportBase.WarPrepMinutes,
            PostWarTruceHours = _exportBase.PostWarTruceHours,
            CombatLogGraceSeconds = _exportBase.CombatLogGraceSeconds,
            CombatLogReputationPenalty = _exportBase.CombatLogReputationPenalty,
            PostBattleProtectionHours = _exportBase.PostBattleProtectionHours,
            MaxRansomSilver = _exportBase.MaxRansomSilver,
            RansomExpireHours = _exportBase.RansomExpireHours,
            MaxOpenOffersPerPlayer = _exportBase.MaxOpenOffersPerPlayer,
            MaxTransferMarketValue = _exportBase.MaxTransferMarketValue,
            MaxPacketsPerSecond = _exportBase.MaxPacketsPerSecond,
            MaxBurstPackets = _exportBase.MaxBurstPackets,
            CoopJoinRejectCooldownSeconds = _exportBase.CoopJoinRejectCooldownSeconds,
            ModPolicy = _exportBase.ModPolicy ?? new ModPolicyConfig(),
            WorldParams = (_includeWorldParams && _hasWorld && Current.Game?.World?.info is { } wi)
                ? World.SharedWorldSync.Capture(wi)
                : (_exportBase.WorldParams ?? new WorldParamsDto()),
            RequiredMods = _includeRequiredMods
                ? MultiModScanner.CaptureActiveMods(_exportBase.ModPolicy)
                    .Where(m => m.Category != ModCategory.ClientOptional && !(_exportBase.ModPolicy?.IsBlocked(m.PackageId) ?? false))
                    .ToList()
                : new List<ModDescriptor>(),
            AdminPlayerIds = new HashSet<string>(_exportBase.AdminPlayerIds ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase)
        };
        if (_includeMyAdminId && _hasMyId)
            cfg.AdminPlayerIds.Add(RimSphereRuntime.LocalPlayerId);
        return ServerConfigExport.Serialize(cfg, _includePassword);
    }

    private void WriteMainExportFile()
    {
        try
        {
            string target = Path.GetFullPath(_filePath.Trim());
            string? dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(target, BuildExportJson(), new UTF8Encoding(false));
            _status = string.Format(RimText.Get("已导出：{0}"), target);
            Messages.Message(string.Format(RimText.Get("已导出服务端配置：{0}"), target), MessageTypeDefOf.PositiveEvent, false);
        }
        catch (Exception ex)
        {
            _status = string.Format(RimText.Get("导出失败：{0}"), ex.Message);
        }
    }

    private void WriteBackupFile()
    {
        try
        {
            string basePath = Path.GetFullPath(_filePath.Trim());
            string dir = Path.GetDirectoryName(basePath) ?? Path.GetDirectoryName(GetDefaultExportPath())!;
            Directory.CreateDirectory(dir);
            string backupPath = Path.Combine(dir, $"server-backup-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.WriteAllText(backupPath, BuildExportJson(), new UTF8Encoding(false));
            _status = string.Format(RimText.Get("已保存备份：{0}"), backupPath);
            Messages.Message(string.Format(RimText.Get("已保存配置备份：{0}"), backupPath), MessageTypeDefOf.PositiveEvent, false);
        }
        catch (Exception ex)
        {
            _status = string.Format(RimText.Get("备份失败：{0}"), ex.Message);
        }
    }

    private void OpenExportFolder()
    {
        try
        {
            string target = Path.GetFullPath(_filePath.Trim());
            string dir = Directory.Exists(target) ? target : (Path.GetDirectoryName(target) ?? target);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _status = string.Format(RimText.Get("打开目录失败：{0}"), ex.Message);
        }
    }

    private void ImportFromFile()
    {
        try
        {
            string path = _filePath.Trim();
            if (!File.Exists(path)) { _status = string.Format(RimText.Get("错误：文件不存在：{0}"), path); return; }
            string json = File.ReadAllText(path, Encoding.UTF8);
            ImportFromText(json, Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            _status = string.Format(RimText.Get("读取文件失败：{0}"), ex.Message);
        }
    }

    private void ImportFromText(string? json, string sourceName)
    {
        if (!ServerConfigExport.TryDeserialize(json ?? string.Empty, out var cfg, out string err) || cfg == null)
        {
            _status = string.Format(RimText.Get("导入失败：{0}"), err);
            return;
        }
        _onImported?.Invoke(cfg);
        Messages.Message(string.Format(RimText.Get("已从 {0} 导入配置「{1}」（禁用 {2}，白名单 {3}，必装核心 {4}）。"), sourceName, cfg.ServerName, cfg.ModPolicy.BlockedModIds.Count, cfg.ModPolicy.ClientOptionalAllowlist.Count, cfg.RequiredMods.Count), MessageTypeDefOf.PositiveEvent, false);
        Close();
    }
}
