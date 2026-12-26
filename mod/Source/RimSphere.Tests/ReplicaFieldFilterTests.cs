using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;
using Xunit.Abstractions;

namespace RimSphere.Tests;

public sealed class ReplicaFieldFilterTests(ITestOutputHelper output)
{
    private static ReplicaFields? Trim(ReplicaReadoutFilter filter, ReplicaFields fields, bool request = false)
    {
        var status = new ReplicaColonyStatus { Fields = fields };
        filter.Trim(status, request);
        return status.Fields;
    }

    private static ReplicaDeltaBatchPacket Packet(ReplicaFields fields) => new()
    {
        SettlementKey = "home",
        ColonyStatus = new() { Fields = fields }
    };

    [Fact]
    public void OneChangingBuildingDoesNotResendTheOtherStructuresOrDirt()
    {
        var filter = new ReplicaReadoutFilter();
        var page = new ReplicaFields
        {
            Buildings = { new(1, 200, 0, 0, ""), new(2, 90, 16, 20, "") },
            Rooms = { new(19, 21) }, Crops = { new(3, .21f, 45, 25, true) },
            Filth = { new(4, 2), new(5, 3) }
        };
        Assert.Equal(2, Trim(filter, page)!.Buildings.Count);
        page.Buildings[1] = page.Buildings[1] with { Target = 18 };
        page.Rooms[0] = new(19, 20);
        page.Crops[0] = page.Crops[0] with { Age = 46 };
        var second = Trim(filter, page)!;
        Assert.Equal(18, Assert.Single(second.Buildings).Target);
        Assert.Empty(second.Filth);
        Assert.Equal(20, Assert.Single(second.Rooms).Degrees);
        Assert.Equal(46, Assert.Single(second.Crops).Age);
        Assert.Equal(2, page.Buildings.Count); // snapshot is still reusable
        page.Filth[1] = new(5, 1);
        var third = Trim(filter, page)!;
        Assert.Equal(new ReplicaFields.Dirt(5, 1), Assert.Single(third.Filth));
        Assert.Empty(third.Buildings);
        Assert.Null(Trim(filter, page));
        Assert.Equal(2, Trim(filter, page)!.Buildings.Count);
        Assert.Equal(2, Trim(filter, page, true)!.Filth.Count);
    }

    [Fact]
    public void OverlappingRotatingPagesRecoverEvenWhenTheRotationTakesFivePulses()
    {
        var filter = new ReplicaReadoutFilter();
        var received = new HashSet<int>();
        for (int pulse = 0; pulse < 14; pulse++)
        {
            int first = pulse % 5 + 1;
            var page = new ReplicaFields { Buildings =
                { new(first, 100, 4, 0, ""), new(first % 5 + 1, 100, 4, 0, "") } };
            var result = Trim(filter, page);
            if (pulse == 1) Assert.Equal(3, Assert.Single(result!.Buildings).Id);
            if (pulse is 4 or 9)
            {
                Assert.Equal(2, result!.Buildings.Count);
                received.Clear();
            }
            if (result != null) foreach (var row in result.Buildings) received.Add(row.Id);
            if (pulse is 8 or 13) Assert.Equal(5, received.Count);
        }
    }

    [Fact]
    public void BillRevisionsAndRepeatedReceiptsAlwaysArriveAndPawnPagesStayComplete()
    {
        var filter = new ReplicaReadoutFilter();
        var data = new byte[] { 0 };
        ReplicaBills? Apply(long revision, string token = "", bool request = false)
        {
            var status = new ReplicaColonyStatus
            {
                Bills = new() { Tables = { new(1, revision, token, data) } },
                Pawns = new() { Rows = { new() { PawnId = 2 } } }
            };
            filter.Trim(status, request);
            Assert.Single(status.Pawns!.Rows);
            return status.Bills;
        }
        Assert.NotNull(Apply(1));
        Assert.Null(Apply(1));
        Assert.NotNull(Apply(1)); // periodic repair
        Assert.Equal(2, Assert.Single(Apply(2)!.Tables).Revision);
        data[0] = 1;
        Assert.NotNull(Apply(2));
        Assert.NotNull(Apply(2, request: true));
        for (int i = 0; i < 6; i++) Assert.Equal("confirmed", Assert.Single(Apply(3, "confirmed")!.Tables).AcceptedRequest);
    }

    [Fact]
    public void CatchUpKeepsEarlierRepairsAndResolvesCompleteNestedRowsByIdentity()
    {
        var first = new ReplicaFields
        {
            Buildings = { new(1, 98, 0, 0, ""), new(2, 5, 0, 0, "") },
            Filth = { new(3, 2) }, Rooms = { new(4, 20) },
            People = { new(5, [new("old", 2, "")], []), new(6, [], []) },
            Components = { new(7, 5, 1, 100, [1]), new(7, 5, 1, 200, [2]), new(7, 5, 2, 100, [3]) }
        };
        var second = new ReplicaFields
        {
            Buildings = { new(2, 7, 0, 0, "") }, Rooms = { new(4, 18) },
            People = { new(5, [], [new(6, 20, ["friend"])]) },
            Components = { new(7, 6, 1, 100, [4]) }
        };
        var merged = ReplicaCatchUp.Merge([Packet(first), Packet(second), Packet(new() { Rooms = { new(4, 16) } })]);
        var decoded = (ReplicaDeltaBatchPacket)PacketRegistry.DeserializePayload(merged.Type, PacketRegistry.SerializePayload(merged));
        var result = decoded.ColonyStatus!.Fields!;
        Assert.Equal([98, 7], result.Buildings.Select(x => x.Health));
        Assert.Single(result.Filth);
        Assert.Equal(16, Assert.Single(result.Rooms).Degrees);
        Assert.Equal(2, result.People.Count);
        var person = result.People.Single(p => p.Id == 5);
        Assert.Empty(person.Thoughts);
        Assert.Equal("friend", Assert.Single(Assert.Single(person.Links).Relations));
        Assert.Equal(3, result.Components.Count);
        var primary = result.Components.Single(c => c.Slot == 1 && c.Schema == 100);
        Assert.Equal(6, primary.Holder);
        Assert.Equal(4, Assert.Single(primary.Values));
        Assert.Equal(5, first.Components[0].Holder);
    }

    [Fact]
    public void CatchUpHonorsWireLimitsAndPrefersRecentPages()
    {
        var frames = Enumerable.Range(0, 6).Select(i =>
        {
            var page = new ReplicaFields();
            for (int n = 1; n <= 1024; n++) page.Buildings.Add(new(i * 1024 + n, 100, 0, 0, ""));
            return Packet(page);
        });
        var result = ReplicaCatchUp.Merge(frames);
        var rows = result.ColonyStatus!.Fields!.Buildings;
        Assert.Equal(4096, rows.Count);
        Assert.Equal(2049, rows[0].Id);
        Assert.Equal(6144, rows[^1].Id);
        Assert.NotEmpty(PacketRegistry.SerializePayload(result));
    }

    [Fact]
    public void MeasureWireBytesWithTemperatureAndCropChangesEverySecond()
    {
        var filter = new ReplicaReadoutFilter();
        var page = new ReplicaFields();
        for (int id = 1; id <= 1024; id++) page.Buildings.Add(new(id, 200 + id % 27, 1, 0, ""));
        for (int id = 1; id <= 512; id++) page.Filth.Add(new(3000 + id, 1 + id % 3));
        long before = 0, after = 0;
        int structures = 0;
        for (int t = 0; t < 30; t++)
        {
            page.Rooms.Clear();
            page.Rooms.Add(new(8, 20 + t * .01f));
            page.Crops.Clear();
            page.Crops.Add(new(2000, .4f + .001f * t, 100 + 60 * t, 50, true));
            var packet = Packet(page);
            before += FrameCodec.Encode(packet).WireBytes;
            filter.Trim(packet.ColonyStatus!, false);
            after += FrameCodec.Encode(packet).WireBytes;
            var delta = packet.ColonyStatus!.Fields!;
            structures += delta.Buildings.Count;
            Assert.Single(delta.Rooms);
            Assert.Single(delta.Crops);
        }
        output.WriteLine($"30 field pages: buildings {30 * 1024} -> {structures}, compressed bytes {before} -> {after}");
        Assert.Equal(7 * 1024, structures);
        Assert.True(after < before * .4);
    }
}
