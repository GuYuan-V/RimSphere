using RimSphere.Client.UI;
using Xunit;

namespace RimSphere.Tests;

public class LocalTestRoomTests
{
    [Theory]
    [InlineData("Owner", false, "127.0.0.1:35770")]
    [InlineData("Friend", true, "127.0.0.1:35771")]
    public void ManualProfilesAutoSelectTheirEndpoint(string role, bool guest, string endpoint)
    {
        var root = Path.Combine(Path.GetTempPath(), "CoopLab");
        var room = LocalTestRoom.ForProfile(Path.Combine(root, "Play-123", role), root);
        Assert.NotNull(room);
        Assert.Equal(guest, room.Guest);
        Assert.Equal(endpoint, room.Address);
    }

    [Theory]
    [InlineData("Probe-123", "Friend")]
    [InlineData("Play-123", "Other")]
    [InlineData("Daily", "Owner")]
    public void OtherProfilesAreUnaffected(string session, string role)
    {
        var root = Path.Combine(Path.GetTempPath(), "CoopLab");
        Assert.Null(LocalTestRoom.ForProfile(Path.Combine(root, session, role), root));
        Assert.Null(LocalTestRoom.ForProfile(Path.Combine(root + "-other", "Play-123", "Friend"), root));
    }
}
