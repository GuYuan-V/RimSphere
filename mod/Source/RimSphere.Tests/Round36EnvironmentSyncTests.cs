using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round36EnvironmentSyncTests
{
    private static ReplicaDeltaBatchPacket MakeBaseBatch(bool withForecast = true, bool withWalk = true)
    {
        var batch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_env",
            Sequence = 7,
            HostSimTime = 12.5f,
            HostTimeSpeed = 1,
            HasEnvSync = true,
            HostTicksGame = 5000,
            HostOutdoorTemp = 10f,
            HostWeatherDefName = "Clear",
            ColonyStatus = new ReplicaColonyStatus()
        };
        if (withForecast)
            batch.ColonyStatus.Forecast = new ReplicaThreatForecast("预计 2 天后袭击", "测试说明", 2);
        if (withWalk)
            batch.PawnDeltas.Add(new CompactPawnDelta { ThingId = 1, X = 10, Z = 10, Flags = 8, WalkRoute = 0x12345678u });
        return batch;
    }

    [Fact]
    public void Environment_AllGases_Snow_Sand_Pollution_Conditions_RoundTripInDeltaBatch()
    {
        var env = new ReplicaEnvironment
        {
            Flags = ReplicaEnvironmentFlags.GasDelta | ReplicaEnvironmentFlags.SnowDelta |
                    ReplicaEnvironmentFlags.SandDelta | ReplicaEnvironmentFlags.PollutionDelta,
            Flags2 = ReplicaEnvironmentFlags2.HasConditions
        };
        // Pack all 4 gas channels: BlindSmoke | ToxGas<<8 | RotStink<<16 | DeadlifeDust<<24
        env.GasCells.Add(new GasCell(10, 0xFF_00_00_00u)); // DeadlifeDust
        env.GasCells.Add(new GasCell(250, 0x00_FF_00_00u)); // RotStink
        env.GasCells.Add(new GasCell(1000, 0x00_00_FF_00u)); // ToxGas
        env.GasCells.Add(new GasCell(1001, 0x00_00_00_FFu)); // BlindSmoke
        env.GasCells.Add(new GasCell(1002, 0u)); // dissipated cell

        env.SnowDeltas.Add(new DepthCell(5, 12));
        env.SnowDeltas.Add(new DepthCell(100, 0));
        env.SandDeltas.Add(new DepthCell(7, 9));
        env.PollutionDeltas.Add(new PollutionCell(42, true));
        env.PollutionDeltas.Add(new PollutionCell(43, false));
        env.Conditions.Add(new ReplicaGameCondition("ToxicFallout", 60000, false));
        env.Conditions.Add(new ReplicaGameCondition("Eclipse", 0, true));

        var batch = MakeBaseBatch(withForecast: true, withWalk: true);
        batch.ColonyStatus!.Environment = env;

        using var w = new BinaryPackWriter(256);
        batch.Write(w);
        var r = new BinaryPackReader(w.WrittenSpan);
        var decoded = ReplicaDeltaBatchPacket.Read(ref r);
        Assert.Equal(0, r.Remaining);

        Assert.Equal("预计 2 天后袭击", decoded.ColonyStatus?.Forecast?.Label);
        Assert.Equal(0x12345678u, decoded.PawnDeltas[0].WalkRoute);

        var actual = decoded.ColonyStatus?.Environment;
        Assert.NotNull(actual);
        Assert.Equal(env.GasCells, actual!.GasCells);
        Assert.Equal(env.SnowDeltas, actual.SnowDeltas);
        Assert.Equal(env.SandDeltas, actual.SandDeltas);
        Assert.Equal(env.PollutionDeltas, actual.PollutionDeltas);
        Assert.Equal(env.Conditions, actual.Conditions);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(59)]
    [InlineData(60)]
    [InlineData(123)]
    [InlineData(12345)]
    public void Environment_InMapSnapshot_NeverCollidesWithHostTileId(int tileId)
    {
        var snap = new MapSnapshotData
        {
            SettlementKey = "s_snap",
            SettlementName = "Test",
            SizeX = 8,
            SizeZ = 8,
            HostTileId = tileId,
            HostLayerId = 0,
            HostRenderWorld = false,
            TerrainGrid = new ushort[64],
            RoofGrid = new ushort[64],
            FogGrid = new byte[64],
            FoundationGrid = new ushort[64],
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment
                {
                    Flags = ReplicaEnvironmentFlags.GasFull | ReplicaEnvironmentFlags.SnowFull |
                            ReplicaEnvironmentFlags.PollutionFull,
                    Flags2 = ReplicaEnvironmentFlags2.HasConditions,
                    SnowFullGrid = new byte[64],
                    PollutionFullMask = new byte[8]
                }
            }
        };
        snap.ColonyStatus.Environment!.GasCells.Add(new GasCell(12, 0x00_00_EF_00u));
        snap.ColonyStatus.Environment.SnowFullGrid[12] = 10;
        snap.ColonyStatus.Environment.PollutionFullMask[1] = 0b0001_0000;
        snap.ColonyStatus.Environment.Conditions.Add(new ReplicaGameCondition("ToxicFallout", 30000, false));

        var decoded = MapSnapshotData.Decode(snap.Encode());
        Assert.Equal(tileId, decoded.HostTileId);
        Assert.NotNull(decoded.ColonyStatus?.Environment);
        Assert.Equal(0x00_00_EF_00u, decoded.ColonyStatus!.Environment!.GasCells.Single().Packed);
        Assert.Equal(10, decoded.ColonyStatus.Environment.SnowFullGrid[12]);
        Assert.Equal(0b0001_0000, decoded.ColonyStatus.Environment.PollutionFullMask[1]);
        Assert.Equal("ToxicFallout", decoded.ColonyStatus.Environment.Conditions.Single().DefName);
    }

    [Fact]
    public void Environment_CatchUpMerge_CombinesGasFullWithDeltasAndPreservesClearedCells()
    {
        var f1 = MakeBaseBatch(withForecast: false, withWalk: false);
        f1.ColonyStatus!.Environment = new ReplicaEnvironment { Flags = ReplicaEnvironmentFlags.GasFull };
        f1.ColonyStatus.Environment.GasCells.Add(new GasCell(5, 0x0000FF00u));
        f1.ColonyStatus.Environment.GasCells.Add(new GasCell(6, 0x0000FF00u));
        f1.ColonyStatus.Environment.Flags2 = ReplicaEnvironmentFlags2.HasConditions;
        f1.ColonyStatus.Environment.Conditions.Add(new ReplicaGameCondition("ToxicFallout", 50000, false));

        var f2 = MakeBaseBatch(withForecast: false, withWalk: false);
        f2.Sequence = 8;
        f2.ColonyStatus!.Environment = new ReplicaEnvironment { Flags = ReplicaEnvironmentFlags.GasDelta };
        f2.ColonyStatus.Environment.GasCells.Add(new GasCell(5, 0u)); // cleared
        f2.ColonyStatus.Environment.GasCells.Add(new GasCell(9, 0x00007F00u)); // expanded

        var merged = ReplicaCatchUp.Merge([f1, f2]);
        var env = merged.ColonyStatus?.Environment;
        Assert.NotNull(env);
        Assert.True(env!.Flags.HasFlag(ReplicaEnvironmentFlags.GasFull));
        Assert.Equal([new GasCell(6, 0x0000FF00u), new GasCell(9, 0x00007F00u)], env.GasCells);
        Assert.Equal("ToxicFallout", env.Conditions.Single().DefName);
    }

    [Fact]
    public void Environment_WriteTailRewindsCleanlyWhenOverBudget()
    {
        var status = new ReplicaColonyStatus
        {
            Environment = new ReplicaEnvironment { Flags = ReplicaEnvironmentFlags.GasFull }
        };
        for (int i = 0; i < 100; i++)
            status.Environment.GasCells.Add(new GasCell(i, 0x0000FF00u));

        using var writer = new BinaryPackWriter(256);
        var writeMethod = typeof(ReplicaColonyStatus).GetMethod("Write",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
            [typeof(BinaryPackWriter), typeof(ReplicaColonyStatus), typeof(int)])!;
        writeMethod.Invoke(null, [writer, status, 60]);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var decoded = ReplicaColonyStatus.Read(ref reader);
        Assert.NotNull(decoded);
        Assert.Null(decoded!.Environment);
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void Environment_LegacyStatusWithoutMarker_DecodesCleanlyWithNullEnvironment()
    {
        var batch = MakeBaseBatch(withForecast: true, withWalk: true);
        using var w = new BinaryPackWriter(256);
        batch.Write(w);
        var r = new BinaryPackReader(w.WrittenSpan);
        var decoded = ReplicaDeltaBatchPacket.Read(ref r);
        Assert.Equal(0, r.Remaining);
        Assert.Null(decoded.ColonyStatus?.Environment);
        Assert.Equal("预计 2 天后袭击", decoded.ColonyStatus?.Forecast?.Label);
        Assert.Equal(0x12345678u, decoded.PawnDeltas[0].WalkRoute);
    }

    [Fact]
    public void ViewportPolicy_IsNearAnyView_RespectsPaddingAndFallback()
    {
        var policy = new ReplicaViewportPolicy();
        // No views / not active -> fallback true so gas isn't suppressed blindly.
        Assert.True(policy.IsNearAnyView(10, 10));

        policy.Expect("v1", 1);
        policy.Report(new ReplicaViewportPacket
        {
            ViewerId = "v1",
            SnapshotId = 1,
            Active = true,
            MinX = 100,
            MinZ = 100,
            MaxX = 140,
            MaxZ = 130
        }, 250, 250, 1000);
        Assert.True(policy.BeginSample(true, 1, 1500));

        Assert.True(policy.IsNearAnyView(120, 115, 16)); // inside
        Assert.True(policy.IsNearAnyView(84, 100, 16));  // exact pad edge
        Assert.True(policy.IsNearAnyView(156, 146, 16)); // exact corner pad
        Assert.False(policy.IsNearAnyView(83, 100, 16)); // outside pad
        Assert.False(policy.IsNearAnyView(200, 200, 16)); // far outside

        // Disabled viewport optimization -> always true.
        Assert.False(policy.BeginSample(false, 1, 1600));
        Assert.True(policy.IsNearAnyView(200, 200, 16));
    }

    [Fact]
    public void CatchUpMerge_GasOnlyStatus_PreservesPriorResourcesAndColonists()
    {
        var full = MakeBaseBatch(withForecast: false, withWalk: false);
        full.ColonyStatus!.Resources["Steel"] = 420;
        full.ColonyStatus.Colonists.Add(new ReplicaColonistStatus(101, 80, 70, 60, ReplicaActivity.None, "Hauling"));
        full.ColonyStatus.Environment = new ReplicaEnvironment { Flags = ReplicaEnvironmentFlags.GasDelta };
        full.ColonyStatus.Environment.GasCells.Add(new GasCell(10, 0x00_00_E0_00u));

        var fastGas = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_env",
            Sequence = 8,
            HostSimTime = 13.0f,
            HostTimeSpeed = 1,
            HasEnvSync = false,
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment { Flags = ReplicaEnvironmentFlags.GasDelta }
            }
        };
        fastGas.ColonyStatus.Environment.GasCells.Add(new GasCell(10, 0u));
        fastGas.ColonyStatus.Environment.GasCells.Add(new GasCell(11, 0x00_00_60_00u));

        var merged = ReplicaCatchUp.Merge([full, fastGas]);
        Assert.NotNull(merged.ColonyStatus);
        Assert.Equal(420, merged.ColonyStatus!.Resources["Steel"]);
        Assert.Single(merged.ColonyStatus.Colonists);
        Assert.Equal(101, merged.ColonyStatus.Colonists[0].ThingId);
        Assert.Equal([new GasCell(10, 0u), new GasCell(11, 0x00_00_60_00u)], merged.ColonyStatus.Environment!.GasCells);
    }

    [Fact]
    public async Task FastGasOnlyDeltaBatch_CompressesCompactlyAndRoundTrips()
    {
        var env = new ReplicaEnvironment { Flags = ReplicaEnvironmentFlags.GasDelta };
        for (int i = 0; i < 200; i++)
            env.GasCells.Add(new GasCell(5000 + i, ReplicaEnvironment.QuantizeGas(0x00_00_98_00u)));

        var batch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_env",
            Sequence = 9,
            HostFrameMs = 123456,
            HostTicksGame = 9000,
            HostTimeSpeed = 1,
            HasEnvSync = false,
            ColonyStatus = new ReplicaColonyStatus { Environment = env }
        };

        var frame = FrameCodec.Encode(batch);
        Assert.True(frame.WireBytes < 1500, $"Expected compact gas-only frame (<1500 B), got {frame.WireBytes} B");
        using var ms = new MemoryStream(frame.Buffer);
        var readResult = await FrameCodec.ReadPacketAsync(ms, CancellationToken.None);
        Assert.NotNull(readResult);
        var decoded = (ReplicaDeltaBatchPacket)readResult!.Value.Packet;
        Assert.False(decoded.HasEnvSync);
        Assert.NotNull(decoded.ColonyStatus?.Environment);
        Assert.Equal(200, decoded.ColonyStatus!.Environment!.GasCells.Count);
        Assert.Equal(0x00_00_A0_00u, decoded.ColonyStatus.Environment.GasCells[0].Packed);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 8)]
    [InlineData(15, 8)]
    [InlineData(16, 32)]
    [InlineData(32, 32)]
    [InlineData(47, 32)]
    [InlineData(48, 64)]
    [InlineData(152, 160)]
    [InlineData(239, 224)]
    [InlineData(240, 255)]
    [InlineData(255, 255)]
    public void QuantizeGas_UsesCenteredNineLevelMapping(byte input, byte expected)
    {
        Assert.Equal(expected, ReplicaEnvironment.QuantizeGasChannel(input));
        uint packed = (uint)input << 8;
        Assert.Equal((uint)expected << 8, ReplicaEnvironment.QuantizeGas(packed));
    }
}
