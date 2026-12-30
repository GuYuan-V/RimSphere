using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;

namespace RimSphere.Tests;

public class ReplicaCrowdTests
{
    [Fact]
    public void RotatingBattlePagesVisitEachItemAndEachEmptyInterval()
    {
        var rows = Enumerable.Range(1, 1500).Select(i =>
            new ReplicaItems.Row(i * 13, "Steel", "", 1, 1, 0, 10, 100, 0)).ToArray();
        var seen = new List<ReplicaItems.Row>();
        int first = 1;
        for (int turn = 1; turn <= 8; turn++)
        {
            var page = ReplicaItems.Pack(turn, first, rows.Where(r => r.Id >= first), 192);
            Assert.Equal(first, page.FirstId);
            Assert.InRange(page.Count, 1, 192);
            seen.AddRange(page.Unpack());
            first = page.NextId;
            if (turn < 8) Assert.Equal(rows[turn * 192].Id, first);
            else Assert.Equal(int.MaxValue, page.LastId);
        }
        Assert.Equal(rows, seen);
        Assert.Equal(1, first);
        Assert.Throws<ArgumentOutOfRangeException>(() => ReplicaItems.Pack(1, 1, rows, 0));
    }

    [Fact]
    public void BusyGroundPagePatchesInsertRemoveAndUpdateWithoutLosingGaps()
    {
        var rows = Enumerable.Range(1, 1000).Select(i =>
            new ReplicaItems.Row(i * 2, "Steel", "", 1, 1, 0, 10, 100, 0)).ToList();
        var filter = new ReplicaReadoutFilter();
        ReplicaItems? Send(int revision, bool requested = false)
        {
            var state = new ReplicaColonyStatus { Items = ReplicaItems.Pack(revision, 1, rows) };
            filter.Trim(state, requested);
            return state.Items;
        }
        var copy = Send(1)!.Unpack().ToList();
        Assert.Equal(rows.Count, Send(2)!.Count);
        void Merge(int revision, int first, int last)
        {
            var page = Send(revision)!;
            Assert.Equal((first, last), (page.FirstId, page.LastId));
            Assert.True(page.TryTake(revision - 1, 250, 250, out var changes));
            copy.RemoveAll(row => page.Covers(row.Id));
            copy.AddRange(changes);
            copy.Sort((a,b) => a.Id.CompareTo(b.Id));
            Assert.Equal(rows, copy);
        }
        rows.Add(rows[0] with { Id = 2600 });
        Merge(3, 2600, 2600);
        rows.RemoveAt(22);
        Merge(4, 46, 46);
        rows[5] = rows[5] with { Count = 3 };
        rows.Insert(9, rows[0] with { Id = 19 });
        rows.RemoveAt(12);
        Merge(5, 12, 24);
        Assert.Null(Send(6));
        Assert.Equal(rows, Send(7)!.Unpack());
        Assert.Equal(rows, Send(8, true)!.Unpack());
    }

    [Fact]
    public void ContinuousWoundsDoNotStarveOtherVisitorsOrFocusedUpdates()
    {
        var crowd = new ReplicaCrowd();
        int[] ids = Enumerable.Range(0, 290).ToArray();
        for (int t = 0; t < 25000; t += 250)
        {
            crowd.Begin(t, ids.Length, ReplicaPawns.ProfileBudget);
            int sent = 0;
            foreach (int id in ids.OrderBy(crowd.LastSent))
            {
                if (!crowd.ShouldSend(id, (ulong)t, 4, true)) continue;
                crowd.Commit(id, (ulong)t, 4, 600, 6, 6);
                sent++;
            }
            Assert.InRange(sent, 1, t == 0 ? 5 : 4); // First bucket is 300 ms, later pulses 250 ms.
            Assert.True(crowd.ShouldSend(1000, (ulong)t, 4, true, focused: true));
        }
        Assert.All(ids, id => Assert.True(crowd.LastSent(id) >= 0));
    }

    [Fact]
    public void SmallInspectionPagesHaveNoHolesOrPartialRows()
    {
        var rows = new[] { 15, 27, 303 }.Select(id => new ReplicaCargo.Row(
            id, ReplicaCargo.Kind.Unfinished, 3, 8, "Job", "Job", "label", new string('x', 1024), false, 1, 50, 90)).ToList();
        int next = 1;
        foreach (var row in rows)
        {
            var page = ReplicaCargo.Page(1, next, rows.Where(r => r.Id >= next), 700);
            Assert.Equal(row, Assert.Single(page.Rows));
            Assert.Equal(next, page.First);
            Assert.True(page.Last >= row.Id);
            Assert.Equal(1024, page.Rows[0].Detail.Length);
            next = page.Next;
        }
        Assert.Equal(1, next);
        Assert.Throws<ArgumentOutOfRangeException>(() => ReplicaCargo.Page(1, 1, rows, 0));
    }

    [Fact]
    public void DensePreviewRateLimitNeverSkipsReliableStateAndExpires()
    {
        var relay = new ReplicaMotionRelay();
        relay.Reset("test", 1);
        var frame = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "test", HostFrameMs = 25, HostTimeSpeed = 1,
            PawnDeltas = Enumerable.Range(1, 100).Select(id => new CompactPawnDelta { ThingId = id, Flags = 8 }).ToList()
        };
        Assert.True(relay.AllowPreview(frame));
        Assert.False(relay.CanSkipDuplicate(frame, true));
        frame.HostFrameMs = 100;
        Assert.False(relay.AllowPreview(frame));
        Assert.False(relay.CanSkipDuplicate(frame, false));
        frame.HostFrameMs = 185;
        Assert.True(relay.AllowPreview(frame));
        frame.PawnDeltas = [new CompactPawnDelta { ThingId=1, Flags=8 }];
        frame.HostFrameMs = 1300;
        Assert.True(relay.AllowPreview(frame));
        frame.HostFrameMs = 1350;
        Assert.True(relay.AllowPreview(frame));
        relay.Reset("test", 2);
        frame.HostFrameMs = 1;
        Assert.True(relay.AllowPreview(frame));
    }

    [Theory]
    [InlineData(64, 250)]
    [InlineData(130, 650)]
    [InlineData(290, 1000)]
    [InlineData(290, 50)]
    public void NewVisitorsAndPeriodicRepairsReachEveryPawn(int count, int step)
    {
        var crowd = new ReplicaCrowd();
        var deliveries = new int[count];
        // With 600-byte profiles, 290 visitors take about 15 seconds per sweep.
        int deadline = count == 290 ? 32000 : 17000;
        for (int t = 0; t <= deadline; t += step)
        {
            crowd.Begin(t, count, ReplicaPawns.ProfileBudget);
            int thisPulse = 0;
            foreach (int id in Enumerable.Range(0, count).OrderBy(crowd.LastSent))
            {
                if (!crowd.ShouldSend(id, 40, 8, false)) continue;
                deliveries[id]++;
                thisPulse++;
                crowd.Commit(id, 40, 8, 600);
            }
            Assert.InRange(thisPulse, 0, 48);
        }
        Assert.All(deliveries, n => Assert.InRange(n, 2, 3));
    }

    [Fact]
    public void UrgentChangesBypassCreditAndOverflowIsRetried()
    {
        var crowd = new ReplicaCrowd();
        crowd.Begin(0, 100, ReplicaPawns.MaxProfileBytes - 1);
        Assert.False(crowd.ShouldSend(12, 1, 3, true));
        crowd.Begin(0, 100, ReplicaPawns.ProfileBudget);
        for (int i = 0; i < 8; i++) crowd.Commit(i, 1, 3, 50);
        Assert.False(crowd.ShouldSend(12, 1, 3, false));
        Assert.True(crowd.ShouldSend(12, 1, 3, true));
        Assert.True(crowd.ShouldSend(4, 1, 5, false));
        Assert.True(crowd.ShouldSend(4, 2, 3, false));
        Assert.False(crowd.ShouldSend(4, 1, 3, false));
        crowd.Prune([]);
        crowd.Begin(500, 100, ReplicaPawns.ProfileBudget);
        Assert.True(crowd.ShouldSend(4, 1, 3, false));
    }

    [Fact]
    public void AgeAloneIsNotCombatButWoundsTendingDowningAndEquipmentAre()
    {
        var row = new ReplicaPawnDetails { PawnId = 10, Profile = [1,2,3] };
        ulong Hash() => ReplicaSnapshotPolicy.ComputePawnSignature(row, true);
        var normal = ReplicaSnapshotPolicy.ComputePawnSignature(row);
        var clean = Hash();
        row.Profile[2]++;
        Assert.Equal(clean, Hash());
        Assert.NotEqual(normal, ReplicaSnapshotPolicy.ComputePawnSignature(row));
        row.Conditions.Add(new(22, "Cut", 1, .1f, 1, -1, 0, false, true, "A"));
        var cut = Hash();
        Assert.NotEqual(clean, cut);
        row.Conditions[0] = row.Conditions[0] with { Age = 90 };
        Assert.Equal(cut, Hash());
        row.Conditions[0] = row.Conditions[0] with { TendTicks = 99, TendQuality = .7f };
        var tended = Hash();
        Assert.NotEqual(cut, tended);
        row.Downed = true;
        var down = Hash();
        Assert.NotEqual(tended, down);
        row.Held.Add(new(21, ReplicaHeldSlot.Equipment, "Test", "", 1, 50, 2, false));
        var gear = Hash();
        Assert.NotEqual(down, gear);
        row.CombatWeapon = new(21, "Test", 5, "A", "A", "Auto", "", "");
        var mode = Hash();
        Assert.NotEqual(gear, mode);
        row.CombatWeapon = row.CombatWeapon with { Magazine = 4 };
        Assert.NotEqual(mode, Hash());
    }
}
