using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class GizmoProjectionTests
{
    [Fact]
    public async Task Projection_PreservesNativeTogglesModIconAndAbilityState()
    {
        var reply = new RemoteReplyPacket
        {
            Success = true,
            Gizmos =
            {
                new()
                {
                    GizmoKey = "ce:reload:783:Ammo_1", Label = "装填", TopRightLabel = "7/10",
                    Choices = [new() { Label = "穿甲弹" }, new() { Label = "卸弹", Disabled = true }]
                },
                new()
                {
                    GizmoKey = RemoteGizmoDescriptor.DraftKey, Label = "解除征召",
                    IconPath = "tex:Draft", HotKeyDefName = "Command_ColonistDraft",
                    TargetMode = GizmoTargetMode.Toggle, ToggleState = true,
                    GroupKeyIgnoreContent = 81729172
                },
                new()
                {
                    GizmoKey = RemoteGizmoDescriptor.FireAtWillKey, Label = "自由开火",
                    IconPath = "tex:FireAtWill", TargetMode = GizmoTargetMode.Toggle, ToggleState = false
                },
                new()
                {
                    GizmoKey = "cmd:4:Guard", Label = "分配守卫任务", IconPath = "UI/Orders/Guard/Shield",
                    IconColor = 0xFFF2AAFF, IconScale = 0.8f, IconAngle = 45f,
                    Order = -2.25f, Groupable = false, GroupKey = 92
                },
                new()
                {
                    GizmoKey = "ability:TestCast", Label = "能力", TopRightLabel = "3",
                    TargetMode = GizmoTargetMode.TargetPawn, Shrinkable = true, CooldownRemainingPct = 0.3f,
                    Disabled = true, DisabledReason = "冷却中"
                }
            }
        };
        var encoded = FrameCodec.Encode(reply);
        using var stream = new MemoryStream(encoded.Buffer);
        var frame = await FrameCodec.ReadPacketAsync(stream, CancellationToken.None);
        Assert.NotNull(frame);
        var result = Assert.IsType<RemoteReplyPacket>(frame.Value.Packet);
        Assert.Equal(5, result.Gizmos.Count);
        for (int i = 0; i < result.Gizmos.Count; i++)
            Assert.Equivalent(reply.Gizmos[i], result.Gizmos[i], strict: true);
    }

    [Fact]
    public void RejectOversizedCommandMenu()
    {
        var gizmo = new RemoteGizmoDescriptor();
        for (var i = 0; i <= RemoteGizmoDescriptor.MaxChoices; i++) gizmo.Choices.Add(new() { Label = "Ammo" });
        Assert.Throws<InvalidDataException>(() => PacketRegistry.SerializePayload(new RemoteReplyPacket { Gizmos = [gizmo] }));
    }

    [Theory]
    [InlineData(RemoteGizmoDescriptor.DraftKey, true, 0)]
    [InlineData(RemoteGizmoDescriptor.FireAtWillKey, false, 0)]
    [InlineData("ability:TestCast", false, 371)]
    public void Invocation_PreservesRecipientDesiredStateAndTarget(string key, bool enabled, int thingId)
    {
        var request = new RemoteCommandPacket
        {
            SettlementKey = "home", Kind = RemoteCommandKind.TriggerGizmo, Label = key,
            BoolFlag = enabled, PawnIds = { 28 }, ClickX = 12.5f, ClickZ = 38.5f
        };
        if (thingId > 0) request.ClickedThingIds.Add(thingId);
        var decoded = Assert.IsType<RemoteCommandPacket>(
            PacketRegistry.DeserializePayload(request.Type, PacketRegistry.SerializePayload(request)));
        Assert.Equal(request.Kind, decoded.Kind);
        Assert.Equal(key, decoded.Label);
        Assert.Equal(enabled, decoded.BoolFlag);
        Assert.Equal(28, Assert.Single(decoded.PawnIds));
        Assert.Equal(request.ClickedThingIds, decoded.ClickedThingIds);
        Assert.Equal(request.ClickX, decoded.ClickX);
        Assert.Equal(request.ClickZ, decoded.ClickZ);
    }
}
