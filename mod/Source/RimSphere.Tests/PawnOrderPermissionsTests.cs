using RimSphere.Protocol;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    [Theory]
    [InlineData(ReplicaPawnAction.TrainAnimal, "Haul", 1, "member")]
    [InlineData(ReplicaPawnAction.AnimalDesignation, "Slaughter", 1, "member")]
    [InlineData(ReplicaPawnAction.AnimalDesignation, "ReleaseAnimalToWild", 0, "member")]
    [InlineData(ReplicaPawnAction.AnimalSetting, "Master", 0, "member", 724)]
    [InlineData(ReplicaPawnAction.AnimalSetting, "Master", 0, "member", 0)]
    [InlineData(ReplicaPawnAction.AnimalSetting, "followDrafted", 1, "member", 0)]
    [InlineData(ReplicaPawnAction.AnimalSetting, "followFieldwork", 0, "member", 0)]
    [InlineData(ReplicaPawnAction.AnimalSetting, "animalDig", 1, "member", 0)]
    [InlineData(ReplicaPawnAction.AnimalSetting, "animalForage", 0, "member", 0)]
    [InlineData(ReplicaPawnAction.AssignPolicy, "Simple", 0, "prisoner")]
    [InlineData(ReplicaPawnAction.AssignPolicy, "Work", 1, "member")]
    [InlineData(ReplicaPawnAction.AssignPolicy, "No drugs", 2, "slave")]
    [InlineData(ReplicaPawnAction.AssignPolicy, "All", 3, "member")]
    [InlineData(ReplicaPawnAction.HostilityResponse, "", 1, "member")]
    [InlineData(ReplicaPawnAction.PrisonerMode, "Recruit", 0, "prisoner")]
    [InlineData(ReplicaPawnAction.PrisonerOption, "NoInteraction", 1, "prisoner")]
    [InlineData(ReplicaPawnAction.SlaveMode, "Suppress", 0, "slave")]
    [InlineData(ReplicaPawnAction.SetCare, "", 3, "prisoner")]
    [InlineData(ReplicaPawnAction.AddOperation, "InstallPegLeg", 0, "prisoner")]
    [InlineData(ReplicaPawnAction.SuspendOperation, "InstallPegLeg", 1, "prisoner")]
    [InlineData(ReplicaPawnAction.CancelOperation, "InstallPegLeg", 0, "prisoner")]
    public async Task PawnEditsRequireLiveControlPermissionAndPreserveTargetAndRole(
        ReplicaPawnAction action, string defName, int value, string role, int targetId = 724)
    {
        await using var server = LandServer();
        server.Start();
        using var host = new Peer(server.BoundPort, "Owner");
        using var guest = new Peer(server.BoundPort, "Member");
        await host.Wait<WelcomePacket>();
        await guest.Wait<WelcomePacket>();
        host.Send(RegisterSite(Home, 23));
        await host.Wait<SettlementListPacket>(s => s.Settlements.Any(c => c.SettlementKey == Home));
        await Join(host, guest, Rights.BuildAndPlan | Rights.ControlOwnGuests | Rights.ManageLogistics);

        // The server must re-evaluate the membership for each click even when
        // the sender claims control or reuses an already open panel.
        async Task Permissions(Rights permissions)
        {
            host.Send(new PermissionUpdatePacket
            {
                SettlementKey = Home, TargetPlayerId = guest.Id, Permissions = permissions
            });
            await guest.Wait<PermissionUpdatePacket>(p => p.Permissions == (permissions | Rights.View));
        }
        async Task Click(string id, bool allow)
        {
            guest.Send(new RemoteCommandPacket
            {
                RequestId = id, Kind = RemoteCommandKind.EditPawn, SettlementKey = Home,
                SenderPlayerId = host.Id, MayControlHostPawns = !allow, Label = role, PawnIds = [191],
                PawnEdit = new() { Action = action, DefName = defName, Value = value, TargetId = targetId, PartIndex = 16 }
            });
            if (!allow)
            {
                Assert.False((await guest.Wait<RemoteReplyPacket>(p => p.RequestId == id)).Success);
                return;
            }
            var forwarded = await host.Wait<RemoteCommandPacket>(p => p.RequestId == id);
            Assert.Equal(guest.Id, forwarded.SenderPlayerId);
            Assert.True(forwarded.MayControlHostPawns);
            Assert.Equal(role, forwarded.Label);
            Assert.Equal(191, Assert.Single(forwarded.PawnIds));
            var edit = Assert.IsType<ReplicaPawnEdit>(forwarded.PawnEdit);
            Assert.Equal((action, defName, value, targetId, 16),
                (edit.Action, edit.DefName, edit.Value, edit.TargetId, edit.PartIndex));
        }
        await Click("planning-only", false);
        await Permissions(Rights.ControlHostPawns);
        await Click("authorized", true);
        await Permissions(Rights.View);
        await Click("revoked", false);
        await Flush(guest, host);
        Assert.Equal("authorized", Assert.Single(host.Inbox.OfType<RemoteCommandPacket>()).RequestId);
    }
}
