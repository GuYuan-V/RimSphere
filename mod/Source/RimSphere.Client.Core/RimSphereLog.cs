using System.Text;
using Verse;

namespace RimSphere.Client;

public sealed record RimSphereLogEntry(
    string Timestamp,
    string Level,
    string Source,
    string Message,
    int Count = 1);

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
        if (Add("INFO", source, message))
            try { Log.Message($"[RimSphere/{source}] {message}"); } catch { }
    }

    public static void Diagnostic(string source, string message)
    {
        if (RimSphereMod.Settings?.VerboseDiagnosticLogs == true)
            Info(source, message);
    }

    public static void Warn(string source, string message)
    {
        if (Add("WARN", source, message))
            try { Log.Warning($"[RimSphere/{source}] {message}"); } catch { }
    }

    public static void Error(string source, string message, Exception? ex = null)
    {
        string full = ex == null ? message : $"{message}\n{ex}";
        if (Add("ERR", source, full))
            try { Log.Error($"[RimSphere/{source}] {full}"); } catch { }
    }

    private static bool Add(string level, string source, string message)
    {
        string ts = DateTime.Now.ToString("HH:mm:ss.fff");
        string normalized = message ?? string.Empty;
        lock (Sync)
        {
            if (Entries.Count > 0)
            {
                var last = Entries[^1];
                if (last.Level == level && last.Source == source && last.Message == normalized)
                {
                    Entries[^1] = last with { Timestamp = ts, Count = last.Count + 1 };
                    return false;
                }
            }

            if (Entries.Count >= MaxEntries)
            {
                if (Entries[0].Level == "ERR" && _errorCount > 0)
                    _errorCount--;
                Entries.RemoveAt(0);
            }

            Entries.Add(new RimSphereLogEntry(ts, level, source, normalized));
            if (level == "ERR")
                _errorCount++;
            return true;
        }
    }

    public static List<RimSphereLogEntry> GetSnapshot()
    {
        lock (Sync) return new List<RimSphereLogEntry>(Entries);
    }

    public static string FormatAllForCopy()
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Format(RimText.Get("=== RimSphere 运行日志 ({0}) ==="), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
        lock (Sync)
        {
            foreach (var e in Entries)
            {
                string suffix = e.Count > 1 ? $" (×{e.Count})" : string.Empty;
                sb.AppendLine($"[{e.Timestamp}] [{e.Level}] [{e.Source}] {e.Message}{suffix}");
            }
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
