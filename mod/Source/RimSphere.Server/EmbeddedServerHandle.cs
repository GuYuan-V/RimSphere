using Microsoft.Data.Sqlite;

namespace RimSphere.Server;

/// <summary>
/// In-process lifecycle wrapper loaded by RimSphere.Client.Core inside RimWorld 1.7's built-in .NET 10 runtime
/// via an isolated AssemblyLoadContext so players never need to install a separate global .NET 10 runtime.
/// Standalone headless RimSphere.Server.exe (Program.cs) remains unchanged for dedicated servers.
/// </summary>
public sealed class EmbeddedServerHandle : IDisposable
{
    private readonly RimSphereServerHost _host;
    private int _disposed;

    public int BoundPort => _host.BoundPort;
    public string BindAddress => _host.Config.BindAddress;
    public string ListenAddress => $"{_host.Config.BindAddress}:{_host.BoundPort}";

    private EmbeddedServerHandle(RimSphereServerHost host)
    {
        _host = host;
    }

    public static EmbeddedServerHandle Start(string configPath, Action<string> log)
    {
        string fullConfigPath = Path.GetFullPath(configPath);
        ServerConfig config = ServerConfig.LoadOrCreate(fullConfigPath);

        // Always anchor relative SQLite paths next to server.json rather than RimWorld's install root.
        if (!string.IsNullOrWhiteSpace(config.DatabasePath) &&
            !config.DatabasePath.Equals(":memory:", StringComparison.OrdinalIgnoreCase) &&
            !Path.IsPathRooted(config.DatabasePath))
        {
            string baseDir = Path.GetDirectoryName(fullConfigPath) ?? Environment.CurrentDirectory;
            config.DatabasePath = Path.GetFullPath(Path.Combine(baseDir, config.DatabasePath));
        }

        var host = new RimSphereServerHost(config, log, sessionOnlySettlements: true);
        host.Start();
        return new EmbeddedServerHandle(host);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            _host.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch
        {
        }

        try
        {
            SqliteConnection.ClearAllPools();
        }
        catch
        {
        }
    }
}
