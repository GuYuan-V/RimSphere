using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    [Fact]
    public async Task HomeClockDefaultsToPauseAndSurvivesLegacyAdminUpdates()
    {
        await using var server = InteractionServer();
        Assert.Equal("pause", server.Config.HomeClock);
        var dto = server.Config.ToLiveDto();
        dto.HomeClock = "keep";
        Assert.True(server.ApplyLiveConfigUpdate(dto, "test").Ok);
        dto.HomeClock = null;
        Assert.True(server.ApplyLiveConfigUpdate(dto, "test").Ok);
        Assert.Equal("keep", server.Config.ToLiveDto().HomeClock);
        dto.HomeClock = "fast";
        Assert.False(server.ApplyLiveConfigUpdate(dto, "test").Ok);
        Assert.Equal("keep", server.Config.HomeClock);
        var invalidOnDisk = new ServerConfig { HomeClock = "unknown" };
        Assert.Equal("pause", invalidOnDisk.HomeClock);
    }

    [Fact]
    public async Task IndependentVisitorReceivesClockPolicyAtLoginAndOnLiveUpdate()
    {
        await using var server = InteractionServer();
        server.Config.HomeClock = "normal";
        using var peer = new Peer(server.BoundPort, new HelloPacket
        {
            DisplayName = "HomeClock", GameVersion = "1.7.5041", RequestedMode = PlayMode.Independent
        });
        await peer.Wait<WelcomePacket>();
        Assert.Equal("normal", (await peer.Wait<ServerNoticePacket>(p => p.Code == "HOME_CLOCK")).Message);
        foreach (var mode in new[] { "keep", "pause" })
        {
            var dto = server.Config.ToLiveDto();
            dto.HomeClock = mode;
            Assert.True(server.ApplyLiveConfigUpdate(dto, "test").Ok);
            await peer.Wait<ServerNoticePacket>(p => p.Code == "HOME_CLOCK" && p.Message == mode);
        }
    }
}
