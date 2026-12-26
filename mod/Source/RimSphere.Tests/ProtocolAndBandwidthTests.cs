using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class ProtocolAndBandwidthTests
{
    [Theory]
    [InlineData(0, "0")]
    [InlineData(999, "999")]
    [InlineData(1000, "1.00K")]
    [InlineData(49503, "49.50K")]
    [InlineData(113487, "113.49K")]
    public void MonitorGroupsLargeCountsInThousands(long count, string expected)
        => Assert.Equal(expected, BandwidthTracker.FormatCount(count));

    [Theory]
    [InlineData(0, "0.00 MB")]
    [InlineData(1, "0.00 MB")]
    [InlineData(1024, "0.00 MB")]
    [InlineData(11744, "0.01 MB")]
    [InlineData(16500, "0.02 MB")]
    [InlineData(524288, "0.50 MB")]
    [InlineData(1048576, "1.00 MB")]
    [InlineData(4294967296L, "4096.00 MB")]
    public void NetworkMonitor_UsesMegabytesEvenForSmallTransfers(long bytes, string expected)
    {
        Assert.Equal(expected, BandwidthTracker.FormatMegabytes(bytes));
        Assert.Equal(expected + "/s", BandwidthTracker.FormatRate(bytes));
    }

    [Fact]
    public void BinaryPacker_VarIntAndQuantizedCoords_RoundtripAccurately()
    {
        using var w = new BinaryPackWriter();
        w.WriteVarInt32(0);
        w.WriteVarInt32(-1);
        w.WriteVarInt32(123456);
        w.WriteVarInt32(-987654);
        w.WriteCoord16(142.375f);
        w.WriteCoord16(249.98f);
        w.WriteString("星环共境-RimSphere");

        byte[] data = w.ToArray();
        var r = new BinaryPackReader(data);

        Assert.Equal(0, r.ReadVarInt32());
        Assert.Equal(-1, r.ReadVarInt32());
        Assert.Equal(123456, r.ReadVarInt32());
        Assert.Equal(-987654, r.ReadVarInt32());
        Assert.InRange(MathF.Abs(r.ReadCoord16() - 142.375f), 0f, 0.02f);
        Assert.InRange(MathF.Abs(r.ReadCoord16() - 249.98f), 0f, 0.02f);
        Assert.Equal("星环共境-RimSphere", r.ReadString());
        Assert.Equal(0, r.Remaining);
    }

    [Fact]
    public async Task ReplicaDeltaBatch_Heavy40PawnRaid_StaysUltraCompact()
    {
        var batch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "stl_host_1024",
            Sequence = 42,
            HostSimTime = 1234.5f
        };

        // Simulate 40 active pawns + 12 combat visuals (projectiles & explosions) in a single tick.
        for (int i = 0; i < 40; i++)
        {
            batch.PawnDeltas.Add(new CompactPawnDelta
            {
                ThingId = 1000 + i,
                X = 110f + (i % 10) * 1.5f,
                Z = 95f + (i / 10) * 1.5f,
                Rotation = (byte)(i % 4),
                HealthPercent = (byte)(100 - (i % 25)),
                Flags = 0x09, // drafted + moving
                PathSignature = 9000 + i,
                DestX = 135f,
                DestZ = 100f
            });
        }

        for (int i = 0; i < 12; i++)
        {
            batch.CombatVisuals.Add(new CombatVisualEvent
            {
                Kind = i % 4 == 0 ? CombatVisualKind.Explosion : CombatVisualKind.ProjectileLaunch,
                DefName = i % 4 == 0 ? "Bomb" : "Bullet_AssaultRifle",
                SourceThingId = 1000 + i,
                StartX = 110f,
                StartZ = 95f,
                TargetX = 132f + i,
                TargetZ = 102f,
                Value = 55f
            });
        }

        EncodedFrame frame = FrameCodec.Encode(batch);

        // Verify massive bandwidth savings: 40 moving pawns + 12 combat events well under 1.2 KB on the wire!
        Assert.True(frame.WireBytes < 1200, $"Expected <1200 wire bytes, got {frame.WireBytes} (raw {frame.RawPayloadBytes})");
        Assert.True(frame.WireBytes < frame.RawPayloadBytes, "Expected compression to reduce payload size.");

        using var ms = new MemoryStream(frame.Buffer);
        var decoded = await FrameCodec.ReadPacketAsync(ms, CancellationToken.None);
        Assert.NotNull(decoded);
        var back = Assert.IsType<ReplicaDeltaBatchPacket>(decoded.Value.Packet);
        Assert.Equal(40, back.PawnDeltas.Count);
        Assert.Equal(12, back.CombatVisuals.Count);
        Assert.Equal(42u, back.Sequence);
    }

    [Fact]
    public async Task FrameCodec_LargeModManifest_TriggersBrotliCompression()
    {
        var hello = new HelloPacket
        {
            GameVersion = "1.7.5041 rev1065",
            DisplayName = "ModPackTester"
        };

        for (int i = 0; i < 150; i++)
        {
            hello.ActiveMods.Add(new ModDescriptor
            {
                PackageId = $"vanillaexpanded.modpack.item{i:000}",
                Name = $"Vanilla Expanded Content Module {i:000}",
                Version = "1.7.0",
                WorkshopId = 2000000000UL + (ulong)i,
                Category = i % 10 == 0 ? ModCategory.ClientOptional : ModCategory.CoreContent,
                LoadOrderIndex = i
            });
        }

        EncodedFrame frame = FrameCodec.Encode(hello);
        Assert.Equal(CompressionKind.Brotli, frame.Compression);
        Assert.True(frame.WireBytes < frame.RawPayloadBytes * 0.45,
            $"Expected Brotli ratio < 45%, got {frame.WireBytes}/{frame.RawPayloadBytes}");

        using var ms = new MemoryStream(frame.Buffer);
        var decoded = await FrameCodec.ReadPacketAsync(ms, CancellationToken.None);
        Assert.NotNull(decoded);
        var back = Assert.IsType<HelloPacket>(decoded.Value.Packet);
        Assert.Equal(150, back.ActiveMods.Count);
    }

    [Fact]
    public void FrameCodec_RejectsOversizedControlPacket()
    {
        byte[] oversized = new byte[ProtocolConstants.MaxControlPayloadBytes + 128];
        Assert.Throws<InvalidDataException>(() =>
            FrameCodec.EncodeRaw(PacketChannel.World, PacketType.ChatSend, oversized));
    }

    [Fact]
    public void MapSnapshot_SupportsOver65kThingsWithoutOverflow()
    {
        var snap = new MapSnapshotData
        {
            SettlementKey = "stl_lush",
            SettlementName = "Lush Colony",
            SizeX = 250,
            SizeZ = 250,
            TerrainGrid = new ushort[250 * 250],
            RoofGrid = new ushort[250 * 250],
            FogGrid = new byte[250 * 250]
        };
        snap.DefTable.Add("Plant_Grass");

        for (int i = 0; i < 70000; i++)
        {
            snap.Things.Add(new CompactThingRecord
            {
                ThingId = i + 1,
                DefIdx = 1,
                CellX = (ushort)(i % 250),
                CellZ = (ushort)((i / 250) % 250),
                StackCount = 1
            });
        }

        byte[] encoded = snap.Encode();
        MapSnapshotData decoded = MapSnapshotData.Decode(encoded);
        Assert.Equal(70000, decoded.Things.Count);
    }
}
