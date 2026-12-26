using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaLetterTests
{
    private static ReplicaDeltaBatchPacket Frame(string key, params int[] ids) => new()
    {
        SettlementKey = key, HasRightPanelSync = true,
        HostLetters = ids.Select(id => new RemoteLetterDto { Id = id, Label = "同名通知" }).ToList()
    };

    [Fact]
    public void OtherPanelRefreshCannotDropOrDuplicateArrivals()
    {
        var first = Frame("home", 0, 1);
        first.HostAlerts.Add(new() { Label = "旧警报" });
        var merged = ReplicaCatchUp.Merge([first, Frame("home", 1, 2), Frame("home")]);
        Assert.Equal([0, 1, 2], merged.HostLetters.Select(l => l.Id));
        Assert.Empty(merged.HostAlerts);
        Assert.Equal(2, first.HostLetters.Count);
    }

    [Fact]
    public void AnotherSnapshotWhileLoadingKeepsOnlySameColonyMailInOrder()
    {
        var waiting = new MapSnapshotData { SettlementKey = "Home", HostLetters = Frame("Home", 3, 4).HostLetters };
        var mail = ReplicaCatchUp.PendingMail("home", waiting, null, [Frame("other", 6), Frame("home", 4, 5)]);
        var again = ReplicaCatchUp.PendingMail("home", waiting, mail, [Frame("home", 5, 7)]);
        Assert.Equal([3, 4, 5, 7], again.Select(l => l.Id));
        Assert.Empty(ReplicaCatchUp.PendingMail("other", waiting, null, [Frame("home", 1)]));
    }

    [Fact]
    public void NewSettlementCanReuseIdsWithoutCarryingOverOldMail()
    {
        var merged = ReplicaCatchUp.Merge([Frame("old", 1, 2), Frame("new", 2)]);
        Assert.Equal(2, Assert.Single(merged.HostLetters).Id);
    }
}
