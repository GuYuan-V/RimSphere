using RimSphere.Protocol;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public class CoopRecoveryTests
{
    [Fact]
    public void PrisonerSurgeryChangesPassDeltaFilterWithoutWaitingForRefresh()
    {
        var filter = new ReplicaSnapshotPolicy.NonPlayerHealthFilter();
        var row = new ReplicaPawnDetails { PawnId = 89 };
        bool Changed() => filter.ShouldEmit(row.PawnId, true, ReplicaSnapshotPolicy.ComputePawnSignature(row), false);
        Assert.True(Changed());
        Assert.False(Changed());
        row.Operations.Add(new(12, "Anesthetize", -1, false));
        Assert.True(Changed());
        row.Operations[0] = row.Operations[0] with { Suspended = true };
        Assert.True(Changed());
        row.Operations.Add(new(13, "Install", 2, false));
        Assert.True(Changed());
        row.Operations.Reverse();
        Assert.True(Changed());
        row.Operations[0] = row.Operations[0] with { PartIndex = 5 };
        Assert.True(Changed());
        row.Operations.Clear();
        Assert.True(Changed());
        Assert.False(Changed());
    }

    private static readonly string Visit = Guid.NewGuid().ToString("N");
    private static CoopJoinRequestPacket Request(string player = "guest", string key = "home", string? token = null)
        => new() { RequesterPlayerId = player, TargetSettlementKey = key, Message = token ?? CoopContinuity.Resume + Visit };

    private static PermissionUpdatePacket Grant(bool revoke = false) => new()
    {
        SettlementKey = "home", TargetPlayerId = "guest",
        Permissions = Rights.View | Rights.BuildAndPlan | Rights.DeveloperTools, RevokeMembership = revoke
    };

    [Fact]
    public void ResumeRequiresConfirmedInterruptedMatchingVisitAndIsSingleUse()
    {
        var visits = new CoopContinuity();
        visits.Requested(Request(token: CoopContinuity.Start + Visit), 1);
        visits.Interrupted("guest", 2);
        Assert.Equal(Rights.None, visits.Take(Request(), 3));
        visits.Confirm(Grant());
        Assert.Equal(Rights.None, visits.Take(Request(), 4));
        visits.Interrupted("guest", 5);
        Assert.Equal(Rights.None, visits.Take(Request(player:"another"), 6));
        Assert.Equal(Rights.None, visits.Take(Request(key:"other"), 7));
        Assert.Equal(Rights.None, visits.Take(Request(token:CoopContinuity.Resume + Guid.NewGuid().ToString("N")), 8));
        Assert.Equal(Rights.View | Rights.BuildAndPlan, visits.Take(Request(), 9));
        Assert.Equal(Rights.None, visits.Take(Request(), 10));
        visits.Confirm(Grant());
        visits.Interrupted("guest", 11);
        Assert.Equal(Rights.View | Rights.BuildAndPlan, visits.Take(Request(), 12));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("revoked")]
    [InlineData("forgotten")]
    [InlineData("pending")]
    [InlineData("new game")]
    [InlineData("legacy")]
    public void UnsafeVisitDoesNotRestoreAuthority(string reason)
    {
        var visits = new CoopContinuity();
        visits.Requested(Request(token: reason == "legacy" ? "" : CoopContinuity.Start + Visit), 1);
        visits.Confirm(Grant());
        if (reason == "pending") visits.Suspend("guest");
        visits.Interrupted("guest", 2);
        if (reason == "revoked") visits.Confirm(Grant(true));
        if (reason == "forgotten") visits.Forget("guest");
        if (reason == "new game") visits.Clear();
        long now = reason == "expired" ? 2 + CoopContinuity.GraceMs : 3;
        visits.Interrupted("guest", now);
        Assert.Equal(Rights.None, visits.Take(Request(), now));
    }

    [Fact]
    public void RetryIsBoundedAndDoesNotStartOnFirstLoginFailure()
    {
        Assert.Equal(0, ReconnectPolicy.DelaySeconds(false, 0));
        Assert.Equal(new[] { 1, 2, 4, 7, 10, 0 }, Enumerable.Range(0, 6).Select(i => ReconnectPolicy.DelaySeconds(i==0, i)));
    }

    [Fact]
    public void ProfileAndInventoryChangesInvalidateTheSameVisitor()
    {
        var row = new ReplicaPawnDetails { PawnId = 10 };
        var before = ReplicaSnapshotPolicy.ComputePawnSignature(row);
        row.Held.Add(new(2, ReplicaHeldSlot.Equipment, "Gun", "", 1, 100, 1, false));
        var armed = ReplicaSnapshotPolicy.ComputePawnSignature(row);
        Assert.NotEqual(before, armed);
        row.Held[0] = row.Held[0] with { Quality = 4 };
        var quality = ReplicaSnapshotPolicy.ComputePawnSignature(row);
        Assert.NotEqual(armed, quality);
        row.Profile = [1,2,3];
        Assert.NotEqual(quality, ReplicaSnapshotPolicy.ComputePawnSignature(row));
        row.Held.Clear();
        row.Profile = [];
        Assert.Equal(before, ReplicaSnapshotPolicy.ComputePawnSignature(row));
    }

    [Fact]
    public void InitialSnapshotAndLoadingMergeKeepVisitorProfilesById()
    {
        var p = new ReplicaPawns { Rows = { new() { PawnId = 10, Profile = [1,99] } } };
        var snap = new MapSnapshotData { SizeX=1, SizeZ=1, TerrainGrid=[0], RoofGrid=[0], FogGrid=[0], ColonyStatus = new() { Pawns = p } };
        var decoded = MapSnapshotData.Decode(snap.Encode()).ColonyStatus!.Pawns!;
        Assert.Equal(new byte[]{1,99}, decoded.Rows.Single().Profile);
        var events = new List<MapDeltaEvent>();
        decoded.AddProfileEvents(events);
        decoded.Rows[0].Profile = [];
        var merged = ReplicaCatchUp.Merge([
            new() { SettlementKey = "test", CustomDeltaBlob = MapDeltaEvent.EncodeList(events), ColonyStatus = new() { Pawns = decoded } },
            new() { SettlementKey = "test", ColonyStatus = new() { Pawns = new() { Rows = { new() { PawnId = 11 } } } } }
        ]);
        var rows = merged.ColonyStatus!.Pawns!;
        foreach (var ev in MapDeltaEvent.DecodeList(merged.CustomDeltaBlob)) rows.AttachProfile(ev);
        Assert.Equal(new byte[]{1,99}, rows.Rows.Single(r=>r.PawnId == 10).Profile);
        Assert.Empty(rows.Rows.Single(r=>r.PawnId == 11).Profile);
    }
}
