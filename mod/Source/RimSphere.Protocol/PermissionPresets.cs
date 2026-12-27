namespace RimSphere.Protocol;

public sealed record PermissionPresetEntry(string Name, ColonyPermissionFlags Flags, bool BuiltIn);

/// <summary>
/// Built-in and custom co-op permission presets serialized as "name\tuintFlags" lines
/// for lightweight, Scribe-safe persistence in RimSphereSettings.
/// </summary>
public static class PermissionPresetCodec
{
    public const int MaxNameLength = 32;
    public const int MaxCustomPresets = 32;

    public static IReadOnlyList<PermissionPresetEntry> BuiltInPresets { get; } =
    [
        new("仅观看", ColonyPermissionFlags.View | ColonyPermissionFlags.Granular, BuiltIn: true),
        new("基础后勤",
            ColonyPermissionFlags.View |
            ColonyPermissionFlags.ControlOwnGuests |
            ColonyPermissionFlags.ManageWorkSchedule |
            ColonyPermissionFlags.ManageZonesAndStorage |
            ColonyPermissionFlags.ManageBillsAndForbid |
            ColonyPermissionFlags.SpeedHint |
            ColonyPermissionFlags.ManageLogistics |
            ColonyPermissionFlags.Granular,
            BuiltIn: true),
        new("建造与科研",
            ColonyPermissionFlags.View |
            ColonyPermissionFlags.ControlOwnGuests |
            ColonyPermissionFlags.BuildAndPlan |
            ColonyPermissionFlags.ManageResearch |
            ColonyPermissionFlags.ManageZonesAndStorage |
            ColonyPermissionFlags.ManageBillsAndForbid |
            ColonyPermissionFlags.ManageTurretsAndComponents |
            ColonyPermissionFlags.SpeedHint |
            ColonyPermissionFlags.ManageLogistics |
            ColonyPermissionFlags.Granular,
            BuiltIn: true),
        new("常规共管", ColonyPermissionFlags.DefaultCoopMember, BuiltIn: true),
        new("全权副手", ColonyPermissionFlags.AllGrantableWithoutDev, BuiltIn: true)
    ];

    public static string SanitizeName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string cleaned = raw.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        return cleaned.Length > MaxNameLength ? cleaned[..MaxNameLength].Trim() : cleaned;
    }

    public static string Encode(string name, ColonyPermissionFlags flags)
    {
        string safe = SanitizeName(name);
        if (safe.Length == 0) throw new ArgumentException("Preset name cannot be empty.", nameof(name));
        var normalized = (flags.ToGranular() & ~ColonyPermissionFlags.DeveloperTools).SyncLegacyBits();
        return $"{safe}\t{(uint)normalized}";
    }

    public static bool TryDecode(string? line, out PermissionPresetEntry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(line)) return false;
        int tab = line.IndexOf('\t');
        if (tab <= 0 || tab + 1 >= line.Length) return false;
        string name = SanitizeName(line[..tab]);
        if (name.Length == 0) return false;
        if (!uint.TryParse(line[(tab + 1)..].Trim(), out uint raw)) return false;
        var flags = (((ColonyPermissionFlags)raw).ToGranular() & ~ColonyPermissionFlags.DeveloperTools).SyncLegacyBits();
        entry = new PermissionPresetEntry(name, flags, BuiltIn: false);
        return true;
    }

    public static List<PermissionPresetEntry> LoadCustom(IEnumerable<string>? lines)
    {
        var list = new List<PermissionPresetEntry>();
        if (lines == null) return list;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines)
        {
            if (TryDecode(line, out var entry) && entry != null && seen.Add(entry.Name))
                list.Add(entry);
            if (list.Count >= MaxCustomPresets) break;
        }
        return list;
    }

    public static bool Upsert(List<string> store, string rawName, ColonyPermissionFlags flags, out string savedName)
    {
        savedName = SanitizeName(rawName);
        if (savedName.Length == 0) return false;
        string encoded = Encode(savedName, flags);
        int idx = FindIndex(store, savedName);
        if (idx >= 0)
        {
            store[idx] = encoded;
            return true;
        }
        if (store.Count >= MaxCustomPresets) return false;
        store.Add(encoded);
        return true;
    }

    public static bool Remove(List<string> store, string rawName)
    {
        int idx = FindIndex(store, rawName);
        if (idx < 0) return false;
        store.RemoveAt(idx);
        return true;
    }

    public static bool Rename(List<string> store, string oldName, string newRawName, out string finalName)
    {
        finalName = SanitizeName(newRawName);
        if (finalName.Length == 0) return false;
        int idx = FindIndex(store, oldName);
        if (idx < 0 || !TryDecode(store[idx], out var existing) || existing == null) return false;
        int clash = FindIndex(store, finalName);
        if (clash >= 0 && clash != idx) return false;
        store[idx] = Encode(finalName, existing.Flags);
        return true;
    }

    private static int FindIndex(List<string> store, string rawName)
    {
        string target = SanitizeName(rawName);
        if (target.Length == 0) return -1;
        for (int i = 0; i < store.Count; i++)
        {
            if (TryDecode(store[i], out var e) && e != null &&
                string.Equals(e.Name, target, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }
}
