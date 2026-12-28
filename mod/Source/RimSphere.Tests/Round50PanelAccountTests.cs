using System.Net;
using System.Text;
using System.Text.Json;
using RimSphere.Server;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round50PanelAccountTests
{
    private static HttpClient Client(RimSphereServerHost host)
    {
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{host.BoundWebPanelPort}") };
        http.DefaultRequestHeaders.Add("X-Requested-With", "RimSphere");
        return http;
    }

    private static async Task<HttpStatusCode> Login(HttpClient client, string username, string password)
    {
        using var reply = await client.PostAsync("/api/login", Body(new { username, password }));
        return reply.StatusCode;
    }

    // Match browser fetch: the panel reads requests with an explicit Content-Length.
    private static StringContent Body(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<HttpStatusCode> Change(HttpClient client, string username, string currentPassword,
        string newPassword = "", string? confirm = null)
    {
        using var reply = await client.PostAsync("/api/account",
            Body(new { username, currentPassword, newPassword, confirmPassword = confirm ?? newPassword }));
        return reply.StatusCode;
    }

    private static ServerConfig Config() => new()
    {
        BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:", EnableMotionPreview = false,
        EnableLanDiscovery = false, EnableWebPanel = true, WebPanelBindAddress = "127.0.0.1", WebPanelPort = 0
    };

    [Fact]
    public async Task ChangePersistsInvalidatesEverySessionAndKeepsRoomPassword()
    {
        var folder = Directory.CreateTempSubdirectory("rs-account-");
        try
        {
            var cfg = Config();
            cfg.ConfigFilePath = Path.Combine(folder.FullName, "server.json");
            cfg.Password = Guid.NewGuid().ToString("N");
            await using var host = new RimSphereServerHost(cfg, _ => { });
            host.Start();
            var old = cfg.WebPanelPassword;
            var next = Guid.NewGuid().ToString("N");
            using var one = Client(host);
            using var two = Client(host);
            Assert.Equal(HttpStatusCode.Unauthorized, await Change(one, "测试服主", old));
            Assert.Equal(HttpStatusCode.OK, await Login(one, "admin", old));
            Assert.Equal(HttpStatusCode.OK, await Login(two, "admin", old));
            var body = await one.GetStringAsync("/api/overview");
            Assert.DoesNotContain(old, body);
            using var overview = JsonDocument.Parse(body);
            var metrics = overview.RootElement.GetProperty("metrics");
            Assert.Equal(host.BoundPort, metrics.GetProperty("gamePort").GetInt32());
            Assert.Equal(host.BoundWebPanelPort, metrics.GetProperty("webPanelPort").GetInt32());
            Assert.Equal(cfg.MaxPlayers, metrics.GetProperty("maxPlayers").GetInt32());
            one.DefaultRequestHeaders.Clear();
            Assert.Equal(HttpStatusCode.Forbidden, await Change(one, "测试服主", old));
            one.DefaultRequestHeaders.Add("X-Requested-With", "RimSphere");
            Assert.Equal(HttpStatusCode.Forbidden, await Change(one, "测试服主", "invalid"));
            Assert.Equal(HttpStatusCode.BadRequest, await Change(one, "测试服主", old, next, old));
            Assert.Equal(HttpStatusCode.BadRequest, await Change(one, "  ", old));
            Assert.Equal(HttpStatusCode.OK, await Change(one, "测试服主", old));
            Assert.Equal(HttpStatusCode.Unauthorized, (await two.GetAsync("/api/me")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await one.GetAsync("/api/me")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, await Login(one, "测试服主", old));
            Assert.Equal(HttpStatusCode.OK, await Change(one, "测试服主", old, next));
            Assert.Equal(HttpStatusCode.Unauthorized, await Login(one, "测试服主", old));
            Assert.Equal(HttpStatusCode.OK, await Login(two, "测试服主", next));
            Assert.DoesNotContain(next, await two.GetStringAsync("/api/overview"));
            var reloaded = ServerConfig.LoadOrCreate(cfg.ConfigFilePath);
            Assert.Equal("测试服主", reloaded.WebPanelUsername);
            Assert.True(reloaded.WebPanelPassword == next && reloaded.Password == cfg.Password);
            reloaded.WebPanelPort = 0;
            await using var after = new RimSphereServerHost(reloaded, _ => { });
            after.Start();
            using var fresh = Client(after);
            Assert.Equal(HttpStatusCode.OK, await Login(fresh, "测试服主", next));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task FailedWriteKeepsSessionAndDesktopEditsInvalidateIt()
    {
        var cfg = Config();
        cfg.WebPanelPassword = Guid.NewGuid().ToString("N");
        await using var host = new RimSphereServerHost(cfg, _ => { });
        host.Start();
        using var http = Client(host);
        string old = cfg.WebPanelPassword;
        Assert.Equal(HttpStatusCode.OK, await Login(http, "admin", old));
        cfg.ConfigFilePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "bad\0path");
        Assert.Equal(HttpStatusCode.InternalServerError, await Change(http, "new", old, Guid.NewGuid().ToString("N")));
        Assert.True(cfg.WebPanelUsername == "admin" && cfg.WebPanelPassword == old);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/me")).StatusCode);
        cfg.ConfigFilePath = "";
        cfg.WebPanelUsername = "desktop";
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/me")).StatusCode);
    }
}
