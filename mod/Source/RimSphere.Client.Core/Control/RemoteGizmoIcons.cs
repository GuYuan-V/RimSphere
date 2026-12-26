using System.Reflection;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Control;

/// <summary>Exchange existing content IDs only. Never transfer textures or invoke a replica command.</summary>
internal static class RemoteGizmoIcons
{
    private static readonly Dictionary<Texture, string> Paths = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<string, Texture> Builtins = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Texture> Resolved = new(StringComparer.Ordinal);
    private static bool _indexed;

    private static void IndexBuiltins()
    {
        if (Builtins.Count != 0) return;
        foreach (var field in typeof(TexCommand).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not Texture texture || texture == BaseContent.BadTex) continue;
            string key = "tex:" + field.Name;
            Builtins[key] = texture;
            Paths.TryAdd(texture, key);
        }
    }

    public static string Identify(Texture? icon)
    {
        if (icon == null || icon == BaseContent.BadTex) return string.Empty;
        IndexBuiltins();
        if (Paths.TryGetValue(icon, out var known)) return known;
        if (!_indexed)
        {
            // Texture.name often contains only a filename. Retain the full mod content key.
            foreach (var mod in LoadedModManager.RunningModsListForReading)
            {
                var content = mod.GetContentHolder<Texture2D>()?.contentList;
                if (content == null) continue;
                foreach (var item in content)
                    if (item.Value is not null) Paths.TryAdd(item.Value, item.Key);
            }
            _indexed = true;
            if (Paths.TryGetValue(icon, out known)) return known;
        }
        return icon.name ?? string.Empty;
    }

    public static Texture Resolve(RemoteGizmoDescriptor desc)
    {
        if (desc.GizmoKey == RemoteGizmoDescriptor.DraftKey) return TexCommand.Draft;
        if (desc.GizmoKey == RemoteGizmoDescriptor.FireAtWillKey) return TexCommand.FireAtWill;
        if (desc.GizmoKey.StartsWith("ability:", StringComparison.Ordinal))
        {
            var def = DefDatabase<AbilityDef>.GetNamedSilentFail(desc.GizmoKey["ability:".Length..]);
            if (def?.uiIcon != null && def.uiIcon != BaseContent.BadTex) return def.uiIcon;
        }

        if (desc.IconPath.StartsWith("equipment:", StringComparison.Ordinal))
        {
            var weapon = DefDatabase<ThingDef>.GetNamedSilentFail(desc.IconPath["equipment:".Length..]);
            if (weapon?.uiIcon != null && weapon.uiIcon != BaseContent.BadTex) return weapon.uiIcon;
            return desc.GizmoKey.StartsWith("weapon:melee:", StringComparison.Ordinal)
                ? TexCommand.AttackMelee : TexCommand.Attack;
        }
        return TryResolve(desc.IconPath) ??
            ContentFinder<Texture2D>.Get("UI/Buttons/RimSphereIcon", false) ?? TexCommand.SelectCarriedThing;
    }

    internal static Texture? TryResolve(string path)
    {
        if (Resolved.TryGetValue(path, out var cached)) return cached;
        IndexBuiltins();
        if (Builtins.TryGetValue(path, out var builtin)) return builtin;
        Texture? result = null;
        if (path.Length is > 0 and <= 512 && !path.Contains("..") && !path.Contains(':') && !Path.IsPathRooted(path))
        {
            result = ContentFinder<Texture2D>.Get(path, false);
            if (result == null && !path.Contains('/'))
                result = ContentFinder<Texture2D>.Get("UI/Commands/" + path, false)
                    ?? ContentFinder<Texture2D>.Get("UI/Designators/" + path, false);
        }
        if (result == null || result == BaseContent.BadTex) return null;
        if (Resolved.Count >= 512) Resolved.Clear();
        return Resolved[path] = result;
    }
}
