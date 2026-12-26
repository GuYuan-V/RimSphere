using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaZoneEditTests
{
    private static ReplicaZones.Row Stock() => new(31, "储存区", 0, false, false, "", false, false, 3, [1],
        new(["Cotton", "Hay"], ["Fresh"], new(0, 1), new(0, 6)));

    private static async Task<ReplicaZoneEdit> RoundTrip(ReplicaZoneEdit value)
    {
        var frame = FrameCodec.Encode(new RemoteCommandPacket
        {
            RequestId = "zone", SettlementKey = "test", Kind = RemoteCommandKind.EditZone, ZoneEdit = value
        });
        using var stream = new MemoryStream(frame.Buffer);
        var result = await FrameCodec.ReadPacketAsync(stream, CancellationToken.None);
        var command = Assert.IsType<RemoteCommandPacket>(result?.Packet);
        Assert.Equal(RemoteCommandKind.EditZone, command.Kind);
        return Assert.IsType<ReplicaZoneEdit>(command.ZoneEdit);
    }

    [Fact]
    public async Task CropChanges_EncodeFalseAndPreserveUnmodifiedToggle()
    {
        var initial = new ReplicaZones.Row(4, "作物", 0, false, true, "Rice", true, true, 0, [10]);
        var edited = initial with { AllowSow = false, Plant = "Cotton" };
        var patch = await RoundTrip(ReplicaZoneEdit.Difference(initial, edited)!);
        Assert.Equal(4, patch.ZoneId);
        Assert.False(patch.AllowSow);
        Assert.Null(patch.AllowCut);
        Assert.Equal("Cotton", patch.Plant);
        Assert.False(patch.Storage);
        Assert.Null(ReplicaZoneEdit.Difference(initial, initial));
    }

    [Fact]
    public async Task StorageDelta_PreservesOtherClientsItemsAndIncludesRangesAndSpecials()
    {
        var initial = Stock();
        var edited = initial with
        {
            Priority = 5,
            Filter = new(["Cotton", "Steel"], ["Rotten"], new(.08f, .85f), new(1, 4))
        };
        var patch = await RoundTrip(ReplicaZoneEdit.Difference(initial, edited)!);
        Assert.Equal((byte)5, patch.Priority);
        Assert.Equal(["Steel"], patch.Allow);
        Assert.Equal(["Hay"], patch.Disallow);
        Assert.Equal(["Fresh"], patch.AllowSpecial);
        Assert.Equal(["Rotten"], patch.DisallowSpecial);
        Assert.Equal(edited.Filter.HitPoints, patch.HitPoints);
        Assert.Equal(edited.Filter.Quality, patch.Quality);
        var host = new HashSet<string> { "Wood", "Hay" };
        host.ExceptWith(patch.Disallow);
        host.UnionWith(patch.Allow);
        Assert.True(host.SetEquals(["Wood", "Steel"]));
        Assert.Null(ReplicaZoneEdit.Difference(initial, initial with { Filter = Stock().Filter }));
    }

    [Fact]
    public async Task PriorityOnlyAndClearAll_KeepTheirDistinctMeanings()
    {
        var row = Stock();
        var priority = await RoundTrip(ReplicaZoneEdit.Difference(row, row with { Priority = 1 })!);
        Assert.False(priority.FilterChanged);
        var clear = await RoundTrip(ReplicaZoneEdit.Difference(row, row with
        {
            Filter = row.Filter! with { Allowed = [] }
        })!);
        Assert.Null(clear.Priority);
        Assert.Equal(row.Filter!.Allowed, clear.Disallow);
        Assert.Empty(clear.Allow);
    }

    [Fact]
    public async Task LargeModdedCatalog_SharesNamesAcrossStockpiles_AndHandlesAllowAll()
    {
        var names = Enumerable.Range(0, 5000).Select(i => $"ModName_Example_Resource_{i:00000}").ToArray();
        var row = Stock();
        var stock = row with { Filter = row.Filter! with { Allowed = names } };
        var layer = new ReplicaZones.Layer(250, 250, [], [], [],
            Enumerable.Range(0, 30).Select(i => stock with { Id = i, Cells = [i] }).ToArray());
        var packet = ReplicaZones.Pack(layer);
        using var w = new BinaryPackWriter();
        ReplicaZones.Write(w, packet);
        Assert.True(w.Length < 25000, $"Expected compact catalog, got {w.Length} bytes.");
        var restored = packet.Unpack();
        Assert.Equal(names, restored.Zones[29].Filter!.Allowed);
        Assert.Equal(["Fresh"], restored.Zones[29].Filter!.BlockedSpecial);
        Assert.True(packet.SameAs(ReplicaZones.Pack(restored)));
        Assert.Equal(names, (await RoundTrip(new ReplicaZoneEdit { ZoneId = 31, Allow = names })).Allow);
    }

    [Fact]
    public void InvalidOperationsAreRejectedBeforeTransmission()
    {
        ReplicaZoneEdit[] invalid =
        [
            new(), new() { ZoneId = -1, AllowCut = true }, new() { Priority = 6 },
            new() { Priority = 0 }, new() { AllowCut = true, Priority = 1 },
            new() { HitPoints = new(float.NaN, 1) }, new() { HitPoints = new(.9f, .8f) },
            new() { Quality = new(0, 7) }, new() { Quality = new(3, 2) },
            new() { Allow = ["Steel"], Disallow = ["Steel"] },
            new() { AllowSpecial = ["Fresh", "Fresh"] }, new() { Plant = "" },
            new() { DisallowSpecial = ["Bad\nDef"] }
        ];
        using var w = new BinaryPackWriter();
        foreach (var item in invalid)
            Assert.Throws<InvalidDataException>(() => ReplicaZoneEdit.Write(w, item));
    }

    [Theory]
    [InlineData(new byte[] { 1, 2, 1, 0, 3, 0 })]
    [InlineData(new byte[] { 1, 2, 0, 6, 0, 0, 0, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 2, 0, 1, 0, 0, 1, 1, 0, 0, 0, 0 })]
    public void MalformedNativeEdit_DoesNotReachHost(byte[] data)
    {
        Assert.Throws<InvalidDataException>(() =>
        {
            var reader = new BinaryPackReader(data);
            ReplicaZoneEdit.Read(ref reader);
        });
    }
}
