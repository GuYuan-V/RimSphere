using System.Text;
using Verse;

namespace RimSphere.Client;

public sealed record RimSphereLogEntry(
    string Timestamp,
    string Level,
    string Source,
    string Message);

/// <summary>
/// Thread-safe in-mod diagnostic ring buffer capturing client and embedded-server logs
/// so players can view and 1-click copy errors right inside RimWorld without digging for Player.log.
/// </summary>
public static class RimSphereLog
{
    private const int MaxEntries = 400;
    private static readonly object Sync = new();
    private static readonly List<RimSphereLogEntry> Entries = new(MaxEntries);
    private static int _errorCount;

    public static int ErrorCount
    {
        get
        {
            lock (Sync) return _errorCount;
        }
    }

    public static void Info(string source, string message)
    {
        Add("INFO", source, message);
        try { Log.Message($"[RimSphere/{source}] {message}"); } catch { }
    }

    public static void Warn(string source, string message)
    {
        Add("WARN", source, message);
        try { Log.Warning($"[RimSphere/{source}] {message}"); } catch { }
    }

    public static void Error(string source, string message, Exception? ex = null)
    {
        string full = ex == null ? message : $"{message}\n{ex}";
        Add("ERR", source, full);
        try { Log.Error($"[RimSphere/{source}] {full}"); } catch { }
    }

    private static void Add(string level, string source, string message)
    {
        string ts = DateTime.Now.ToString("HH:mm:ss.fff");
        lock (Sync)
        {
            if (Entries.Count >= MaxEntries)
            {
                if (Entries[0].Level == "ERR" && _errorCount > 0)
                    _errorCount--;
                Entries.RemoveAt(0);
            }

            Entries.Add(new RimSphereLogEntry(ts, level, source, message ?? string.Empty));
            if (level == "ERR")
                _errorCount++;
        }
    }

    public static List<RimSphereLogEntry> GetSnapshot()
    {
        lock (Sync) return new List<RimSphereLogEntry>(Entries);
    }

    public static string FormatAllForCopy()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== RimSphere 运行日志 ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
        lock (Sync)
        {
            foreach (var e in Entries)
                sb.AppendLine($"[{e.Timestamp}] [{e.Level}] [{e.Source}] {e.Message}");
        }
        return sb.ToString();
    }

    public static void Clear()
    {
        lock (Sync)
        {
            Entries.Clear();
            _errorCount = 0;
        }
    }
}
