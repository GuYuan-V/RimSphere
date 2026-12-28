using System.Net.Sockets;
using System.Reflection;
using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round53LogOptimizationTests
{
    [Fact]
    public async Task RawTcpProbe_DoesNotLogIncomingConnectionWhenVerboseLogsDisabled()
    {
        var logs = new List<string>();
        var config = new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnableLanDiscovery = false,
            EnableMotionPreview = false
        };
        Assert.False(config.VerboseLogs);

        await using var host = new RimSphereServerHost(config, msg => { lock (logs) logs.Add(msg); });
        host.Start();

        using (var client = new TcpClient())
        {
            await client.ConnectAsync("127.0.0.1", host.BoundPort);
            client.Client.LingerState = new LingerOption(true, 0);
        }
        await Task.Delay(250);

        Assert.DoesNotContain(logs, l => l.Contains("Incoming TCP connection", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, l => l.Contains("本段往返最高", StringComparison.Ordinal));
        Assert.DoesNotContain(host.GetRecentLogs(), l => l.Contains("Incoming TCP connection", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VerboseLogCommand_TogglesFlagAndLogsIncomingTcpWhenEnabled()
    {
        var logs = new List<string>();
        var config = new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnableLanDiscovery = false,
            EnableMotionPreview = false
        };

        await using var host = new RimSphereServerHost(config, msg => { lock (logs) logs.Add(msg); });
        host.Start();

        var (okStatus, statusMsg) = host.Admin.Execute(PlayerRole.Admin, "admin", "/verboselog");
        Assert.True(okStatus);
        Assert.Contains("已关闭", statusMsg);

        var (okOn, _) = host.Admin.Execute(PlayerRole.Admin, "admin", "/verboselog on");
        Assert.True(okOn);
        Assert.True(config.VerboseLogs);

        using (var client = new TcpClient())
        {
            await client.ConnectAsync("127.0.0.1", host.BoundPort);
        }
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            lock (logs)
            {
                if (logs.Any(l => l.Contains("Incoming TCP connection", StringComparison.Ordinal)))
                    break;
            }
            await Task.Delay(30);
        }
        Assert.Contains(logs, l => l.Contains("Incoming TCP connection", StringComparison.Ordinal));

        var (okOff, _) = host.Admin.Execute(PlayerRole.Admin, "admin", "/verboselog off");
        Assert.True(okOff);
        Assert.False(config.VerboseLogs);
    }

    [Fact]
    public async Task ConsecutiveDuplicateServerLogs_FoldWithCountSuffix()
    {
        var sink = new List<string>();
        var config = new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnableLanDiscovery = false,
            EnableMotionPreview = false
        };

        await using var host = new RimSphereServerHost(config, msg => { lock (sink) sink.Add(msg); });
        var logField = typeof(RimSphereServerHost).GetField("_log", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var logAction = (Action<string>)logField.GetValue(host)!;

        logAction("[Test] Repeated notice");
        logAction("[Test] Repeated notice");
        logAction("[Test] Repeated notice");

        var recent = host.GetRecentLogs();
        Assert.Single(recent);
        Assert.EndsWith("[Test] Repeated notice (×3)", recent[0]);
        Assert.Single(sink);
    }
}
