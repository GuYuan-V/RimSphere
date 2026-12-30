using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

internal static class ModCatalogHelper
{
    internal sealed class ModEntry
    {
        public required ModMetaData Meta { get; init; }
        public required string PackageId { get; init; }
        public required string Name { get; init; }
        public required string Authors { get; init; }
        public required string Version { get; init; }
        public required string Description { get; init; }
        public ulong WorkshopId { get; init; }
        public bool Active { get; init; }
        public bool OnSteam { get; init; }
        public bool IsOptionalCategory { get; init; }
        public required string SourceLabel { get; init; }
    }

    private static readonly Dictionary<string, Texture2D?> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Texture2D?> PreviewCache = new(StringComparer.OrdinalIgnoreCase);

    internal static ulong ReadWorkshopId(ModMetaData? mod)
    {
        if (mod == null) return 0;
        try
        {
            ulong wid = mod.GetPublishedFileId().m_PublishedFileId;
            return wid == ulong.MaxValue ? 0 : wid;
        }
        catch
        {
            return 0;
        }
    }

    internal static List<ModEntry> BuildCatalog(bool includeOfficial = false)
    {
        var policy = MultiModScanner.BuildEffectivePolicy();
        var byId = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (ModMetaData mod in ModLister.AllInstalledMods)
        {
            if (mod == null) continue;
            string pid = (mod.PackageId ?? string.Empty).Trim().ToLowerInvariant();
            if (pid.Length == 0 || pid == "rimsphere.multiplayer") continue;
            if (!includeOfficial && mod.Official) continue;

            if (byId.TryGetValue(pid, out var existing) && existing.Active && !mod.Active)
                continue;

            ulong wid = ReadWorkshopId(mod);
            string authors = string.Empty;
            try { authors = mod.AuthorsString ?? string.Empty; } catch { }
            string desc = string.Empty;
            try { desc = mod.Description ?? string.Empty; } catch { }

            bool isOptional = !mod.Official && policy.IsAllowlisted(pid);
            string sourceLabel = mod.Official
                ? RimText.Get("官方 DLC")
                : mod.OnSteamWorkshop
                    ? RimText.Get("Steam 创意工坊")
                    : RimText.Get("本地模组");

            byId[pid] = new ModEntry
            {
                Meta = mod,
                PackageId = pid,
                Name = string.IsNullOrWhiteSpace(mod.Name) ? pid : mod.Name.Trim(),
                Authors = authors.Trim(),
                Version = (mod.ModVersion ?? string.Empty).Trim(),
                Description = desc.Trim(),
                WorkshopId = wid,
                Active = mod.Active,
                OnSteam = mod.OnSteamWorkshop,
                IsOptionalCategory = isOptional,
                SourceLabel = sourceLabel
            };
        }

        return byId.Values
            .OrderByDescending(e => e.Active)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static Dictionary<string, ModEntry> BuildLookupByPackageId(bool includeOfficial = true)
    {
        var map = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in BuildCatalog(includeOfficial))
            map[e.PackageId] = e;
        return map;
    }

    internal static Dictionary<ulong, string> BuildWorkshopIdMap()
    {
        var map = new Dictionary<ulong, string>();
        foreach (var e in BuildCatalog(includeOfficial: false))
        {
            if (e.WorkshopId > 0 && !map.ContainsKey(e.WorkshopId))
                map[e.WorkshopId] = e.PackageId;
        }
        return map;
    }

    internal static string ResolveInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return ServerConfigExport.ResolveModInput(raw, BuildWorkshopIdMap());
    }

    internal static Texture2D? TryGetIcon(ModMetaData? meta, string key, bool preferPreview = false)
    {
        if (meta == null || string.IsNullOrEmpty(key)) return null;
        var cache = preferPreview ? PreviewCache : IconCache;
        if (cache.TryGetValue(key, out Texture2D? cached))
            return cached;

        Texture2D? tex = null;
        try
        {
            tex = preferPreview
                ? (meta.PreviewImage ?? meta.Icon)
                : (meta.Icon ?? meta.PreviewImage);
        }
        catch
        {
            tex = null;
        }
        cache[key] = tex;
        return tex;
    }

    internal static string BuildTooltip(ModEntry entry)
    {
        var lines = new List<string>(7)
        {
            entry.Name,
            $"PackageId: {entry.PackageId}",
            entry.WorkshopId > 0 ? string.Format(RimText.Get("创意工坊 ID: {0}"), entry.WorkshopId) : RimText.Get("来源: 本地模组（无工坊 ID）")
        };
        if (entry.Authors.Length > 0) lines.Add(string.Format(RimText.Get("作者: {0}"), entry.Authors));
        if (entry.Version.Length > 0) lines.Add(string.Format(RimText.Get("版本: {0}"), entry.Version));
        lines.Add(string.Format(RimText.Get("状态: {0} ｜ 分类: {1}"), (entry.Active ? RimText.Get("已启用") : RimText.Get("未启用")), (entry.IsOptionalCategory ? RimText.Get("纯UI/汉化可选") : RimText.Get("核心/常规"))));
        if (entry.Description.Length > 0)
        {
            string flat = entry.Description.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (flat.Length > 180) flat = flat[..180] + "…";
            lines.Add(string.Empty);
            lines.Add(flat);
        }
        return string.Join("\n", lines);
    }

    internal static string BuildTooltipForId(string packageId, Dictionary<string, ModEntry> lookup)
    {
        if (lookup.TryGetValue(packageId, out var entry))
            return BuildTooltip(entry);
        return string.Format(RimText.Get("{0}\n本机未安装该模组（仍可正常保存/同步规则到服务端）"), packageId);
    }

    internal static void DrawIconBox(Rect rect, ModMetaData? meta, string packageId, string displayName)
    {
        Widgets.DrawBoxSolidWithOutline(rect, new Color(0.11f, 0.14f, 0.19f, 0.95f), new Color(0.32f, 0.38f, 0.48f, 0.7f), 1);
        Texture2D? icon = TryGetIcon(meta, packageId, preferPreview: false);
        if (icon != null)
        {
            GUI.DrawTexture(rect.ContractedBy(1f), icon, ScaleMode.ScaleToFit);
            return;
        }
        string initial = string.IsNullOrWhiteSpace(displayName)
            ? "?"
            : displayName.Trim()[..1].ToUpperInvariant();
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        Color prevColor = GUI.color;
        try
        {
            Text.Font = rect.height >= 34f ? GameFont.Small : GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = new Color(0.68f, 0.82f, 0.96f);
            Widgets.Label(rect, initial);
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            GUI.color = prevColor;
        }
    }
}

internal sealed class ModPickerDialog : Window
{
    private enum Scope { ActiveOnly, AllInstalled, SelectedOnly }

    private const float RowHeight = 48f;
    private readonly string _title;
    private readonly bool _isBanMode;
    private readonly List<string> _targetList;
    private readonly Action? _onChanged;
    private readonly List<ModCatalogHelper.ModEntry> _allMods;
    private readonly Dictionary<string, ModCatalogHelper.ModEntry> _byId;
    private readonly HashSet<string> _selected;
    private readonly int _activeCount;

    private Scope _scope = Scope.ActiveOnly;
    private string _search = string.Empty;
    private Vector2 _listScroll;
    private Vector2 _descScroll;
    private ModCatalogHelper.ModEntry? _focused;

    public override Vector2 InitialSize => new(900f, 640f);

    internal ModPickerDialog(string title, bool isBanMode, List<string> targetList, Action? onChanged = null)
    {
        _title = title;
        _isBanMode = isBanMode;
        _targetList = targetList;
        _onChanged = onChanged;
        _allMods = ModCatalogHelper.BuildCatalog(includeOfficial: false);
        _byId = _allMods.ToDictionary(e => e.PackageId, StringComparer.OrdinalIgnoreCase);
        _selected = new HashSet<string>(
            targetList.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim().ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);
        _activeCount = _allMods.Count(e => e.Active);
        _focused = _allMods.FirstOrDefault(e => _selected.Contains(e.PackageId)) ?? _allMods.FirstOrDefault();

        doCloseX = true;
        closeOnAccept = false;
        absorbInputAroundWindow = true;
    }

    // Keep the selected package visible while filtering the list.
    public override void DoWindowContents(Rect rect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0, 0, rect.width - 40f, 32f), _title);
        Text.Font = GameFont.Small;

        float y = 36f;
        // Search bar
        GUI.color = new Color(0.82f, 0.9f, 1f);
        Widgets.Label(new Rect(0, y + 3f, 44f, 24f), RimText.Get("搜索："));
        GUI.color = Color.white;
        _search = Widgets.TextField(new Rect(44f, y, rect.width - 122f, 26f), _search);
        if (Widgets.ButtonText(new Rect(rect.width - 72f, y, 72f, 26f), RimText.Get("清空")))
            _search = string.Empty;
        y += 32f;

        // Scope filter tabs
        float tabW = 166f;
        if (Widgets.ButtonText(new Rect(0, y, tabW, 26f), _scope == Scope.ActiveOnly ? string.Format(RimText.Get("【已启用 ({0})】"), _activeCount) : string.Format(RimText.Get("已启用 ({0})"), _activeCount)))
        { _scope = Scope.ActiveOnly; _listScroll = Vector2.zero; }
        if (Widgets.ButtonText(new Rect(tabW + 6f, y, tabW + 18f, 26f), _scope == Scope.AllInstalled ? string.Format(RimText.Get("【全部已安装 ({0})】"), _allMods.Count) : string.Format(RimText.Get("全部已安装 ({0})"), _allMods.Count)))
        { _scope = Scope.AllInstalled; _listScroll = Vector2.zero; }
        if (Widgets.ButtonText(new Rect(tabW * 2 + 30f, y, tabW, 26f), _scope == Scope.SelectedOnly ? string.Format(RimText.Get("【仅看已选 ({0})】"), _selected.Count) : string.Format(RimText.Get("仅看已选 ({0})"), _selected.Count)))
        { _scope = Scope.SelectedOnly; _listScroll = Vector2.zero; }

        GUI.color = new Color(0.75f, 0.78f, 0.84f);
        Text.Anchor = TextAnchor.MiddleRight;
        Widgets.Label(new Rect(tabW * 3 + 38f, y, rect.width - (tabW * 3 + 38f), 26f), RimText.Get("搜索名称、ID 或作者"));
        Text.Anchor = TextAnchor.UpperLeft;
        GUI.color = Color.white;
        y += 32f;

        float bodyH = rect.height - y - 48f;
        float leftW = 576f;
        Rect leftArea = new(0, y, leftW, bodyH);
        Rect rightArea = new(leftW + 10f, y, rect.width - leftW - 10f, bodyH);

        var filtered = GetFilteredMods();
        DrawModList(leftArea, filtered);
        DrawDetailCard(rightArea, _focused ?? filtered.FirstOrDefault());

        // Bottom bar
        float by = rect.height - 38f;
        GUI.color = _isBanMode ? new Color(1f, 0.76f, 0.76f) : new Color(0.72f, 0.94f, 0.82f);
        Text.Anchor = TextAnchor.MiddleLeft;
        Widgets.Label(new Rect(0, by, rect.width - 330f, 34f),
            _isBanMode
                ? string.Format(RimText.Get("已选禁用：{0} 个"), _selected.Count)
                : string.Format(RimText.Get("已选允许：{0} 个"), _selected.Count));
        Text.Anchor = TextAnchor.UpperLeft;
        GUI.color = Color.white;

        if (Widgets.ButtonText(new Rect(rect.width - 318f, by, 118f, 34f), RimText.Get("取消")))
            Close();
        if (Widgets.ButtonText(new Rect(rect.width - 190f, by, 190f, 34f), string.Format(RimText.Get("确定 ({0})"), _selected.Count)))
        {
            _targetList.Clear();
            _targetList.AddRange(_selected.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            _onChanged?.Invoke();
            Close();
        }
    }

    private List<ModCatalogHelper.ModEntry> GetFilteredMods()
    {
        string q = (_search ?? string.Empty).Trim();
        IEnumerable<ModCatalogHelper.ModEntry> source = _scope switch
        {
            Scope.ActiveOnly => _allMods.Where(e => e.Active),
            Scope.SelectedOnly => _allMods.Where(e => _selected.Contains(e.PackageId)),
            _ => _allMods
        };
        if (q.Length > 0)
        {
            source = source.Where(e =>
                e.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.PackageId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Authors.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (e.WorkshopId > 0 && e.WorkshopId.ToString().Contains(q, StringComparison.Ordinal)));
        }
        return source.ToList();
    }

    private void DrawModList(Rect area, List<ModCatalogHelper.ModEntry> items)
    {
        Widgets.DrawMenuSection(area);
        Rect inner = area.ContractedBy(4f);
        if (items.Count == 0)
        {
            GUI.color = new Color(0.75f, 0.78f, 0.84f);
            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(inner, RimText.Get("没有找到符合条件的模组。"));
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;
            return;
        }

        float viewH = Math.Max(inner.height, items.Count * RowHeight);
        Rect view = new(0, 0, inner.width - 16f, viewH);
        Widgets.BeginScrollView(inner, ref _listScroll, view);

        int firstIdx = Math.Max(0, (int)MathF.Floor((_listScroll.y - RowHeight) / RowHeight));
        int lastIdx = Math.Min(items.Count - 1, (int)MathF.Ceiling((_listScroll.y + inner.height + RowHeight) / RowHeight));

        for (int i = firstIdx; i <= lastIdx; i++)
        {
            var entry = items[i];
            Rect row = new(0, i * RowHeight, view.width, RowHeight - 2f);
            bool isChecked = _selected.Contains(entry.PackageId);
            bool hovered = Mouse.IsOver(row);
            if (hovered) _focused = entry;

            Color bg = isChecked
                ? (_isBanMode ? new Color(0.32f, 0.14f, 0.14f, 0.85f) : new Color(0.12f, 0.28f, 0.20f, 0.85f))
                : hovered
                    ? new Color(0.20f, 0.26f, 0.34f, 0.80f)
                    : (i % 2 == 0 ? new Color(0.12f, 0.14f, 0.18f, 0.45f) : new Color(0.09f, 0.11f, 0.14f, 0.45f));
            Widgets.DrawBoxSolid(row, bg);

            // Lazy 40x40 icon only for visible rows!
            Rect iconRect = new(row.x + 4f, row.y + 3f, 40f, 40f);
            ModCatalogHelper.DrawIconBox(iconRect, entry.Meta, entry.PackageId, entry.Name);

            float textX = iconRect.xMax + 8f;
            float textW = row.width - textX - 36f;

            // Line 1: Name + badges
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = Color.white;
            string statusTag = entry.Active ? RimText.Get(" [已启用]") : RimText.Get(" [未启用]");
            string catTag = entry.IsOptionalCategory ? RimText.Get(" [可选UI]") : "";
            float line1BadgeW = 98f;
            Widgets.Label(new Rect(textX, row.y + 2f, textW - line1BadgeW, 22f), entry.Name.Truncate(textW - line1BadgeW));

            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleRight;
            GUI.color = entry.Active ? new Color(0.62f, 0.94f, 0.72f) : new Color(0.70f, 0.73f, 0.78f);
            Widgets.Label(new Rect(textX + textW - line1BadgeW, row.y + 2f, line1BadgeW, 20f), (statusTag + catTag).Trim());

            // Line 2: packageId + WorkshopId
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = new Color(0.74f, 0.80f, 0.88f);
            string sub = entry.WorkshopId > 0
                ? string.Format(RimText.Get("{0}  ·  工坊ID: {1}"), entry.PackageId, entry.WorkshopId)
                : string.Format(RimText.Get("{0}  ·  本地模组"), entry.PackageId);
            Widgets.Label(new Rect(textX, row.y + 23f, textW, 20f), sub.Truncate(textW));

            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;

            Widgets.Checkbox(new Vector2(row.xMax - 28f, row.y + 11f), ref isChecked);
            if (Widgets.ButtonInvisible(row))
            {
                if (_selected.Contains(entry.PackageId)) _selected.Remove(entry.PackageId);
                else _selected.Add(entry.PackageId);
                _focused = entry;
            }
            if (hovered)
                TooltipHandler.TipRegion(row, ModCatalogHelper.BuildTooltip(entry));
        }

        Widgets.EndScrollView();
    }

    private void DrawDetailCard(Rect area, ModCatalogHelper.ModEntry? entry)
    {
        Widgets.DrawMenuSection(area);
        Rect inner = area.ContractedBy(8f);
        if (entry == null)
        {
            GUI.color = new Color(0.75f, 0.78f, 0.84f);
            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(inner, RimText.Get("将鼠标移至左侧模组\n查看详情"));
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;
            return;
        }

        float y = inner.y;
        Rect banner = new(inner.x, y, inner.width, 136f);
        Widgets.DrawBoxSolidWithOutline(banner, new Color(0.08f, 0.10f, 0.14f), new Color(0.32f, 0.40f, 0.52f), 1);
        Texture2D? preview = ModCatalogHelper.TryGetIcon(entry.Meta, entry.PackageId, preferPreview: true);
        if (preview != null)
            GUI.DrawTexture(banner.ContractedBy(2f), preview, ScaleMode.ScaleToFit);
        else
            ModCatalogHelper.DrawIconBox(banner.ContractedBy(34f), entry.Meta, entry.PackageId, entry.Name);
        y += 144f;

        Text.Font = GameFont.Small;
        GUI.color = Color.white;
        float nameH = Math.Min(42f, Math.Max(22f, Text.CalcHeight(entry.Name, inner.width)));
        Widgets.Label(new Rect(inner.x, y, inner.width, nameH), entry.Name);
        y += nameH + 2f;

        Text.Font = GameFont.Tiny;
        GUI.color = new Color(0.76f, 0.84f, 0.94f);
        string metaLine = entry.Authors.Length > 0 ? string.Format(RimText.Get("作者：{0}"), entry.Authors) : RimText.Get("作者：未知");
        if (entry.Version.Length > 0) metaLine += $"  ｜  v{entry.Version}";
        Widgets.Label(new Rect(inner.x, y, inner.width, 18f), metaLine.Truncate(inner.width));
        y += 20f;

        Widgets.Label(new Rect(inner.x, y, inner.width, 18f), string.Format(RimText.Get("来源：{0} ｜ {1}"), entry.SourceLabel, (entry.Active ? RimText.Get("已启用") : RimText.Get("未启用"))));
        y += 22f;

        // PackageId + Copy
        GUI.color = Color.white;
        Widgets.Label(new Rect(inner.x, y + 3f, inner.width - 68f, 20f), entry.PackageId.Truncate(inner.width - 68f));
        if (Widgets.ButtonText(new Rect(inner.xMax - 64f, y, 64f, 22f), RimText.Get("复制ID")))
        {
            GUIUtility.systemCopyBuffer = entry.PackageId;
            Messages.Message(string.Format(RimText.Get("已复制 PackageId：{0}"), entry.PackageId), MessageTypeDefOf.NeutralEvent, false);
        }
        y += 26f;

        // Workshop ID + Copy
        if (entry.WorkshopId > 0)
        {
            Widgets.Label(new Rect(inner.x, y + 3f, inner.width - 80f, 20f), string.Format(RimText.Get("工坊：{0}"), entry.WorkshopId));
            if (Widgets.ButtonText(new Rect(inner.xMax - 76f, y, 76f, 22f), RimText.Get("复制工坊ID")))
            {
                GUIUtility.systemCopyBuffer = entry.WorkshopId.ToString();
                Messages.Message(string.Format(RimText.Get("已复制创意工坊 ID：{0}"), entry.WorkshopId), MessageTypeDefOf.NeutralEvent, false);
            }
            y += 28f;
        }
        else
        {
            GUI.color = new Color(0.70f, 0.73f, 0.78f);
            Widgets.Label(new Rect(inner.x, y + 2f, inner.width, 20f), RimText.Get("工坊 ID：无（本地模组）"));
            GUI.color = Color.white;
            y += 24f;
        }

        Widgets.DrawLineHorizontal(inner.x, y, inner.width);
        y += 6f;

        // Description scroll
        Rect descArea = new(inner.x, y, inner.width, Math.Max(40f, inner.yMax - y));
        string desc = entry.Description.Length > 0 ? entry.Description : RimText.Get("暂无模组简介。");
        float descH = Math.Max(descArea.height, Text.CalcHeight(desc, descArea.width - 16f));
        Rect descView = new(0, 0, descArea.width - 16f, descH);
        Widgets.BeginScrollView(descArea, ref _descScroll, descView);
        GUI.color = new Color(0.86f, 0.88f, 0.92f);
        Widgets.Label(descView, desc);
        GUI.color = Color.white;
        Widgets.EndScrollView();

        Text.Font = GameFont.Small;
    }
}
