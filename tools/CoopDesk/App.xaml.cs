using System.Windows;

namespace CoopDesk;

public partial class App : Application
{
#if DEBUG
    internal static bool Checking => Environment.GetCommandLineArgs().Contains("--check");
#else
    internal static bool Checking => false;
#endif
    internal static readonly string CheckPrefix = Path.Combine(Path.GetTempPath(), $"RimSphereDeskCheck-{Environment.ProcessId}");

    private Mutex? _instance;
    protected override void OnStartup(StartupEventArgs e)
    {
        if (!Checking && e.Args.Contains("--check")) { Shutdown(2); return; }
        string suffix = Checking ? ".Check." + Environment.ProcessId : "";
        _instance = new Mutex(true, @"Local\RimSphere.CoopDesk" + suffix, out bool first);
        if (!first)
        {
            MessageBox.Show("联机测试台已打开，请切回原窗口。", "星环共境");
            _instance.Dispose();
            _instance = null;
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }
    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
