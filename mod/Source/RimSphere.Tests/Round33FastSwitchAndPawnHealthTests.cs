using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round33FastSwitchAndPawnHealthTests
{
    [Fact]
    public void WildGroundcoverFilter_SkipsOnlyPureDecorativeWildPlants()
    {
        // Pure decorative wild grass -> filtered
        Assert.True(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(
            isPlant: true, isSown: false, isTree: false, harvestable: false,
            hasHarvestThing: false, warnIfMarkedForCut: false, standable: true,
            pathCost: 0, fillPercent: 0.1f, blocksWindOrLight: false,
            hasSpecialComp: false, hasDesignation: false, isBurning: false));

        // Any gameplay-relevant flag keeps the plant
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(false, false, false, false, false, false, true, 0, 0.1f, false, false, false, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, true, false, false, false, false, true, 0, 0.1f, false, false, false, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, false, true, false, false, false, true, 0, 0.1f, false, false, false, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, false, false, true, false, false, true, 0, 0.1f, false, false, false, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, false, false, false, true, false, true, 0, 0.1f, false, false, false, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, false, false, false, false, true, true, 0, 0.1f, false, false, false, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, false, false, false, false, false, false, 0, 0.1f, false, false, false, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, false, false, false, false, false, true, 12, 0.1f, false, false, false, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, false, false, false, false, false, true, 0, 0.25f, false, false, false, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, false, false, false, false, false, true, 0, 0.1f, true, false, false, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, false, false, false, false, false, true, 0, 0.1f, false, true, false, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, false, false, false, false, false, true, 0, 0.1f, false, false, true, false));
        Assert.False(ReplicaSnapshotPolicy.IsDecorativeWildGroundcover(true, false, false, false, false, false, true, 0, 0.1f, false, false, false, true));
    }

    [Fact]
    public void QuantizeWildGrowth_KeepsOneByteFullAndPreservesHarvestThreshold()
    {
        Assert.Equal(1f, ReplicaPlantState.QuantizeWildGrowth(0.9995f));
        Assert.Equal(0f, ReplicaPlantState.QuantizeWildGrowth(0.00005f));
        Assert.True(float.IsNaN(ReplicaPlantState.QuantizeWildGrowth(float.NaN)));

        using var writer = new BinaryPackWriter();
        writer.WriteVarInt32(ReplicaPlantState.Pack(ReplicaPlantState.QuantizeWildGrowth(0.9999f), false));
        Assert.Equal(1, writer.Length);

        float below = ReplicaPlantState.QuantizeWildGrowth(0.648f, minHarvestGrowth: 0.65f, harvestableNow: false);
        Assert.True(below < 0.65f, $"Expected < 0.65, got {below}");

        float above = ReplicaPlantState.QuantizeWildGrowth(0.652f, minHarvestGrowth: 0.65f, harvestableNow: true);
        Assert.True(above >= 0.65f, $"Expected >= 0.65, got {above}");

        float nearZero = ReplicaPlantState.QuantizeWildGrowth(0.005f);
        Assert.True(nearZero > 0.0001f);
    }

    [Fact]
    public async Task SortThingsAndOptimalBrotli_CompressSnapshotChunksSmaller()
    {
        var rng = new Random(12345);
        var things = new List<CompactThingRecord>(6000);
        for (int i = 0; i < 6000; i++)
        {
            things.Add(new CompactThingRecord
            {
                ThingId = 1000 + i,
                DefIdx = (ushort)(1 + (i % 15)),
                CellX = (ushort)rng.Next(0, 250),
                CellZ = (ushort)rng.Next(0, 250),
                StackCount = ReplicaPlantState.Pack(ReplicaPlantState.QuantizeWildGrowth((float)rng.NextDouble()), false)
            });
        }

        var unsortedSnap = new MapSnapshotData
        {
            SettlementKey = "stl_perf",
            SettlementName = "PerfTest",
            SizeX = 250,
            SizeZ = 250,
            TerrainGrid = new ushort[250 * 250],
            RoofGrid = new ushort[250 * 250],
            FogGrid = new byte[250 * 250],
            Things = new List<CompactThingRecord>(things)
        };
        for (int d = 1; d <= 15; d++) unsortedSnap.DefTable.Add($"Plant_{d}");

        var sortedSnap = new MapSnapshotData
        {
            SettlementKey = "stl_perf",
            SettlementName = "PerfTest",
            SizeX = 250,
            SizeZ = 250,
            TerrainGrid = unsortedSnap.TerrainGrid,
            RoofGrid = unsortedSnap.RoofGrid,
            FogGrid = unsortedSnap.FogGrid,
            DefTable = new List<string>(unsortedSnap.DefTable),
            Things = new List<CompactThingRecord>(things)
        };
        ReplicaSnapshotPolicy.SortThingsForCompression(sortedSnap.Things);

        for (int i = 1; i < sortedSnap.Things.Count; i++)
        {
            var prev = sortedSnap.Things[i - 1];
            var cur = sortedSnap.Things[i];
            int cmp = prev.DefIdx.CompareTo(cur.DefIdx);
            if (cmp == 0) cmp = prev.CellZ.CompareTo(cur.CellZ);
            if (cmp == 0) cmp = prev.CellX.CompareTo(cur.CellX);
            if (cmp == 0) cmp = prev.ThingId.CompareTo(cur.ThingId);
            Assert.True(cmp <= 0);
        }

        var unsortedChunk = new ReplicaSnapshotChunkPacket
        {
            SettlementKey = "stl_perf",
            SnapshotId = 1,
            ChunkIndex = 0,
            TotalChunks = 1,
            ChunkBytes = unsortedSnap.Encode()
        };
        var sortedChunk = new ReplicaSnapshotChunkPacket
        {
            SettlementKey = "stl_perf",
            SnapshotId = 1,
            ChunkIndex = 0,
            TotalChunks = 1,
            ChunkBytes = sortedSnap.Encode()
        };

        // Measure default SplitIntoChunks size is now 128 KB.
        var split = MapSnapshotData.SplitIntoChunks("stl_perf", "", 1, new byte[200 * 1024]);
        Assert.Equal(2, split.Count);

        EncodedFrame unsortedFrame = FrameCodec.Encode(unsortedChunk);
        EncodedFrame sortedFrame = FrameCodec.Encode(sortedChunk);
        Assert.Equal(CompressionKind.Brotli, sortedFrame.Compression);
        Assert.True(sortedFrame.WireBytes < unsortedFrame.WireBytes,
            $"Expected sorted Optimal chunk ({sortedFrame.WireBytes}) < unsorted ({unsortedFrame.WireBytes})");

        using var ms = new MemoryStream(sortedFrame.Buffer);
        var decoded = await FrameCodec.ReadPacketAsync(ms, CancellationToken.None);
        Assert.NotNull(decoded);
        var back = Assert.IsType<ReplicaSnapshotChunkPacket>(decoded.Value.Packet);
        var decodedSnap = MapSnapshotData.Decode(back.ChunkBytes);
        Assert.Equal(6000, decodedSnap.Things.Count);
    }

    [Fact]
    public void NonPlayerHealthFilter_DeduplicatesRefreshesClearsAndPrunes()
    {
        var filter = new ReplicaSnapshotPolicy.NonPlayerHealthFilter();
        var wound1 = new List<ReplicaCondition> { new(1, "Gunshot", 3, 12.0f, 100, -1, 0f, false, true, "Gun_SMG") };
        var wound2 = new List<ReplicaCondition> { new(1, "Gunshot", 3, 10.0f, 200, 1000, 0.7f, false, true, "Gun_SMG") };

        ulong sig1 = ReplicaSnapshotPolicy.ComputeHealthSignature(false, 0, wound1);
        ulong sig2 = ReplicaSnapshotPolicy.ComputeHealthSignature(false, 0, wound2);
        Assert.NotEqual(sig1, sig2);

        // Pulse 0 is refresh (true) -> emits
        Assert.True(filter.AdvancePulse());
        Assert.True(filter.ShouldEmit(42, true, sig1, refreshPulse: true));
        Assert.True(filter.IsTracked(42));

        // Pulses 1..4 with unchanged sig -> suppressed
        for (int i = 1; i <= 4; i++)
        {
            Assert.False(filter.AdvancePulse());
            Assert.False(filter.ShouldEmit(42, true, sig1, refreshPulse: false));
        }

        // Changed wound -> emits immediately even on non-refresh pulse
        Assert.True(filter.ShouldEmit(42, true, sig2, refreshPulse: false));

        // Pulse 5 is refresh -> emits even when unchanged
        Assert.True(filter.AdvancePulse());
        Assert.True(filter.ShouldEmit(42, true, sig2, refreshPulse: true));

        // Healed to zero wounds -> emits ONE clearing row, then stops
        Assert.True(filter.ShouldEmit(42, false, 0, refreshPulse: false));
        Assert.False(filter.IsTracked(42));
        Assert.False(filter.ShouldEmit(42, false, 0, refreshPulse: false));

        // Track and prune missing ID
        Assert.True(filter.ShouldEmit(99, true, sig1, refreshPulse: false));
        filter.PruneMissing(new HashSet<int> { 100 });
        Assert.False(filter.IsTracked(99));
    }
}
