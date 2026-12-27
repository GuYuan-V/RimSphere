using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round34ModPickerAndConfigPortabilityTests
{
    [Fact]
    public void PortableServerConfig_DropInRoundtripMatchesServerConfig()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rimsphere_cfg_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var portable = new ServerConfigExport.PortableServerConfig
            {
                ServerName = "测试联机服",
                ServerDescription = "导出导入测试",
                BindAddress = "0.0.0.0",
                Port = 25999,
                MaxPlayers = 16,
                Password = "secret-password",
                BlockDevMode = true,
                EnforceModPolicy = true,
                CoopJoinRejectCooldownSeconds = 45,
                NewColonyProtectionHours = 12,
                WarPrepMinutes = 20,
                RequiredMods =
                [
                    new ModDescriptor
                    {
                        PackageId = "ceteam.combatextended",
                        Name = "Combat Extended",
                        Version = "1.7.0",
                        WorkshopId = 2890901044UL,
                        Category = ModCategory.CoreContent,
                        LoadOrderIndex = 1
                    }
                ],
                ModPolicy = new ModPolicyConfig
                {
                    RequireCoreLoadOrderMatch = true,
                    AutoAllowClientOptionalMods = true,
                    ExemptAdminsFromBlockedMods = false,
                    BlockedModIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Some.CheatMod" },
                    ClientOptionalAllowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "jaxe.rimhud" }
                },
                AdminPlayerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "steam_76561198000000001" }
            };

            string jsonNoPwd = ServerConfigExport.Serialize(portable, includePassword: false);
            string jsonWithPwd = ServerConfigExport.Serialize(portable, includePassword: true);

            Assert.DoesNotContain("secret-password", jsonNoPwd);
            Assert.Contains("secret-password", jsonWithPwd);

            string cfgPath = Path.Combine(tempDir, "server.json");
            File.WriteAllText(cfgPath, jsonNoPwd);
            var loaded = ServerConfig.LoadOrCreate(cfgPath);

            Assert.Equal("测试联机服", loaded.ServerName);
            Assert.Equal(25999, loaded.Port);
            Assert.Equal(16, loaded.MaxPlayers);
            Assert.Equal(string.Empty, loaded.Password);
            Assert.True(loaded.BlockDevMode);
            Assert.False(loaded.ModPolicy.ExemptAdminsFromBlockedMods);
            Assert.Single(loaded.RequiredMods);
            Assert.Equal("ceteam.combatextended", loaded.RequiredMods[0].PackageId);
            Assert.Equal(2890901044UL, loaded.RequiredMods[0].WorkshopId);
            Assert.Contains("some.cheatmod", loaded.ModPolicy.BlockedModIds);
            Assert.Contains("steam_76561198000000001", loaded.AdminPlayerIds);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TryDeserialize_ValidatesClampsAndNormalizesModIds()
    {
        Assert.False(ServerConfigExport.TryDeserialize("{not-json", out _, out _));
        Assert.False(ServerConfigExport.TryDeserialize("   ", out _, out _));

        string raw = """
        {
          "ServerName": "",
          "Port": 99999,
          "MaxPlayers": 999,
          "ModPolicy": {
            "BlockedModIds": ["  Mod.A  ", "mod.a", ""],
            "ClientOptionalAllowlist": ["HUD.Mod", "hud.mod"]
          }
        }
        """;
        Assert.True(ServerConfigExport.TryDeserialize(raw, out var cfg, out var err), err);
        Assert.NotNull(cfg);
        Assert.Equal("星环共境", cfg!.ServerName);
        Assert.Equal(ProtocolConstants.DefaultPort, cfg.Port);
        Assert.Equal(256, cfg.MaxPlayers);
        Assert.Single(cfg.ModPolicy.BlockedModIds);
        Assert.Contains("mod.a", cfg.ModPolicy.BlockedModIds);
        Assert.Single(cfg.ModPolicy.ClientOptionalAllowlist);
        Assert.Contains("hud.mod", cfg.ModPolicy.ClientOptionalAllowlist);
    }

    [Fact]
    public void ResolveModInput_ResolvesWorkshopIdAndLowercasesPackageId()
    {
        var map = new Dictionary<ulong, string> { [2890901044UL] = "CETeam.CombatExtended" };
        Assert.Equal("ceteam.combatextended", ServerConfigExport.ResolveModInput(" 2890901044 ", map));
        Assert.Equal("999999999", ServerConfigExport.ResolveModInput("999999999", map));
        Assert.Equal("author.mymod", ServerConfigExport.ResolveModInput(" Author.MyMod ", map));
        Assert.Equal(string.Empty, ServerConfigExport.ResolveModInput("   ", map));
    }

    [Fact]
    public async Task ApplyLiveConfigUpdate_RespectsUpdateRequiredModsFlag()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rimsphere_live_req_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string cfgPath = Path.Combine(tempDir, "server.json");
            var cfg = ServerConfig.LoadOrCreate(cfgPath);
            cfg.Port = 0;
            cfg.DatabasePath = ":memory:";
            cfg.RequiredMods = [new ModDescriptor { PackageId = "mod.one", Name = "One", Category = ModCategory.CoreContent }];

            await using var host = new RimSphereServerHost(cfg, _ => { });
            var dtoNoReq = cfg.ToLiveDto();
            Assert.Equal(1, dtoNoReq.RequiredModsCount);
            dtoNoReq.UpdateRequiredMods = false;
            dtoNoReq.RequiredMods = new();
            var (ok1, _) = host.ApplyLiveConfigUpdate(dtoNoReq, "admin");
            Assert.True(ok1);
            Assert.Single(cfg.RequiredMods);

            var dtoWithReq = cfg.ToLiveDto();
            dtoWithReq.UpdateRequiredMods = true;
            dtoWithReq.RequiredMods =
            [
                new ModDescriptor { PackageId = "mod.alpha", Name = "Alpha", Category = ModCategory.CoreContent },
                new ModDescriptor { PackageId = "mod.beta", Name = "Beta", Category = ModCategory.CoreContent }
            ];
            var (ok2, _) = host.ApplyLiveConfigUpdate(dtoWithReq, "admin");
            Assert.True(ok2);
            Assert.Equal(2, cfg.RequiredMods.Count);
            Assert.Equal(2, cfg.ToLiveDto().RequiredModsCount);

            var reloaded = ServerConfig.LoadOrCreate(cfgPath);
            Assert.Equal(2, reloaded.RequiredMods.Count);
            Assert.Equal("mod.alpha", reloaded.RequiredMods[0].PackageId);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
