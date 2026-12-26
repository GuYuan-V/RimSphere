using System.Reflection;
using System.Runtime.Loader;

namespace RimSphere.Client;

/// <summary>
/// Loads RimSphere.Server.dll (plus SQLite and native e_sqlite3.dll) into an isolated AssemblyLoadContext
/// inside RimWorld 1.7's built-in .NET 10 runtime. Zero external .NET installation required.
/// </summary>
internal static class EmbeddedServerLoader
{
    private sealed class ServerPluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public ServerPluginLoadContext(string serverDllPath)
            : base("RimSphere.EmbeddedServer", isCollectible: false)
        {
            _resolver = new AssemblyDependencyResolver(serverDllPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path != null ? LoadFromAssemblyPath(path) : null;
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            string? path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path != null ? LoadUnmanagedDllFromPath(path) : nint.Zero;
        }
    }

    private static readonly object LoadLock = new();
    private static ServerPluginLoadContext? _context;
    private static Assembly? _serverAssembly;

    public static IDisposable StartEmbeddedServer(
        string serverDllPath,
        string configPath,
        Action<string> log,
        out int boundPort,
        out string bindAddress)
    {
        string fullDll = Path.GetFullPath(serverDllPath);
        string fullCfg = Path.GetFullPath(configPath);

        Assembly asm;
        lock (LoadLock)
        {
            if (_serverAssembly == null)
            {
                _context = new ServerPluginLoadContext(fullDll);
                _serverAssembly = _context.LoadFromAssemblyPath(fullDll);
            }
            asm = _serverAssembly;
        }

        Type handleType = asm.GetType("RimSphere.Server.EmbeddedServerHandle", throwOnError: true)!;
        MethodInfo startMethod = handleType.GetMethod(
            "Start",
            BindingFlags.Public | BindingFlags.Static,
            new[] { typeof(string), typeof(Action<string>) })
            ?? throw new MissingMethodException("EmbeddedServerHandle.Start(string, Action<string>) not found.");

        object instance;
        try
        {
            instance = startMethod.Invoke(null, new object[] { fullCfg, log })
                ?? throw new InvalidOperationException("EmbeddedServerHandle.Start returned null.");
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            throw tie.InnerException;
        }

        boundPort = (int)(handleType.GetProperty("BoundPort")?.GetValue(instance) ?? 25670);
        bindAddress = (string?)(handleType.GetProperty("BindAddress")?.GetValue(instance)) ?? "0.0.0.0";
        return (IDisposable)instance;
    }
}
