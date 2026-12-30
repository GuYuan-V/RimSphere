using System.Text;
using System.Text.Json;
using RimSphere.Server;
using LocalCoopLab;

Console.OutputEncoding = Encoding.UTF8;
var profiles = new LinkProfile[]
{
    new("clean", 0, 0, 0, 0, 0),
    new("weak", 80, 35, 5, 512, 0),
    new("gap", 80, 35, 5, 512, 1750),
    new("slow", 150, 60, 10, 256, 0)
};
var mode = args.FirstOrDefault() ?? "test";
var selection = args.ElementAtOrDefault(1) ?? (mode == "test" ? "all" : "weak");
var runs = profiles.Where(p => p.Name == selection || selection == "all" && mode == "test").ToArray();
if (mode == "check" ? args.Length != 1 : runs.Length == 0 || mode is not ("test" or "serve"))
{
    Console.WriteLine("用法  LocalCoopLab check  或  LocalCoopLab test [all|clean|weak|gap|slow]  或  LocalCoopLab serve [clean|weak|slow|gap]");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    if (mode == "check")
    {
        await LinkChecks.Run(stop.Token);
        return 0;
    }
    var reports = new List<TrialResult>();
    foreach (var p in runs)
    {
        bool manual = mode == "serve";
        string? session = manual ? args.ElementAtOrDefault(2) : null;
        if (session != null && !Directory.Exists(session)) throw new DirectoryNotFoundException(session);
        bool fixedPorts = manual && session == null;
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = fixedPorts ? 35770 : 0, MaxPlayers = 2,
            DatabasePath = ":memory:", EnableLanDiscovery = false, EnforceModPolicy = manual,
            ServerName = "本机双端测试", ServerDescription = "本机弱网模拟测试房间",
            EnableMotionPreview = true
        }, _ => { }, sessionOnlySettlements: true);
        server.Start();
        await using var link = new LoopbackLink(server.BoundPort, p.Delay, p.Jitter, p.Loss, p.Kbps,
            listenPort: fixedPorts ? 35771 : 0);
        Console.WriteLine($"[{p.Name}] 单向 {p.Delay} ± {p.Jitter} ms，快传丢包 {p.Loss}%，" +
            (p.Kbps == 0 ? "不限速" : $"限速 {p.Kbps} kbit/s"));
        if (manual)
        {
            if (session != null)
                File.WriteAllLines(Path.Combine(session, "ports.txt"), [server.BoundPort.ToString(), link.Port.ToString()]);
            Console.WriteLine($"房主直连 127.0.0.1:{server.BoundPort}    队友走模拟网络 127.0.0.1:{link.Port}");
            if (session == null) Console.WriteLine("按 G 模拟 1.75 秒下行中断，按 Q 退出测试。请先让两个游戏断开连接。");
            else stop.CancelAfter(TimeSpan.FromMinutes(8));
            int clients = -1;
            long next = 0;
            bool interrupted = false;
            while (!stop.IsCancellationRequested)
            {
                if (session != null && File.Exists(Path.Combine(session, "server.stop"))) break;
                if (session != null && !interrupted && File.Exists(Path.Combine(session, "pause.flag")))
                {
                    link.PauseDownstream(1750);
                    interrupted = true;
                    Console.WriteLine("PAUSE 1750 ms");
                }
                if (session == null && !Console.IsInputRedirected && Console.KeyAvailable)
                {
                    var key = Console.ReadKey(true).Key;
                    if (key == ConsoleKey.Q) break;
                    if (key == ConsoleKey.G)
                    {
                        link.PauseDownstream(1750);
                        Console.WriteLine("队友下行中断 1.75 秒。");
                    }
                }
                int count = server.GetOnlinePlayersSnapshot().Count;
                if (count != clients || count != 0 && Environment.TickCount64 >= next)
                {
                    Console.WriteLine($"在线 {count}/2   弱网通道共转发 {link.TcpBytes / 1e6:F2} MB 主连接数据，" +
                        $"快传转发 {link.UdpForwarded}，丢弃 {link.UdpDropped}");
                    clients = count;
                    next = Environment.TickCount64 + 5000;
                }
                await Task.Delay(100, stop.Token);
            }
            return 0;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var result = await Trial.Run(server, link, p, timeout.Token);
        reports.Add(result);
        Console.WriteLine($"  最长指令往返 {result.CommandMs} ms，最长位置到达间隔 {result.LongestGapMs} ms，" +
            $"快传丢弃 {result.Dropped}，镜头切换和最终停步校验通过");
        Console.WriteLine($"  行走中最长停留  路线 {result.RouteHoldMs:F0} ms，坐标 {result.CoordinateHoldMs:F0} ms");
    }
    string folder = Path.Combine(AppContext.BaseDirectory, "reports");
    Directory.CreateDirectory(folder);
    var file = Path.Combine(folder, $"coop-{DateTime.Now:yyyyMMdd-HHmmss-fff}.json");
    await File.WriteAllTextAsync(file, JsonSerializer.Serialize(reports, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"双端模拟完成。报告 {file}");
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
catch (Exception ex)
{
    Console.Error.WriteLine("本机测试未完成。" + ex.Message);
    return 1;
}

namespace LocalCoopLab
{
    internal record LinkProfile(string Name, int Delay, int Jitter, int Loss, int Kbps, int PauseMs);
    internal record TrialResult(LinkProfile Profile, int CommandMs, int PeakPingMs, long LongestGapMs,
        double RouteHoldMs, double CoordinateHoldMs, int PreviewFrames, long Dropped, long Forwarded,
        long TcpBytes, int NearRows, int FarRows, int FarDeferred, int Replies, float FinalX);
}
