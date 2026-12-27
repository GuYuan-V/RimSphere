using RimSphere.Compat.Api;
using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class MultiModPolicyTests
{
    [Theory]
    [InlineData("17.1", "17.2", "", "", false)]
    [InlineData("17.1", "17.1", "0102", "0103", false)]
    [InlineData("", "", "0102", "0102", true)]
    [InlineData("", "", "", "0102", true)]
    public void ComparesGameplayModsEvenWithoutWorkshopVersions(string v1, string v2, string a, string b, bool match)
    {
        var host = new ModDescriptor { PackageId = "CETeam.CombatExtended", Version = v1, ContentId = a };
        var local = new ModDescriptor { PackageId = "ceteam.combatextended", Version = v2, ContentId = b, Category = ModCategory.ClientOptional };
        var report = ModPolicyEvaluator.Evaluate([host], [local], new());
        Assert.Equal(match, report.IsCompatible);
        Assert.Equal(match ? 0 : 1, report.DifferentMods.Count);
        Assert.Empty(report.AllowedClientOnlyMods);
        Assert.False(ModPolicyEvaluator.Evaluate([host], [local, local], new()).IsCompatible);
    }

    [Theory]
    [InlineData("pack.cnweapons")]
    [InlineData("pack.zhuangjia")]
    [InlineData("pack.zh")]
    [InlineData("unlimitedhugs.allowtool")]
    [InlineData("uuugggg.replacestuff")]
    [InlineData("void.charactereditor")]
    public void DoesNotSkipGameplayBasedOnName(string package)
    {
        var m = new ModDescriptor { PackageId = package, Category = ModCategory.CoreContent, ContentId = "ab01" };
        Assert.False(ModPolicyEvaluator.IsClientOptional(m, new()));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void CanReadOldHelloToExplainRequiredUpgrade(ushort version)
    {
        var hello = new HelloPacket { ProtocolVersion = version, ActiveMods = [
            new() { PackageId = "a", ContentId = "a1" }, new() { PackageId = "b", ContentId = "a2" }] };
        var read = Assert.IsType<HelloPacket>(PacketRegistry.DeserializePayload(hello.Type, PacketRegistry.SerializePayload(hello)));
        Assert.Equal(version, read.ProtocolVersion);
        Assert.Equal("b", read.ActiveMods[1].PackageId);
        Assert.Equal(version >= 5 ? "a1" : "", read.ActiveMods[0].ContentId);
    }

    [Fact]
    public void Evaluate_AllowsClientOnlyUiAndChineseMods_WithZeroMismatch()
    {
        var policy = new ModPolicyConfig();
        policy.ClientOptionalAllowlist.Add("jaxe.rimhud");
        var serverMods = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Name = "Core", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "brrainz.harmony", Name = "Harmony", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
            new() { PackageId = "vanillaexpanded.vwe", Name = "VE Weapons", Category = ModCategory.CoreContent, LoadOrderIndex = 2 },
            new() { PackageId = "rimsphere.multiplayer", Name = "RimSphere", Category = ModCategory.ClientOptional, LoadOrderIndex = 3 }
        };

        // Client has identical core mods PLUS extra Chinese translations, RimHUD, Camera+, and a pure texture mod.
        var clientMods = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Name = "Core", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "brrainz.harmony", Name = "Harmony", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
            new() { PackageId = "jaxe.rimhud", Name = "RimHUD", Category = ModCategory.CoreContent, LoadOrderIndex = 2 }, // allowlisted by packageId
            new() { PackageId = "vanillaexpanded.vwe", Name = "VE Weapons", Category = ModCategory.CoreContent, LoadOrderIndex = 3 },
            new() { PackageId = "author.vwe.zh", Name = "VE Weapons 汉化", Category = ModCategory.CoreContent, LoadOrderIndex = 4 }, // allowlisted by .zh marker
            new() { PackageId = "artist.hdtextures", Name = "HD Textures", Category = ModCategory.ClientOptional, LoadOrderIndex = 5 }, // auto-detected ClientOptional
            new() { PackageId = "rimsphere.multiplayer", Name = "RimSphere", Category = ModCategory.ClientOptional, LoadOrderIndex = 6 }
        };

        ModCompatibilityReport report = ModPolicyEvaluator.Evaluate(serverMods, clientMods, policy);

        Assert.True(report.IsCompatible, report.Summary);
        Assert.Empty(report.MissingCoreMods);
        Assert.Empty(report.ExtraCoreMods);
        Assert.False(report.CoreOrderMismatch);
        Assert.Equal(4, report.AllowedClientOnlyMods.Count); // rimhud, .zh, hdtextures, rimsphere
    }

    [Fact]
    public void Evaluate_DetectsMissingExtraAndOrderDiffs_OnCoreMods()
    {
        var policy = new ModPolicyConfig();
        var serverMods = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "mod.alpha", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
            new() { PackageId = "mod.beta", Category = ModCategory.CoreContent, LoadOrderIndex = 2 }
        };

        var swappedClient = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "mod.beta", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
            new() { PackageId = "mod.alpha", Category = ModCategory.CoreContent, LoadOrderIndex = 2 }
        };

        var orderReport = ModPolicyEvaluator.Evaluate(serverMods, swappedClient, policy);
        Assert.False(orderReport.IsCompatible);
        Assert.True(orderReport.CoreOrderMismatch);

        var diffClient = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "mod.alpha", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
            new() { PackageId = "mod.gamma", Category = ModCategory.CoreContent, LoadOrderIndex = 2 }
        };

        var diffReport = ModPolicyEvaluator.Evaluate(serverMods, diffClient, policy);
        Assert.False(diffReport.IsCompatible);
        Assert.Single(diffReport.MissingCoreMods);
        Assert.Equal("mod.beta", diffReport.MissingCoreMods[0].PackageId);
        Assert.Single(diffReport.ExtraCoreMods);
        Assert.Equal("mod.gamma", diffReport.ExtraCoreMods[0].PackageId);
    }

    [Fact]
    public void BuildAlignedModList_AlignsCoreMods_WhilePreservingClientUiMods()
    {
        var policy = new ModPolicyConfig();
        var serverMods = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "mod.a", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
            new() { PackageId = "mod.b", Category = ModCategory.CoreContent, LoadOrderIndex = 2 }
        };
        var clientMods = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "jaxe.rimhud", Category = ModCategory.ClientOptional, LoadOrderIndex = 1 },
            new() { PackageId = "mod.extra.gameplay", Category = ModCategory.CoreContent, LoadOrderIndex = 2 },
            new() { PackageId = "custom.chinese", Category = ModCategory.ClientOptional, LoadOrderIndex = 3 }
        };

        List<string> aligned = ModPolicyEvaluator.BuildAlignedModList(serverMods, clientMods, policy);

        Assert.Equal(new[] { "ludeon.rimworld", "mod.a", "mod.b", "jaxe.rimhud", "custom.chinese", "rimsphere.multiplayer" }, aligned);
    }

    [Fact]
    public void CompatRegistry_IsolatesBrokenThirdPartyAdapter()
    {
        var warnings = new List<string>();
        var registry = new CompatRegistry(warnSink: warnings.Add);

        bool loadedBroken = registry.TryRegisterModule(new BrokenAdapter(), _ => true);
        bool loadedHealthy = registry.TryRegisterModule(new HealthyAdapter(), id => id == "example.coolmod");

        Assert.False(loadedBroken);
        Assert.True(loadedHealthy);
        Assert.Single(registry.LoadedModules);
        Assert.Contains("example.ui.addon", registry.ExtraClientOptionalMods);
        Assert.NotEmpty(warnings);
    }

    private sealed class BrokenAdapter : IRimSphereCompatModule
    {
        public string ModuleId => "broken.test";
        public string TargetModPackageId => "any.mod";
        public void Initialize(IRimSphereCompatHost host) => throw new InvalidOperationException("Boom!");
    }

    private sealed class HealthyAdapter : IRimSphereCompatModule
    {
        public string ModuleId => "healthy.test";
        public string TargetModPackageId => "example.coolmod";
        public void Initialize(IRimSphereCompatHost host) => host.RegisterClientOptionalMod("example.ui.addon");
    }
}
