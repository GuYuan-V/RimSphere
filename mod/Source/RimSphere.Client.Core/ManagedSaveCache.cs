using System.Text;
using RimSphere.Protocol;

namespace RimSphere.Client;

internal static class ManagedSaveCache
{
    internal static string SlotFileName(string identity) =>
        ManagedSavePacket.Hash(Encoding.UTF8.GetBytes(identity))[..20] + ".rws.gz";

    // Stage the complete save before replacing the local cache.
    internal static void WriteAtomic(string cacheDir, string fileName, byte[] packed)
    {
        if (packed == null || packed.Length is < 1 or > ManagedSavePacket.MaxBytes) return;
        string? temp = null;
        try
        {
            Directory.CreateDirectory(cacheDir);
            temp = Path.Combine(cacheDir, fileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllBytes(temp, packed);
            File.Move(temp, Path.Combine(cacheDir, fileName), overwrite: true);
            temp = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            if (temp != null)
            {
                try { File.Delete(temp); }
                catch { }
            }
        }
    }

    // Check the expected size and digest before using a cached save.
    internal static bool TryReadVerified(string cacheDir, string primaryFileName, int expectedTotal, string expectedDigest, out byte[]? packed)
    {
        packed = null;
        if (expectedTotal is < 1 or > ManagedSavePacket.MaxBytes || expectedDigest.Length != 64 || !Directory.Exists(cacheDir))
            return false;

        string primaryPath = Path.Combine(cacheDir, primaryFileName);
        if (TryReadFile(primaryPath, expectedTotal, expectedDigest, out packed))
            return true;

        try
        {
            foreach (string candidate in Directory.EnumerateFiles(cacheDir, "*.rws.gz"))
            {
                if (string.Equals(candidate, primaryPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!TryReadFile(candidate, expectedTotal, expectedDigest, out packed)) continue;
                WriteAtomic(cacheDir, primaryFileName, packed!);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return false;
    }

    private static bool TryReadFile(string path, int expectedTotal, string expectedDigest, out byte[]? packed)
    {
        packed = null;
        try
        {
            if (!File.Exists(path)) return false;
            if (new FileInfo(path).Length != expectedTotal) return false;
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length != expectedTotal || ManagedSavePacket.Hash(bytes) != expectedDigest)
                return false;
            packed = bytes;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
