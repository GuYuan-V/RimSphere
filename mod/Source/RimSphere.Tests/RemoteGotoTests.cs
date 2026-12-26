using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class RemoteGotoTests
{
    private const int Click = RemoteGotoInput.RightClick;
    private static readonly (bool Disabled, bool Goto, bool Automatic) Go = (false, true, true);

    [Fact]
    public void RightClickMovesASingleDraftedPawnOrAnEntireGroupWithoutAskingAgain()
    {
        Assert.True(RemoteGotoInput.ShouldMove(Click, 1, true, [Go]));
        Assert.True(RemoteGotoInput.ShouldMove(Click, 4, true, [Go, (true, false, false)]));
        Assert.True(RemoteGotoInput.ShouldMove(Click, 3, true, []));
        Assert.False(RemoteGotoInput.ShouldMove(Click, 1, true, []));
        Assert.False(RemoteGotoInput.ShouldMove(Click, 3, false, []));
    }

    [Fact]
    public void OccupiedCellsNeverBecomeAutomaticMovementEvenForAnEmptyGroupMenu()
    {
        Assert.False(RemoteGotoInput.ShouldMove(Click, 1, true, [Go], openGround: false));
        Assert.False(RemoteGotoInput.ShouldMove(Click, 3, true, [Go, (true, false, false)], openGround: false));
        Assert.False(RemoteGotoInput.ShouldMove(Click, 3, true, [], openGround: false));
    }

    [Fact]
    public void MenuPreviewsAndOtherAvailableActionsNeverMoveTheGroup()
    {
        Assert.False(RemoteGotoInput.ShouldMove(0, 4, true, [Go]));
        Assert.False(RemoteGotoInput.ShouldMove(Click, 4, false, [Go]));
        Assert.False(RemoteGotoInput.ShouldMove(Click, 4, true, [Go, (false, false, true)]));
        Assert.False(RemoteGotoInput.ShouldMove(Click, 1, true, [(false, false, false), Go]));
        Assert.False(RemoteGotoInput.ShouldMove(Click, 4, true, [(true, true, true)]));
        Assert.False(RemoteGotoInput.ShouldMove(Click, 4, true, [(false, true, false)]));
    }

    [Fact]
    public void FeedbackRetainsOneCellPerPawnAndOrdinaryRepliesHaveNone()
    {
        var reply = new RemoteReplyPacket { Success = true, SettlementKey = "map" };
        RemoteReplyPacket RoundTrip() => Assert.IsType<RemoteReplyPacket>(
            PacketRegistry.DeserializePayload(reply.Type, PacketRegistry.SerializePayload(reply)));
        Assert.Empty(RoundTrip().PackedGotoCells);
        reply.PackedGotoCells = [RemoteCommandPacket.PackCell(13, 29), RemoteCommandPacket.PackCell(14, 29)];
        Assert.Equal(reply.PackedGotoCells, RoundTrip().PackedGotoCells);
    }
}
