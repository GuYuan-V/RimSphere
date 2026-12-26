using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace CoopDesk;

internal sealed class GameLauncher
{
    private static readonly string Daily = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        @"AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios\Config");
    private static readonly string Lab = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RimSphere", "CoopLab");
    private readonly SemaphoreSlim gate = new(1, 1);
    private Process? ownerGame, friendGame;
    private string? activeGame;
    private bool activeFull;

    public string GameDir { get; set; } = @"D:\SteamLibrary\steamapps\common\RimWorld";
    public string? RunPath { get; private set; }
    public bool OwnerRunning => Running(ownerGame);
    public bool FriendRunning => Running(friendGame);
    public int ActiveCount
    {
        get
        {
            try { return ReadList(File.ReadAllBytes(Path.Combine(Daily, "ModsConfig.xml"))).Length; }
            catch { return 0; }
        }
    }

    private static bool Running(Process? game)
    {
        try { return game is { HasExited: false }; }
        catch (InvalidOperationException) { return false; }
    }

    public async Task StartAsync(bool full, bool owner, bool friend, CancellationToken token)
    {
        if (!owner && !friend) return;
        await gate.WaitAsync(token);
        try
        {
            var game = Path.TrimEndingDirectorySeparator(Path.GetFullPath(GameDir.Trim().Trim('"')));
            if (!File.Exists(Path.Combine(game, "RimWorld.exe")) ||
                !File.Exists(Path.Combine(game, @"Mods\RimSphere\1.7\Assemblies\RimSphere.dll")))
                throw new InvalidOperationException("请检查游戏目录和星环共境的安装位置。");
            if (OwnerRunning || FriendRunning)
            {
                if (full != activeFull || !StringComparer.OrdinalIgnoreCase.Equals(activeGame, game))
                    throw new InvalidOperationException("补开游戏时请保持相同的模组和游戏目录。两端都退出后可以切换。");
            }
            else
            {
                RunPath = await Task.Run(() => CreateRun(full, token), token);
                activeGame = game;
                activeFull = full;
            }
            token.ThrowIfCancellationRequested();
            bool startOwner = owner && !OwnerRunning;
            bool startFriend = friend && !FriendRunning;
            if (startOwner)
            {
                ownerGame?.Dispose();
                ownerGame = Launch(game, Path.Combine(RunPath!, "Owner"), true);
            }
            if (startOwner && startFriend)
            {
                await Task.Delay(TimeSpan.FromSeconds(full ? 12 : 3), token);
                if (!OwnerRunning) throw new InvalidOperationException("房主启动后已退出，请查看测试目录下的 Owner\\output.log。");
            }
            if (startFriend)
            {
                token.ThrowIfCancellationRequested();
                friendGame?.Dispose();
                friendGame = Launch(game, Path.Combine(RunPath!, "Friend"), false);
            }
        }
        finally { gate.Release(); }
    }

    public void CloseGames()
    {
        foreach (var game in new[] { friendGame, ownerGame })
        {
            if (game == null || !Running(game)) continue;
            try { game.Refresh(); game.CloseMainWindow(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }
    }

    private static string[] ReadList(byte[] data)
    {
        using var stream = new MemoryStream(data);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        return XDocument.Load(reader).Element("ModsConfigData")?.Element("activeMods")?.Elements("li")
            .Select(x => x.Value.Trim()).Where(x => x.Length > 0).ToArray() ?? [];
    }

    // Copy only the five audio sliders. Never import save paths or identity settings.
    private static string AudioPreferences()
    {
        string path = Path.Combine(Daily, "Prefs.xml");
        if (!File.Exists(path)) return "";
        try
        {
            using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var prefs = XElement.Load(reader);
            var settings = new List<XElement>();
            foreach (var key in new[] { "volumeMaster", "volumeGame", "volumeAmbient", "volumeMusic", "volumeUI" })
                if (float.TryParse(prefs.Element(key)?.Value, System.Globalization.CultureInfo.InvariantCulture,
                        out var value) && value is >= 0 and <= 1)
                    settings.Add(new XElement(key, value));
            return string.Join("\n", settings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException) { return ""; }
    }

    private static string CreateRun(bool full, CancellationToken token)
    {
        byte[] list;
        if (full)
        {
            list = File.ReadAllBytes(Path.Combine(Daily, "ModsConfig.xml"));
            var ids = ReadList(list);
            if (!ids.Contains("rimsphere.multiplayer", StringComparer.OrdinalIgnoreCase) ||
                !ids.Contains("brrainz.harmony", StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("日常配置缺少星环共境或 Harmony。未启用精简配置。");
        }
        else list = Encoding.UTF8.GetBytes(Minimal);

        var run = Path.Combine(Lab, $"Play-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}");
        if (run.Contains('=') || Directory.Exists(run))
            throw new InvalidOperationException("无法新建独立测试目录，请检查目录名称中是否包含等号。");
        var audio = AudioPreferences();
        foreach (var role in new[] { "Owner", "Friend" })
        {
            token.ThrowIfCancellationRequested();
            bool owner = role == "Owner";
            var config = Path.Combine(run, role, "Config");
            Directory.CreateDirectory(config);
            File.WriteAllBytes(Path.Combine(config, "ModsConfig.xml"), list);
            if (full) CopyPreferences(config, token);
            File.WriteAllText(Path.Combine(config, "Prefs.xml"), $"""
                <?xml version="1.0" encoding="utf-8"?>
                <PrefsData>
                  <fullscreen>False</fullscreen>
                  <screenWidth>1152</screenWidth><screenHeight>768</screenHeight>
                  <windowPositionX>{(owner ? 8 : 1160)}</windowPositionX><windowPositionY>45</windowPositionY>
                  <scaleRelativeToSystem>False</scaleRelativeToSystem><uiScale>1</uiScale>
                  <runInBackground>True</runInBackground>
                  {audio}
                  <langFolderName>ChineseSimplified (简体中文)</langFolderName>
                </PrefsData>
                """);
            File.WriteAllText(Path.Combine(config, "Mod_RimSphere_RimSphereMod.xml"), $"""
                <?xml version="1.0" encoding="utf-8"?>
                <SettingsBlock>
                  <ModSettings Class="RimSphere.Client.RimSphereSettings">
                    <playerName>{role}</playerName><lastServerAddress>127.0.0.1:{(owner ? 35770 : 35771)}</lastServerAddress>
                    <autoReconnectOnLoad>False</autoReconnectOnLoad><allowCoopJoinDefault>True</allowCoopJoinDefault>
                  </ModSettings>
                </SettingsBlock>
                """);
        }
        return run;
    }

    private static void CopyPreferences(string config, CancellationToken token)
    {
        foreach (string source in Directory.EnumerateFiles(Daily, "Mod_*.xml"))
        {
            string name = Path.GetFileName(source);
            if (Regex.IsMatch(name, @"^Mod_[0-9]+_", RegexOptions.IgnoreCase) &&
                !Regex.IsMatch(name, "RimSaves|RimSphere", RegexOptions.IgnoreCase))
                CopyXml(source, config);
        }
        var hud = Path.Combine(Daily, "RimHUD");
        if (!Directory.Exists(hud) || File.GetAttributes(hud).HasFlag(FileAttributes.ReparsePoint)) return;
        foreach (string source in Directory.EnumerateFiles(hud, "*.xml"))
            CopyXml(source, Path.Combine(config, "RimHUD"));

        void CopyXml(string source, string destination)
        {
            token.ThrowIfCancellationRequested();
            if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint)) return;
            // Only numeric workshop preferences and HUD layouts. Leave account-bearing files alone.
            byte[] data = File.ReadAllBytes(source);
            using var stream = new MemoryStream(data);
            using var reader = new StreamReader(stream);
            if (Regex.IsMatch(reader.ReadToEnd(),
                @"password|passwd|credential|token|secret|api[_-]?key|account|steam[_-]?id|player[_-]?id|authorization|cookie",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return;
            Directory.CreateDirectory(destination);
            File.WriteAllBytes(Path.Combine(destination, Path.GetFileName(source)), data);
        }
    }

    private const string Minimal = """
        <?xml version="1.0" encoding="utf-8"?>
        <ModsConfigData>
          <version>1.7.5041 rev1065</version>
          <activeMods>
            <li>brrainz.harmony</li>
            <li>ludeon.rimworld</li>
            <li>rimsphere.multiplayer</li>
          </activeMods>
          <knownExpansions>
            <li>ludeon.rimworld.royalty</li>
            <li>ludeon.rimworld.ideology</li>
            <li>ludeon.rimworld.biotech</li>
            <li>ludeon.rimworld.anomaly</li>
            <li>ludeon.rimworld.odyssey</li>
          </knownExpansions>
        </ModsConfigData>
        """;

    // Let the game own real log handles so it can outlive the desktop tool.
    // Restrict inheritance to these three handles, including when another thread is busy.
    private static Process Launch(string game, string profile, bool quick)
    {
        var exe = Path.Combine(game, "RimWorld.exe");
        var command = new StringBuilder($"\"{exe}\" \"-savedatafolder={profile}\" -NoFileLog -NoCrashDialog");
        if (quick) command.Append(" -quicktest");
        using var input = CreateFile("NUL", 0x80000000, 3, 0, 3, 0, 0);
        using var output = File.OpenHandle(Path.Combine(profile, "output.log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        using var errors = File.OpenHandle(Path.Combine(profile, "errors.log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        if (input.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        foreach (var handle in new[] { input, output, errors })
            if (!SetHandleInformation(handle, 1, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        nint[] handles = [input.DangerousGetHandle(), output.DangerousGetHandle(), errors.DangerousGetHandle()];
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(checked((nint)size));
        var buffer = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
        bool ready = false;
        try
        {
            Marshal.Copy(handles, 0, buffer, handles.Length);
            ready = InitializeProcThreadAttributeList(list, 1, 0, ref size);
            if (!ready || !UpdateProcThreadAttribute(list, 0, 0x20002, buffer, (nuint)(handles.Length * IntPtr.Size), 0, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var info = new StartupInfoEx
            {
                Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100, In = handles[0],
                Out = handles[1], Err = handles[2], AttributeList = list
            };
            if (!CreateProcess(exe, command, 0, 0, true, 0x00080000, 0, game, ref info, out var process))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var gameProcess = Process.GetProcessById(process.Pid);
                _ = gameProcess.Handle;
                return gameProcess;
            }
            finally { CloseHandle(process.Thread); CloseHandle(process.Process); }
        }
        finally
        {
            if (ready) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(list);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Cols, Rows, Fill, Flags;
        public short ShowWindow, ReservedLength;
        public nint ReservedData, In, Out, Err, AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public nint Process, Thread; public int Pid, Tid; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint attrs, uint mode, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(SafeFileHandle file, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attr, nint value, nuint bytes, nint oldValue, nint result);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string app, StringBuilder cmd, nint processAttrs, nint threadAttrs,
        bool inherit, uint flags, nint env, string dir, ref StartupInfoEx startup, out ProcessInfo process);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
