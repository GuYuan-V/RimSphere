using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class CoopWorldTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OnlyApprovedJoinCarriesTheActualSaveWorld(bool approve, bool include)
    {
        var decision = new CoopJoinDecisionPacket
        {
            Approved = approve, RequesterPlayerId = "reader", TargetSettlementKey = "home",
            GrantedPermissions = ColonyPermissionFlags.View,
            HostWorld = include ? new WorldParamsDto
            {
                WorldName = "星环", SeedString = "旧存档", PlanetCoverage = 0.05f,
                FactionDefs = ["Town", "Pirate", "Town"], ActiveDlcIds = ["core"],
                Rainfall = 1, Temperature = 3, Population = 1, LandmarkDensity = 2, Pollution = 0.25f
            } : null
        };
        var bytes = PacketRegistry.SerializePayload(decision);
        var read = Assert.IsType<CoopJoinDecisionPacket>(PacketRegistry.DeserializePayload(decision.Type, bytes));
        Assert.Equal(approve, read.Approved);
        Assert.Equal(ColonyPermissionFlags.View, read.GrantedPermissions);
        if (!approve || !include) { Assert.Null(read.HostWorld); return; }
        Assert.Equal("旧存档", read.HostWorld!.SeedString);
        Assert.Equal(0.05f, read.HostWorld.PlanetCoverage);
        Assert.Equal(decision.HostWorld!.FactionDefs, read.HostWorld.FactionDefs);
        Assert.Equal(bytes, PacketRegistry.SerializePayload(read));
    }
}
