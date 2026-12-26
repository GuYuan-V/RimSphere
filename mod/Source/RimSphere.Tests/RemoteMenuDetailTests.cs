using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class RemoteMenuDetailTests
{
    [Fact]
    public void MenuKeepsTheTargetSeparateFromTheDisplayedIcon()
    {
        var reply = new RemoteReplyPacket
        {
            Success = true,
            MenuOptions =
            [
                new() { Label = "护卫", TargetId = 991, IconThingId = 12, IconPath = "UI/Guard",
                    IconColor = unchecked((int)0xF4EA00FF), Priority = 5, Order = -20 },
                new() { Label = "不可移动", Disabled = true, IconDef = "Steel", IsGoto = true }
            ]
        };
        byte[] bytes = PacketRegistry.SerializePayload(reply);
        var read = Assert.IsType<RemoteReplyPacket>(PacketRegistry.DeserializePayload(reply.Type, bytes));
        var guard = read.MenuOptions[0];
        Assert.Equal(991, guard.TargetId);
        Assert.Equal(12, guard.IconThingId);
        Assert.Equal("UI/Guard", guard.IconPath);
        Assert.Equal(reply.MenuOptions[0].IconColor, guard.IconColor);
        Assert.Equal(5, guard.Priority);
        Assert.Equal(-20, guard.Order);
        Assert.True(read.MenuOptions[1].Disabled && read.MenuOptions[1].IsGoto);
        Assert.Equal("Steel", read.MenuOptions[1].IconDef);
    }

    [Fact]
    public void PreviousHostWithoutExtensionStillOffersActions()
    {
        using var w = new BinaryPackWriter();
        w.WriteString("id"); w.WriteString("map"); w.WriteString("guest");
        w.WriteBool(true); w.WriteString(""); w.WriteString("menu"); w.WriteString("");
        w.WriteVarUInt32(1);
        new RemoteMenuOptionDto { Label = "救援", TargetId = 35 }.Write(w);
        w.WriteVarUInt32(0);
        var r = new BinaryPackReader(w.WrittenSpan);
        var read = RemoteReplyPacket.Read(ref r);
        Assert.Empty(read.PackedGotoCells);
        Assert.Equal(35, Assert.Single(read.MenuOptions).TargetId);
    }

    [Fact]
    public void OversizedDestinationListRejected()
    {
        var reply = new RemoteReplyPacket { PackedGotoCells = Enumerable.Range(0, 201).ToList() };
        Assert.Throws<InvalidDataException>(() => PacketRegistry.SerializePayload(reply));
    }
}
