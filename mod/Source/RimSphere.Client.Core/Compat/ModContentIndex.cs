using System.Security.Cryptography;
using System.Text;
using Verse;

namespace RimSphere.Client.Compat;

// Copy plain folder names on the game thread. Hash only game content in the
// folders the game selected. The worker never touches Unity, settings or saves.
internal static class ModContentIndex
{
    private static readonly object Gate = new();
    private static Task<Dictionary<string, string>>? job;

    internal static void Begin()
    {
        lock (Gate)
        {
            if (job != null) return;
            var packs = LoadedModManager.RunningModsListForReading
                .Where(p => !string.IsNullOrWhiteSpace(p?.PackageId) && !p.PackageId.StartsWith("ludeon.rimworld", StringComparison.OrdinalIgnoreCase))
                .Select(p => (p.PackageId, p.RootDir, Folders: p.foldersToLoadDescendingOrder?.ToArray() ?? []))
                .ToArray();
            if (packs.Length == 0) return;
            job = Task.Run(() =>
            {
                var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pack in packs)
                {
                    try { result[pack.PackageId] = Identify(pack.RootDir, pack.Folders); }
                    catch (Exception) { /* Fall back to regular version and load-order checks for this pack. */ }
                }
                return result;
            });
        }
    }

    internal static string? Get(string id)
    {
        if (job == null) Begin();
        return job?.GetAwaiter().GetResult().GetValueOrDefault(id);
    }

    internal static string Identify(string root, string[] folders)
    {
        var files = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (folders.Length == 0) throw new InvalidOperationException();
        foreach (string folder in folders)
        {
            string relative = Path.GetRelativePath(root, folder);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
                throw new InvalidDataException();
            foreach (string name in new[] { "Defs", "Patches", "Assemblies" })
            {
                string path = Path.Combine(folder, name);
                if (!Directory.Exists(path)) continue;
                var ext = name == "Assemblies" ? ".dll" : ".xml";
                foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    if (!file.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) continue;
                    // RimWorld resolves the highest priority folder first.
                    files.TryAdd(Path.GetRelativePath(folder, file).Replace('\\', '/').ToLowerInvariant(), file);
                }
            }
        }
        if (files.Count == 0) return "";
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, file) in files)
        {
            using var stream = File.OpenRead(file);
            digest.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
            digest.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }
}
