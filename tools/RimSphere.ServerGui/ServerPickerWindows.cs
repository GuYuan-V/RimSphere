using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using RimSphere.Protocol;

namespace RimSphere.ServerGui;

internal sealed record PickablePlayer(string PlayerId, string DisplayName, bool Online, string RoleLabel = "")
{
    public string Subtitle => string.IsNullOrWhiteSpace(RoleLabel)
        ? $"{PlayerId} · {(Online ? "在线" : "离线")}"
        : $"{PlayerId} · {RoleLabel} · {(Online ? "在线" : "离线")}";
}

internal static class LocalModPreviewCache
{
    private static readonly object Gate = new();
    private static Dictionary<string, string>? _previewByPkgId;
    private static Dictionary<ulong, string>? _previewByWorkshopId;

    private static void EnsureScanned()
    {
        lock (Gate)
        {
            if (_previewByPkgId != null) return;
            _previewByPkgId = new(StringComparer.OrdinalIgnoreCase);
            _previewByWorkshopId = new();

            var roots = new List<string>();
            foreach (string drive in new[] { "C", "D", "E", "F", "G" })
            {
                roots.Add($@"{drive}:\SteamLibrary\steamapps\common\RimWorld\Mods");
                roots.Add($@"{drive}:\SteamLibrary\steamapps\workshop\content\294100");
                roots.Add($@"{drive}:\Program Files (x86)\Steam\steamapps\common\RimWorld\Mods");
                roots.Add($@"{drive}:\Program Files (x86)\Steam\steamapps\workshop\content\294100");
            }
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                roots.Add(Path.Combine(home, ".steam", "steam", "steamapps", "common", "RimWorld", "Mods"));
                roots.Add(Path.Combine(home, ".steam", "steam", "steamapps", "workshop", "content", "294100"));
                roots.Add(Path.Combine(home, ".local", "share", "Steam", "steamapps", "common", "RimWorld", "Mods"));
                roots.Add(Path.Combine(home, ".local", "share", "Steam", "steamapps", "workshop", "content", "294100"));
            }

            foreach (string root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (string dir in Directory.EnumerateDirectories(root))
                    {
                        string aboutDir = Path.Combine(dir, "About");
                        string preview = Path.Combine(aboutDir, "Preview.png");
                        if (!File.Exists(preview)) continue;

                        string folderName = Path.GetFileName(dir);
                        if (ulong.TryParse(folderName, out ulong wid) && wid > 0)
                            _previewByWorkshopId.TryAdd(wid, preview);

                        string aboutXml = Path.Combine(aboutDir, "About.xml");
                        if (!File.Exists(aboutXml)) continue;
                        string xml = File.ReadAllText(aboutXml);
                        int start = xml.IndexOf("<packageId>", StringComparison.OrdinalIgnoreCase);
                        int end = start >= 0 ? xml.IndexOf("</packageId>", start, StringComparison.OrdinalIgnoreCase) : -1;
                        if (start >= 0 && end > start + 11)
                        {
                            string pkg = xml[(start + 11)..end].Trim().ToLowerInvariant();
                            if (pkg.Length > 0) _previewByPkgId.TryAdd(pkg, preview);
                        }
                    }
                }
                catch
                {
                    // Ignore inaccessible drives/folders on server hosts.
                }
            }
        }
    }

    public static Bitmap? TryLoad(string packageId, ulong workshopId)
    {
        try
        {
            EnsureScanned();
            string? path = null;
            if (!string.IsNullOrWhiteSpace(packageId))
                _previewByPkgId?.TryGetValue(packageId.Trim(), out path);
            if (path == null && workshopId > 0)
                _previewByWorkshopId?.TryGetValue(workshopId, out path);
            if (path == null || !File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            return Bitmap.DecodeToWidth(fs, 64);
        }
        catch
        {
            return null;
        }
    }
}

internal sealed class OnlinePlayerPickerWindow : Window
{
    private readonly List<PickablePlayer> _all;
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<Control> _rows = new();
    private readonly TextBox _searchBox = new() { PlaceholderText = "搜索玩家名或 ID..." };

    public OnlinePlayerPickerWindow(string title, IReadOnlyList<PickablePlayer> players, IEnumerable<string>? preselected = null)
    {
        Title = title;
        Width = 480;
        Height = 460;
        MinWidth = 380;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _all = players.ToList();
        if (preselected != null)
            foreach (var p in preselected)
                if (!string.IsNullOrWhiteSpace(p)) _selected.Add(p.Trim());

        var list = new ListBox { ItemsSource = _rows };
        _searchBox.TextChanged += (_, _) => RebuildRows();

        var cancelBtn = new Button { Content = "取消", Width = 86 };
        cancelBtn.Click += (_, _) => Close(null);
        var okBtn = new Button { Content = "确定", Width = 96 };
        okBtn.Click += (_, _) => Close(_selected.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList());

        var root = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(_searchBox, Dock.Top);
        _searchBox.Margin = new Thickness(0, 0, 0, 8);
        root.Children.Add(_searchBox);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { cancelBtn, okBtn }
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        root.Children.Add(list);
        Content = root;
        RebuildRows();
    }

    private void RebuildRows()
    {
        _rows.Clear();
        string q = (_searchBox.Text ?? string.Empty).Trim();
        var filtered = _all.Where(p =>
            q.Length == 0 ||
            p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            p.PlayerId.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        if (filtered.Count == 0)
        {
            _rows.Add(new TextBlock { Text = "暂无可选玩家。", Opacity = 0.7, Margin = new Thickness(8) });
            return;
        }

        foreach (var p in filtered)
        {
            var cb = new CheckBox { IsChecked = _selected.Contains(p.PlayerId), VerticalAlignment = VerticalAlignment.Center };
            string pid = p.PlayerId;
            cb.IsCheckedChanged += (_, _) =>
            {
                if (cb.IsChecked == true) _selected.Add(pid);
                else _selected.Remove(pid);
            };
            var stack = new StackPanel { Spacing = 1 };
            stack.Children.Add(new TextBlock { Text = p.DisplayName, FontWeight = FontWeight.SemiBold });
            stack.Children.Add(new TextBlock { Text = p.Subtitle, FontSize = 11, Opacity = 0.72 });
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(2, 3) };
            row.Children.Add(cb);
            row.Children.Add(stack);
            _rows.Add(row);
        }
    }
}

internal sealed class OnlineModPickerWindow : Window
{
    public sealed record Result(List<string> SelectedPackageIds, List<string> ScopedPlayerIds);

    private readonly List<ModDescriptor> _all;
    private readonly bool _isBanMode;
    private readonly IReadOnlyList<PickablePlayer> _players;
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _scopedPlayers = new();
    private readonly ObservableCollection<Control> _rows = new();
    private readonly TextBox _searchBox = new() { PlaceholderText = "搜索模组名、PackageId 或工坊 ID..." };
    private readonly TextBlock _scopeText = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.85 };

    public OnlineModPickerWindow(
        string title,
        IReadOnlyList<ModDescriptor> mods,
        bool isBanMode,
        IReadOnlyList<PickablePlayer> players,
        IEnumerable<string>? preselected = null)
    {
        Title = title;
        Width = 680;
        Height = 560;
        MinWidth = 520;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _all = mods.ToList();
        _isBanMode = isBanMode;
        _players = players;
        if (preselected != null)
            foreach (var m in preselected)
                if (!string.IsNullOrWhiteSpace(m)) _selected.Add(m.Trim().ToLowerInvariant());

        var list = new ListBox { ItemsSource = _rows };
        _searchBox.TextChanged += (_, _) => RebuildRows();

        var root = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(_searchBox, Dock.Top);
        _searchBox.Margin = new Thickness(0, 0, 0, 8);
        root.Children.Add(_searchBox);

        var footerDock = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var cancelBtn = new Button { Content = "取消", Width = 86 };
        cancelBtn.Click += (_, _) => Close(null);
        var okBtn = new Button { Content = "确定", Width = 96 };
        okBtn.Click += (_, _) => Close(new Result(
            _selected.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            _scopedPlayers.ToList()));
        btns.Children.Add(cancelBtn);
        btns.Children.Add(okBtn);
        DockPanel.SetDock(btns, Dock.Right);
        footerDock.Children.Add(btns);

        if (_isBanMode && _players.Count > 0)
        {
            var scopePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var scopeBtn = new Button { Content = "选择适用玩家..." };
            scopeBtn.Click += async (_, _) =>
            {
                var picker = new OnlinePlayerPickerWindow("选择要禁用的玩家（不选则为全部）", _players, _scopedPlayers);
                var picked = await picker.ShowDialog<List<string>?>(this);
                if (picked != null)
                {
                    _scopedPlayers.Clear();
                    _scopedPlayers.AddRange(picked);
                    UpdateScopeText();
                }
            };
            scopePanel.Children.Add(scopeBtn);
            scopePanel.Children.Add(_scopeText);
            footerDock.Children.Add(scopePanel);
            UpdateScopeText();
        }
        DockPanel.SetDock(footerDock, Dock.Bottom);
        root.Children.Add(footerDock);

        root.Children.Add(list);
        Content = root;
        RebuildRows();
    }

    private void UpdateScopeText()
    {
        _scopeText.Text = _scopedPlayers.Count == 0
            ? "范围：全部玩家"
            : $"范围：仅 {_scopedPlayers.Count} 名指定玩家";
    }

    private void RebuildRows()
    {
        _rows.Clear();
        string q = (_searchBox.Text ?? string.Empty).Trim();
        var filtered = _all.Where(m =>
            q.Length == 0 ||
            (m.Name ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (m.PackageId ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (m.WorkshopId > 0 && m.WorkshopId.ToString().Contains(q, StringComparison.Ordinal))).ToList();

        if (filtered.Count == 0)
        {
            _rows.Add(new TextBlock
            {
                Text = _all.Count == 0
                    ? "当前暂无模组数据。请先启动服务端并让至少一名玩家上线，或先导入/同步核心模组清单。"
                    : "未找到匹配的模组。",
                Opacity = 0.72,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8)
            });
            return;
        }

        foreach (var m in filtered)
        {
            string pkg = m.NormalizedId;
            var cb = new CheckBox { IsChecked = _selected.Contains(pkg), VerticalAlignment = VerticalAlignment.Center };
            cb.IsCheckedChanged += (_, _) =>
            {
                if (cb.IsChecked == true) _selected.Add(pkg);
                else _selected.Remove(pkg);
            };

            Control icon;
            var bmp = LocalModPreviewCache.TryLoad(m.PackageId, m.WorkshopId);
            if (bmp != null)
            {
                icon = new Border
                {
                    Width = 42,
                    Height = 32,
                    CornerRadius = new CornerRadius(4),
                    ClipToBounds = true,
                    Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill }
                };
            }
            else
            {
                icon = new Border
                {
                    Width = 42,
                    Height = 32,
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(Color.Parse("#2B3342")),
                    Child = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(m.Name) ? "MOD" : m.Name[..1].ToUpperInvariant(),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        FontWeight = FontWeight.Bold,
                        Opacity = 0.7
                    }
                };
            }

            string cat = m.Category switch
            {
                ModCategory.OfficialDlc => "DLC",
                ModCategory.ClientOptional => "纯UI/汉化",
                _ => "核心"
            };
            string meta = $"ID: {m.PackageId}" + (m.WorkshopId > 0 ? $"  ·  工坊: {m.WorkshopId}" : "") + $"  ·  {cat}";
            var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(m.Name) ? m.PackageId : m.Name, FontWeight = FontWeight.SemiBold });
            text.Children.Add(new TextBlock { Text = meta, FontSize = 11, Opacity = 0.75 });

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(2, 3) };
            row.Children.Add(cb);
            row.Children.Add(icon);
            row.Children.Add(text);
            _rows.Add(row);
        }
    }
}
