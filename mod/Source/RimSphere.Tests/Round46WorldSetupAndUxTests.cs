using System.Net;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round46WorldSetupAndUxTests
{
    private static async Task<T> WaitFor<T>(RimSphereClientTransport link, int timeoutMs = 5000) where T : class, IPacket
    {
        long end = Environment.TickCount64 + timeoutMs;
        T? found = null;
        do
        {
            link.DrainEvents(ev => { if (found == null && ev.PacketData is T p) found = p; });
            if (found != null) return found;
            await Task.Delay(10);
        } while (Environment.TickCount64 < end);
        throw new TimeoutException($"No {typeof(T).Name} received");
    }

    private static async Task<ServerNoticePacket> WaitForNotice(RimSphereClientTransport link, string code, int timeoutMs = 5000)
    {
        long end = Environment.TickCount64 + timeoutMs;
        ServerNoticePacket? found = null;
        do
        {
            link.DrainEvents(ev =>
            {
                if (found == null && ev.PacketData is ServerNoticePacket n && n.Code == code)
                    found = n;
            });
            if (found != null) return found;
            await Task.Delay(10);
        } while (Environment.TickCount64 < end);
        throw new TimeoutException($"No ServerNotice({code}) received");
    }

    [Fact]
    public void FakeIpDetection_IdentifiesClashTunRangeOnly()
    {
        Assert.True(PublicRoomListing.IsFakeIp(IPAddress.Parse("198.18.1.34")));
        Assert.True(PublicRoomListing.IsFakeIp(IPAddress.Parse("198.19.255.254")));
        Assert.False(PublicRoomListing.IsFakeIp(IPAddress.Parse("198.20.0.1")));
        Assert.False(PublicRoomListing.IsFakeIp(IPAddress.Parse("192.168.1.1")));
        Assert.False(PublicRoomListing.IsFakeIp(IPAddress.Parse("93.184.216.34")));
    }

    [Fact]
    public void PacketWireCompatibility_HelloWelcomeAndSettlementRegisterRoundTrip()
    {
        var hello = new HelloPacket
        {
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            GameVersion = "1.7.5041",
            SupportsRoomInfo = true,
            SupportsWorldSetup = true,
            SupportsMotionPreview = true,
            SupportsWalkRoutes = true
        };
        var decodedHello = Assert.IsType<HelloPacket>(PacketRegistry.DeserializePayload(hello.Type, PacketRegistry.SerializePayload(hello)));
        Assert.True(decodedHello.SupportsRoomInfo);
        Assert.True(decodedHello.SupportsWorldSetup);
        Assert.True(decodedHello.SupportsMotionPreview);
        Assert.True(decodedHello.SupportsWalkRoutes);

        var welcome = new WelcomePacket
        {
            ServerName = "Test",
            AssignedPlayerId = "p1",
            IssuedAuthToken = "tok",
            Role = PlayerRole.SuperAdmin,
            SupportsWorldPointer = true,
            SupportsTravel = true,
            ServerBlockDevMode = true,
            WorldNeedsSetup = true,
            WorldParams = new WorldParamsDto
            {
                SeedString = "alpha",
                PlanetCoverage = 0.5f,
                StorytellerDefName = "Randy",
                DifficultyDefName = "LosingIsFun",
                DefaultMapSize = 300
            }
        };
        var decodedWelcome = Assert.IsType<WelcomePacket>(PacketRegistry.DeserializePayload(welcome.Type, PacketRegistry.SerializePayload(welcome)));
        Assert.True(decodedWelcome.WorldNeedsSetup);
        Assert.True(decodedWelcome.ServerBlockDevMode);
        Assert.Equal("Randy", decodedWelcome.WorldParams.StorytellerDefName);
        Assert.Equal("LosingIsFun", decodedWelcome.WorldParams.DifficultyDefName);
        Assert.Equal(300, decodedWelcome.WorldParams.DefaultMapSize);

        var reg = new SettlementRegisterPacket
        {
            SettlementKey = "stl_1",
            SettlementName = "Base",
            TileId = 100,
            LayerId = 0,
            CoopOpen = true,
            MapChanged = false,
            WorldSetup = welcome.WorldParams
        };
        var decodedReg = Assert.IsType<SettlementRegisterPacket>(PacketRegistry.DeserializePayload(reg.Type, PacketRegistry.SerializePayload(reg)));
        Assert.NotNull(decodedReg.WorldSetup);
        Assert.Equal("alpha", decodedReg.WorldSetup!.SeedString);
        Assert.Equal("Randy", decodedReg.WorldSetup.StorytellerDefName);
        Assert.Equal(300, decodedReg.WorldSetup.DefaultMapSize);

        // Legacy MapChanged-only packet remains compatible.
        var legacyReg = new SettlementRegisterPacket
        {
            SettlementKey = "stl_legacy",
            SettlementName = "Legacy",
            TileId = 42,
            MapChanged = true
        };
        var decodedLegacy = Assert.IsType<SettlementRegisterPacket>(PacketRegistry.DeserializePayload(legacyReg.Type, PacketRegistry.SerializePayload(legacyReg)));
        Assert.True(decodedLegacy.MapChanged);
        Assert.Null(decodedLegacy.WorldSetup);
    }

    [Fact]
    public async Task FirstPlayerInitializesWorld_SyncsAdmin_SupportsResetWorld_AndLocalizesRejects()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rimsphere_r46_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "server.json");
        try
        {
            var cfg = ServerConfig.LoadOrCreate(cfgPath);
            cfg.BindAddress = "127.0.0.1";
            cfg.Port = 0;
            cfg.Password = "secret123";
            cfg.DatabasePath = ":memory:";
            cfg.EnableLanDiscovery = false;
            cfg.EnableMotionPreview = false;
            cfg.EnforceModPolicy = false;
            cfg.Save(cfgPath);

            Assert.True(cfg.BlockDevMode);
            Assert.False(cfg.WorldInitialized);

            await using var server = new RimSphereServerHost(cfg, _ => { });
            server.Start();

            // Wrong password returns localized Chinese message.
            using (var badPwd = new RimSphereClientTransport())
            {
                badPwd.Connect("127.0.0.1", server.BoundPort, new HelloPacket
                {
                    GameVersion = "1.7.5041",
                    DisplayName = "WrongPwd",
                    Password = "nope",
                    SupportsWorldSetup = true
                });
                var rej = await WaitFor<RejectPacket>(badPwd);
                Assert.Equal(RejectReason.WrongPassword, rej.Reason);
                Assert.Contains("密码错误", rej.Detail);
            }

            // First player connects -> auto-promoted to SuperAdmin, synced into Config.AdminPlayerIds, and gets WorldNeedsSetup = true.
            using var p1 = new RimSphereClientTransport();
            p1.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = "steam_76561198000000111",
                DisplayName = "Owner",
                Password = "secret123",
                RequestedMode = PlayMode.Independent,
                SupportsRoomInfo = true,
                SupportsWorldSetup = true
            });
            var w1 = await WaitFor<WelcomePacket>(p1);
            Assert.Equal(PlayerRole.SuperAdmin, w1.Role);
            Assert.True(w1.WorldNeedsSetup);
            Assert.True(w1.ServerBlockDevMode);
            Assert.Contains("steam_76561198000000111", server.Config.AdminPlayerIds);
            Assert.Contains("steam_76561198000000111", ServerConfig.LoadOrCreate(cfgPath).AdminPlayerIds);

            // First player submits custom world setup on settlement registration.
            p1.Send(new SettlementRegisterPacket
            {
                SettlementKey = "stl_owner_1",
                SettlementName = "Alpha",
                TileId = 123,
                LayerId = 0,
                CoopOpen = true,
                WorldSetup = new WorldParamsDto
                {
                    WorldName = "AlphaWorld",
                    SeedString = "custom-seed",
                    PlanetCoverage = 0.5f,
                    Rainfall = 3,
                    Temperature = 1,
                    Population = 2,
                    LandmarkDensity = 2,
                    Pollution = 0.1f,
                    StorytellerDefName = "Randy",
                    DifficultyDefName = "LosingIsFun",
                    DefaultMapSize = 300
                }
            });
            await WaitForNotice(p1, "WORLD_LOCKED");
            Assert.True(server.IsWorldInitialized);
            Assert.Equal("custom-seed", server.Config.WorldParams.SeedString);
            Assert.Equal("Randy", server.Config.WorldParams.StorytellerDefName);
            Assert.Equal(300, server.Config.WorldParams.DefaultMapSize);

            // Second player connects -> receives locked world params with WorldNeedsSetup = false.
            using var p2 = new RimSphereClientTransport();
            p2.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = "steam_76561198000000222",
                DisplayName = "Friend",
                Password = "secret123",
                RequestedMode = PlayMode.Independent,
                SupportsRoomInfo = true,
                SupportsWorldSetup = true
            });
            var w2 = await WaitFor<WelcomePacket>(p2);
            Assert.Equal(PlayerRole.Player, w2.Role);
            Assert.False(w2.WorldNeedsSetup);
            Assert.Equal("custom-seed", w2.WorldParams.SeedString);
            Assert.Equal("Randy", w2.WorldParams.StorytellerDefName);
            Assert.Equal("LosingIsFun", w2.WorldParams.DifficultyDefName);
            Assert.Equal(300, w2.WorldParams.DefaultMapSize);

            // /reset-world without confirm refuses; with confirm clears settlements & world while keeping accounts.
            var (guardOk, guardMsg) = server.Admin.Execute(PlayerRole.SuperAdmin, w1.AssignedPlayerId, "/reset-world");
            Assert.False(guardOk);
            Assert.Contains("confirm", guardMsg);

            var (deniedOk, _) = server.Admin.Execute(PlayerRole.Admin, "other", "/reset-world confirm");
            Assert.False(deniedOk);

            var (rstOk, rstMsg) = server.Admin.Execute(PlayerRole.SuperAdmin, w1.AssignedPlayerId, "/reset-world confirm");
            Assert.True(rstOk);
            Assert.Contains("1 个殖民地", rstMsg);
            await WaitForNotice(p2, "WORLD_RESET");
            Assert.False(server.IsWorldInitialized);
            Assert.Empty(server.Database.GetAllSettlements());

            // Admin revoke updates Config.AdminPlayerIds cleanly.
            var (revOk, _) = server.SetPlayerAdminRole("steam_76561198000000111", isAdmin: false, "GUI");
            Assert.True(revOk);
            Assert.DoesNotContain("steam_76561198000000111", server.Config.AdminPlayerIds);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WebAdminPanel_EnforcesAuthCsrfRateLimit_ServesMetrics_Chat_Admin_AndWorldReset()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rimsphere_web_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "server.json");
        try
        {
            var cfg = ServerConfig.LoadOrCreate(cfgPath);
            cfg.BindAddress = "127.0.0.1";
            cfg.Port = 0;
            cfg.DatabasePath = ":memory:";
            cfg.EnableLanDiscovery = false;
            cfg.EnableMotionPreview = false;
            cfg.EnforceModPolicy = false;
            cfg.EnableWebPanel = true;
            cfg.WebPanelBindAddress = "127.0.0.1";
            cfg.WebPanelPort = 0;
            cfg.WebPanelUsername = "admin";
            cfg.WebPanelPassword = ""; // Empty -> auto-generated!
            cfg.Save(cfgPath);

            await using var server = new RimSphereServerHost(cfg, _ => { });
            server.Start();
            Assert.True(server.BoundWebPanelPort > 0);
            Assert.False(string.IsNullOrWhiteSpace(server.Config.WebPanelPassword));
            string pwd = server.Config.WebPanelPassword;
            string baseUrl = $"http://127.0.0.1:{server.BoundWebPanelPort}";

            using var handler = new System.Net.Http.HttpClientHandler { UseCookies = false };
            using var http = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

            // Unauthenticated API -> 401
            var unauth = await http.GetAsync(baseUrl + "/api/overview");
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            // Wrong password -> 401
            var badLogin = await http.PostAsync(baseUrl + "/api/login",
                new System.Net.Http.StringContent("""{"username":"admin","password":"wrong"}""", System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);

            // Valid login -> 200 with HttpOnly cookie
            string goodJson = System.Text.Json.JsonSerializer.Serialize(new { username = "admin", password = pwd });
            var goodLogin = await http.PostAsync(baseUrl + "/api/login",
                new System.Net.Http.StringContent(goodJson, System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, goodLogin.StatusCode);
            string setCookie = goodLogin.Headers.GetValues("Set-Cookie").First();
            Assert.Contains("HttpOnly", setCookie);
            Assert.Contains("SameSite=Strict", setCookie);
            string cookiePair = setCookie.Split(';')[0];

            // Connect a real client so metrics & chat broadcast are verified end-to-end
            using var p1 = new RimSphereClientTransport();
            p1.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = "steam_76561198000000333",
                DisplayName = "WebTester",
                SupportsWorldSetup = true
            });
            await WaitFor<WelcomePacket>(p1);

            // Authenticated GET /api/overview -> 200 with live player
            using (var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, baseUrl + "/api/overview"))
            {
                req.Headers.Add("Cookie", cookiePair);
                var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                string body = await resp.Content.ReadAsStringAsync();
                Assert.Contains("WebTester", body);
            }

            // CSRF check: POST /api/chat without X-Requested-With -> 403
            using (var csrfReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, baseUrl + "/api/chat"))
            {
                csrfReq.Headers.Add("Cookie", cookiePair);
                csrfReq.Content = new System.Net.Http.StringContent("""{"text":"hi","announce":false}""", System.Text.Encoding.UTF8, "application/json");
                var resp = await http.SendAsync(csrfReq);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            }

            // Authenticated POST /api/chat with X-Requested-With -> broadcasts to client & logs in chat ring
            using (var chatReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, baseUrl + "/api/chat"))
            {
                chatReq.Headers.Add("Cookie", cookiePair);
                chatReq.Headers.Add("X-Requested-With", "RimSphere");
                chatReq.Content = new System.Net.Http.StringContent("""{"text":"你好全服","announce":false}""", System.Text.Encoding.UTF8, "application/json");
                var resp = await http.SendAsync(chatReq);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            }
            var chatPkt = await WaitFor<ChatBroadcastPacket>(p1);
            Assert.Equal("你好全服", chatPkt.Text);
            Assert.Contains(server.GetRecentChat(), c => c.Text == "你好全服");

            // Grant & revoke admin via web API
            using (var admReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, baseUrl + "/api/player/action"))
            {
                admReq.Headers.Add("Cookie", cookiePair);
                admReq.Headers.Add("X-Requested-With", "RimSphere");
                admReq.Content = new System.Net.Http.StringContent("""{"action":"grant_admin","playerId":"steam_76561198000000333"}""", System.Text.Encoding.UTF8, "application/json");
                var resp = await http.SendAsync(admReq);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            }
            Assert.Contains("steam_76561198000000333", server.Config.AdminPlayerIds);

            // Reset world via web API
            using (var rstReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, baseUrl + "/api/world/reset"))
            {
                rstReq.Headers.Add("Cookie", cookiePair);
                rstReq.Headers.Add("X-Requested-With", "RimSphere");
                rstReq.Content = new System.Net.Http.StringContent("{}", System.Text.Encoding.UTF8, "application/json");
                var resp = await http.SendAsync(rstReq);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            }
            Assert.False(server.IsWorldInitialized);

            // Brute-force protection triggers 429 after 8 failures from same IP
            HttpStatusCode lastStatus = HttpStatusCode.OK;
            for (int i = 0; i < 9; i++)
            {
                var r = await http.PostAsync(baseUrl + "/api/login",
                    new System.Net.Http.StringContent("""{"username":"admin","password":"bad"}""", System.Text.Encoding.UTF8, "application/json"));
                lastStatus = r.StatusCode;
            }
            Assert.Equal(HttpStatusCode.TooManyRequests, lastStatus);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
