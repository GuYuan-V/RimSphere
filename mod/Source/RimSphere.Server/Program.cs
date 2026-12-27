using System.Net;
using System.Runtime.InteropServices;

namespace RimSphere.Server;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string configPath = "server.json";
        if (args.Length >= 2 && (args[0].Equals("--config", StringComparison.OrdinalIgnoreCase) ||
                                 args[0].Equals("-c", StringComparison.OrdinalIgnoreCase)))
        {
            configPath = args[1];
        }
        else if (args.Length > 0 && !args[0].StartsWith('-'))
        {
            configPath = args[0];
        }
        // Only the standalone distribution ships this template. Keep a new
        // server local until its operator configures access and the first login.
        string template = Path.Combine(AppContext.BaseDirectory, "server.example.json");
        if (args.Length == 0 && File.Exists(template))
        {
            Directory.SetCurrentDirectory(AppContext.BaseDirectory);
            if (!File.Exists(configPath))
            {
                File.Copy(template, configPath);
                Console.WriteLine("[RimSphere.Server] Created server.json. First start is local only. See README.md.");
            }
        }
        ServerConfig config = ServerConfig.LoadOrCreate(configPath);
        if (!IPAddress.TryParse(config.BindAddress, out _))
        {
            Console.Error.WriteLine("[RimSphere.Server] Invalid BindAddress. Use an IP address in server.json.");
            return 1;
        }

        using var stop = new CancellationTokenSource();
        using var term = OperatingSystem.IsLinux()
            ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
              {
                  signal.Cancel = true;
                  stop.Cancel();
              })
            : null;
        void OnCancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            stop.Cancel();
        }
        await using var host = new RimSphereServerHost(config);
        host.Start();
        Console.WriteLine("[RimSphere.Server] Type /help for admin commands, or /quit to stop gracefully.");
        Console.CancelKeyPress += OnCancel;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                // Console.ReadLine may block forever in a terminal. A service
                // without stdin must still keep running until a stop signal.
                string? line = await Task.Run(Console.ReadLine).WaitAsync(stop.Token);
                if (line == null)
                {
                    await Task.Delay(Timeout.Infinite, stop.Token);
                    break;
                }

                string trimmed = line.Trim().TrimStart('\uFEFF');
                if (trimmed.Equals("/quit", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("quit", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("stop", StringComparison.OrdinalIgnoreCase))
                    break;

                if (trimmed.Length == 0) continue;
                var (_, output) = host.Admin.Execute(Protocol.PlayerRole.SuperAdmin, "CONSOLE", trimmed);
                Console.WriteLine(output);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
        }
        Console.WriteLine("[RimSphere.Server] Shutting down...");
        return 0;
    }
}
