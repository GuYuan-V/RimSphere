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
            _isExport ? "导出服务端配置 (server.json)" : "导入服务端配置 (server.json)");
        Text.Font = GameFont.Small;

        if (_isExport) DrawExportBody(rect);
        else DrawImportBody(rect);

        if (!string.IsNullOrEmpty(_status))
        {
            GUI.color = _status.Contains("失败") || _status.Contains("错误")
                ? new Color(1f, 0.6f, 0.6f)
                : new Color(0.74f, 0.96f, 0.80f);
            Widgets.Label(new Rect(0, rect.height - 70f, rect.width, 28f), _status);
            GUI.color = Color.white;
        }

        if (Widgets.ButtonText(new Rect(0, rect.height - 36f, 110f, 34f), "关闭"))
            Close();
    }

    private void DrawExportBody(Rect rect)
    {
        var list = new Listing_Standard();
        list.Begin(new Rect(0, 40f, rect.width, rect.height - 118f));

        GUI.color = new Color(0.78f, 0.89f, 1f);
        list.Label("提示：独立服务端无需安装 RimWorld 游戏或任何模组文件。导出后的 server.json 可用于备份，或直接放入 Windows / Linux 独立服务端目录覆盖使用。");
        GUI.color = Color.white;
        list.GapLine();

        _bindAddress = list.TextEntryLabeled("监听地址 (BindAddress)", _bindAddress);
        _portText = list.TextEntryLabeled("端口 (Port)", _portText);
        list.Gap(4f);

        list.CheckboxLabeled($"包含当前已启用的核心模组清单 RequiredMods（共 {_activeCoreModCount} 个）", ref _includeRequiredMods);
        if (_hasWorld)
            list.CheckboxLabeled("包含当前存档星球参数 (WorldParams)", ref _includeWorldParams);
        else
        {
            GUI.color = new Color(0.7f, 0.72f, 0.76f);
            list.Label("当前未进入存档，导出将保留默认星球参数。");
            GUI.color = Color.white;
        }
        if (_hasMyId)
            list.CheckboxLabeled($"将我的玩家 ID 加入管理员列表（{RimSphereRuntime.LocalPlayerId}）", ref _includeMyAdminId);
        list.CheckboxLabeled("包含明文房间密码（默认关闭，防止外发泄露）", ref _includePassword);
        list.Gap(6f);

        list.Label("导出文件路径：");
        _filePath = list.TextEntry(_filePath);
        list.End();

        float y = rect.height - 36f;
        if (Widgets.ButtonText(new Rect(118f, y, 100f, 34f), "打开目录"))
            OpenExportFolder();
        if (Widgets.ButtonText(new Rect(224f, y, 108f, 34f), "复制 JSON"))
        {
            string json = BuildExportJson();
            GUIUtility.systemCopyBuffer = json;
            _status = $"已复制配置 JSON 到剪贴板（{json.Length:N0} 字符）。";
        }
        if (Widgets.ButtonText(new Rect(338f, y, 142f, 34f), "另存时间戳备份"))
            WriteBackupFile();
        if (Widgets.ButtonText(new Rect(rect.width - 168f, y, 168f, 34f), "导出为 server.json"))
            WriteMainExportFile();
    }

    private void DrawImportBody(Rect rect)
    {
        var list = new Listing_Standard();
        list.Begin(new Rect(0, 42f, rect.width, rect.height - 122f));
        list.Label("支持从导出的备份文件、其他电脑的 server.json，或剪贴板 JSON 导入服务器规则、禁用模组与可选白名单：");
        list.Gap(8f);
        list.Label("配置文件路径：");
        _filePath = list.TextEntry(_filePath);
        list.Gap(8f);
        GUI.color = new Color(0.78f, 0.86f, 0.96f);
        list.Label("导入后将自动填入当前设置窗口，核对无误后再点击「保存并立即生效」或「开启服务端」。");
        GUI.color = Color.white;
        list.End();

        float y = rect.height - 36f;
        if (Widgets.ButtonText(new Rect(rect.width - 332f, y, 166f, 34f), "从剪贴板导入 JSON"))
            ImportFromText(GUIUtility.systemCopyBuffer, "剪贴板");
        if (Widgets.ButtonText(new Rect(rect.width - 158f, y, 158f, 34f), "从文件导入"))
            ImportFromFile();
    }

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
            _status = $"已导出：{target}";
            Messages.Message($"已导出服务端配置：{target}", MessageTypeDefOf.PositiveEvent, false);
        }
        catch (Exception ex)
        {
            _status = $"导出失败：{ex.Message}";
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
            _status = $"已保存备份：{backupPath}";
            Messages.Message($"已保存配置备份：{backupPath}", MessageTypeDefOf.PositiveEvent, false);
        }
        catch (Exception ex)
        {
            _status = $"备份失败：{ex.Message}";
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
            _status = $"打开目录失败：{ex.Message}";
        }
    }

    private void ImportFromFile()
    {
        try
        {
            string path = _filePath.Trim();
            if (!File.Exists(path)) { _status = $"错误：文件不存在：{path}"; return; }
            string json = File.ReadAllText(path, Encoding.UTF8);
            ImportFromText(json, Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            _status = $"读取文件失败：{ex.Message}";
        }
    }

    private void ImportFromText(string? json, string sourceName)
    {
        if (!ServerConfigExport.TryDeserialize(json ?? string.Empty, out var cfg, out string err) || cfg == null)
        {
            _status = $"导入失败：{err}";
            return;
        }
        _onImported?.Invoke(cfg);
        Messages.Message($"已从 {sourceName} 导入配置「{cfg.ServerName}」（禁用 {cfg.ModPolicy.BlockedModIds.Count}，白名单 {cfg.ModPolicy.ClientOptionalAllowlist.Count}，必装核心 {cfg.RequiredMods.Count}）。", MessageTypeDefOf.PositiveEvent, false);
        Close();
    }
}
