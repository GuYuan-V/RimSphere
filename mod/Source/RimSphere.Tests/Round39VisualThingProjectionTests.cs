using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round39VisualThingProjectionTests
{
    [Fact]
    public async Task Environment_VisualThingsAndRemovals_RoundTrip()
    {
        var batch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_vis",
            Sequence = 1,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment
                {
                    Flags2 = ReplicaEnvironmentFlags2.HasVisualThings
                           | ReplicaEnvironmentFlags2.HasVisualRemovals
                           | ReplicaEnvironmentFlags2.VisualFull
                }
            }
        };
        var env = batch.ColonyStatus.Environment;
        // White-tint mote with negative synthetic ID (HasColor should be stripped on wire)
        env.VisualThings.Add(new ReplicaVisualThing(-101, "Mote_ModAura", 12.5f, 24.25f, 3.5f, 3.5f, 90f, 0xFFFFFFC8u, ReplicaVisualThingFlags.None));
        // Custom-colored mote with negative synthetic ID
        env.VisualThings.Add(new ReplicaVisualThing(-102, "Mote_ModBeam", 20.0f, 30.0f, 1.25f, 9.5f, 45f, 0x33AAFFFFu, ReplicaVisualThingFlags.HasColor));
        // Skyfaller
        env.VisualThings.Add(new ReplicaVisualThing(103, "DropPodIncoming", 40.5f, 50.25f, 2.0f, 2.0f, 33.7f, 0xFFFFFFFFu, ReplicaVisualThingFlags.Skyfaller));
        // OrbitalBeam
        env.VisualThings.Add(new ReplicaVisualThing(104, "PowerBeam", 60.0f, 60.0f, 8.0f, 120.0f, 10.0f, 0xFFCC88E0u, ReplicaVisualThingFlags.OrbitalBeam | ReplicaVisualThingFlags.HasColor));
        env.RemovedVisualIds.Add(-103);
        env.RemovedVisualIds.Add(100);

        var frame = FrameCodec.Encode(batch);
        using var ms = new MemoryStream(frame.Buffer);
        var read = await FrameCodec.ReadPacketAsync(ms, CancellationToken.None);
        Assert.NotNull(read);
        var decoded = ((ReplicaDeltaBatchPacket)read!.Value.Packet).ColonyStatus?.Environment;
        Assert.NotNull(decoded);
        Assert.True((decoded!.Flags2 & ReplicaEnvironmentFlags2.VisualFull) != 0);
        Assert.True((decoded.Flags2 & ReplicaEnvironmentFlags2.HasVisualThings) != 0);
        Assert.True((decoded.Flags2 & ReplicaEnvironmentFlags2.HasVisualRemovals) != 0);
        Assert.Equal(4, decoded.VisualThings.Count);

        var m0 = decoded.VisualThings[0];
        Assert.Equal(-101, m0.ThingId);
        Assert.Equal("Mote_ModAura", m0.DefName);
        Assert.Equal(12.5f, m0.X, 1);
        Assert.Equal(24.25f, m0.Z, 1);
        Assert.Equal(3.5f, m0.Width, 1);
        Assert.Equal(3.5f, m0.Height, 1);
        Assert.Equal(0u, (uint)(m0.Flags & ReplicaVisualThingFlags.HasColor));
        Assert.Equal(0xFFFFFFC8u, m0.ColorRgba);

        var m1 = decoded.VisualThings[1];
        Assert.Equal(-102, m1.ThingId);
        Assert.Equal(0x33AAFFFFu, m1.ColorRgba);
        Assert.True((m1.Flags & ReplicaVisualThingFlags.HasColor) != 0);

        var m2 = decoded.VisualThings[2];
        Assert.Equal(ReplicaVisualThingFlags.Skyfaller, m2.Flags);
        Assert.Equal("DropPodIncoming", m2.DefName);

        var m3 = decoded.VisualThings[3];
        Assert.True((m3.Flags & ReplicaVisualThingFlags.OrbitalBeam) != 0);
        Assert.Equal(8.0f, m3.Width, 1);
        Assert.Equal(120.0f, m3.Height, 1);

        Assert.Equal([-103, 100], decoded.RemovedVisualIds);
    }

    [Fact]
    public void Environment_VisualThings_Merge_HandlesDeltaFullAndRespawn()
    {
        // 1. Delta + Delta: upsert, remove, and respawn override
        var d1 = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_vis",
            Sequence = 1,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment
                {
                    Flags2 = ReplicaEnvironmentFlags2.HasVisualThings | ReplicaEnvironmentFlags2.HasVisualRemovals
                }
            }
        };
        d1.ColonyStatus.Environment.VisualThings.Add(new ReplicaVisualThing(1, "Mote_A", 1, 1, 1, 1, 0, 0xFFFFFFFFu, ReplicaVisualThingFlags.None));
        d1.ColonyStatus.Environment.VisualThings.Add(new ReplicaVisualThing(2, "Mote_B", 2, 2, 1, 1, 0, 0xFFFFFFFFu, ReplicaVisualThingFlags.None));
        d1.ColonyStatus.Environment.RemovedVisualIds.Add(5);
        d1.ColonyStatus.Environment.RemovedVisualIds.Add(6);

        var d2 = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_vis",
            Sequence = 2,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment
                {
                    Flags2 = ReplicaEnvironmentFlags2.HasVisualThings | ReplicaEnvironmentFlags2.HasVisualRemovals
                }
            }
        };
        d2.ColonyStatus.Environment.VisualThings.Add(new ReplicaVisualThing(2, "Mote_B", 9, 9, 2, 2, 0, 0xFFFFFFFFu, ReplicaVisualThingFlags.None));
        d2.ColonyStatus.Environment.VisualThings.Add(new ReplicaVisualThing(5, "Mote_Respawn", 5, 5, 1, 1, 0, 0xFFFFFFFFu, ReplicaVisualThingFlags.None));
        d2.ColonyStatus.Environment.RemovedVisualIds.Add(1);

        var mDelta = ReplicaCatchUp.Merge([d1, d2]).ColonyStatus!.Environment!;
        Assert.False((mDelta.Flags2 & ReplicaEnvironmentFlags2.VisualFull) != 0);
        Assert.Equal(2, mDelta.VisualThings.Count);
        Assert.Equal(9f, mDelta.VisualThings.Single(v => v.ThingId == 2).X, 1);
        Assert.Contains(mDelta.VisualThings, v => v.ThingId == 5 && v.DefName == "Mote_Respawn");
        Assert.DoesNotContain(1, mDelta.VisualThings.Select(v => v.ThingId));
        Assert.Contains(1, mDelta.RemovedVisualIds);
        Assert.Contains(6, mDelta.RemovedVisualIds);
        Assert.DoesNotContain(5, mDelta.RemovedVisualIds);

        // 2. VisualFull + Delta: preserves VisualFull, applies removal and upsert
        var f1 = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_vis",
            Sequence = 1,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment
                {
                    Flags2 = ReplicaEnvironmentFlags2.VisualFull | ReplicaEnvironmentFlags2.HasVisualThings
                }
            }
        };
        f1.ColonyStatus.Environment.VisualThings.Add(new ReplicaVisualThing(10, "Mote_F1", 1, 1, 1, 1, 0, 0xFFFFFFFFu, ReplicaVisualThingFlags.None));
        f1.ColonyStatus.Environment.VisualThings.Add(new ReplicaVisualThing(11, "Mote_F2", 2, 2, 1, 1, 0, 0xFFFFFFFFu, ReplicaVisualThingFlags.None));

        var deltaAfterFull = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_vis",
            Sequence = 2,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment
                {
                    Flags2 = ReplicaEnvironmentFlags2.HasVisualThings | ReplicaEnvironmentFlags2.HasVisualRemovals
                }
            }
        };
        deltaAfterFull.ColonyStatus.Environment.RemovedVisualIds.Add(10);
        deltaAfterFull.ColonyStatus.Environment.VisualThings.Add(new ReplicaVisualThing(12, "Mote_F3", 3, 3, 1, 1, 0, 0xFFFFFFFFu, ReplicaVisualThingFlags.None));

        var mFullDelta = ReplicaCatchUp.Merge([f1, deltaAfterFull]).ColonyStatus!.Environment!;
        Assert.True((mFullDelta.Flags2 & ReplicaEnvironmentFlags2.VisualFull) != 0);
        Assert.Equal([11, 12], mFullDelta.VisualThings.Select(v => v.ThingId).OrderBy(x => x).ToList());
        Assert.Empty(mFullDelta.RemovedVisualIds);

        // 3. Delta + VisualFull: next VisualFull supersedes prior
        var mDeltaFull = ReplicaCatchUp.Merge([d1, f1]).ColonyStatus!.Environment!;
        Assert.True((mDeltaFull.Flags2 & ReplicaEnvironmentFlags2.VisualFull) != 0);
        Assert.Equal([10, 11], mDeltaFull.VisualThings.Select(v => v.ThingId).OrderBy(x => x).ToList());
        Assert.Empty(mDeltaFull.RemovedVisualIds);
    }

    [Fact]
    public void Environment_VisualThings_RewindsCleanlyWhenOverBudget()
    {
        var status = new ReplicaColonyStatus
        {
            Environment = new ReplicaEnvironment { Flags2 = ReplicaEnvironmentFlags2.HasVisualThings }
        };
        for (int i = 0; i < 20; i++)
            status.Environment.VisualThings.Add(new ReplicaVisualThing(100 + i, $"Mote_LongModEffect_{i}", 10 + i, 20 + i, 2f, 2f, i * 10f, 0xAA88FFFFu, ReplicaVisualThingFlags.HasColor));

        using var writer = new BinaryPackWriter(256);
        var writeMethod = typeof(ReplicaColonyStatus).GetMethod("Write",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
            [typeof(BinaryPackWriter), typeof(ReplicaColonyStatus), typeof(int)])!;
        writeMethod.Invoke(null, [writer, status, 96]);

        var reader = new BinaryPackReader(writer.WrittenSpan);
        var decoded = ReplicaColonyStatus.Read(ref reader);
        Assert.NotNull(decoded);
        Assert.Null(decoded!.Environment);
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void Environment_VisualThings_TwentyActiveEffects_UnderOneKilobyteAndIdleIsZeroBytes()
    {
        var emptyStatusBatch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_bw",
            Sequence = 1,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus()
        };
        var emptyEnvBatch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_bw",
            Sequence = 1,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus { Environment = new ReplicaEnvironment() }
        };
        var fEmpty = FrameCodec.Encode(emptyStatusBatch);
        var fEmptyEnv = FrameCodec.Encode(emptyEnvBatch);
        Assert.Equal(fEmpty.Buffer.Length, fEmptyEnv.Buffer.Length);

        var activeBatch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_bw",
            Sequence = 1,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment { Flags2 = ReplicaEnvironmentFlags2.HasVisualThings }
            }
        };
        var env = activeBatch.ColonyStatus.Environment;
        // 15 repeated mod spell motes
        for (int i = 0; i < 15; i++)
            env.VisualThings.Add(new ReplicaVisualThing(500 + i, "ModSpell_ArcaneSigil", 30 + i * 0.5f, 40 + i * 0.25f, 2.5f, 2.5f, i * 15f, 0xFFFFFFCCu, ReplicaVisualThingFlags.None));
        // 3 dual-attached beams
        for (int i = 0; i < 3; i++)
            env.VisualThings.Add(new ReplicaVisualThing(600 + i, "ModBeam_PlasmaLink", 50 + i, 55, 0.8f, 12.0f, 30f * i, 0x44EEFFFFu, ReplicaVisualThingFlags.HasColor));
        // 1 skyfaller + 1 orbital beam
        env.VisualThings.Add(new ReplicaVisualThing(700, "DropPodIncoming", 70f, 72f, 2.0f, 2.0f, 326.3f, 0xFFFFFFFFu, ReplicaVisualThingFlags.Skyfaller));
        env.VisualThings.Add(new ReplicaVisualThing(701, "PowerBeam", 80f, 82f, 6.0f, 110.0f, 5f, 0xFFDDAAFFu, ReplicaVisualThingFlags.OrbitalBeam | ReplicaVisualThingFlags.HasColor));

        var fActive = FrameCodec.Encode(activeBatch);
        Assert.True(fActive.Buffer.Length < 1024, $"Expected 20 active visual overlays < 1024 bytes, got {fActive.Buffer.Length} bytes.");
    }

    [Fact]
    public async Task Server_SessionOnlyDesk_GrantsSuperAdminToIndependentEvenWhenGuestConnectsFirst()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false,
            EnableLanDiscovery = false
        }, _ => { }, sessionOnlySettlements: true);
        server.Start();

        using var guest = new RimSphereClientTransport();
        using var owner = new RimSphereClientTransport();
        WelcomePacket? guestWelcome = null;
        WelcomePacket? ownerWelcome = null;

        // Guest (PureCoop) connects FIRST on a fresh in-memory desk server.
        guest.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            DisplayName = "Friend",
            RequestedMode = PlayMode.PureCoop
        });
        long until = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < until && guestWelcome == null)
        {
            guest.DrainEvents(e => { if (e.PacketData is WelcomePacket w) guestWelcome = w; });
            await Task.Delay(10);
        }

        // Owner (Independent) connects SECOND and must still receive SuperAdmin.
        owner.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            DisplayName = "Owner",
            RequestedMode = PlayMode.Independent
        });
        until = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < until && ownerWelcome == null)
        {
            owner.DrainEvents(e => { if (e.PacketData is WelcomePacket w) ownerWelcome = w; });
            await Task.Delay(10);
        }

        Assert.NotNull(guestWelcome);
        Assert.NotNull(ownerWelcome);
        Assert.Equal(PlayerRole.Player, guestWelcome!.Role);
        Assert.Equal(PlayerRole.SuperAdmin, ownerWelcome!.Role);
    }
}
