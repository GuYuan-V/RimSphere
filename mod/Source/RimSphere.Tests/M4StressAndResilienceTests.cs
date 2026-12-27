using System.Net;
using RimSphere.Compat.Api;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class M4StressAndResilienceTests
{
    [Fact]
    public async Task PublicServer_20ConcurrentPlayers_120Mods_DualFanoutSustainedBandwidthBudget()
    {
        // Build a heavy 120-mod server list (110 core + 10 client-optional).
        var serverCoreMods = new List<ModDescriptor>
        {
            new() { PackageId = "ludeon.rimworld", Name = "Core", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
            new() { PackageId = "brrainz.harmony", Name = "Harmony", Category = ModCategory.CoreContent, LoadOrderIndex = 1 }
        };
        for (int m = 2; m < 110; m++)
        {
            serverCoreMods.Add(new ModDescriptor
            {
                PackageId = $"megapack.content.mod{m:000}",
                Name = $"Content Mod {m:000}",
                Version = "1.7.0",
                Category = ModCategory.CoreContent,
                LoadOrderIndex = m
            });
        }

        var cfg = new ServerConfig
        {
            ServerName = "RimSphere 20-Player Stress Test",
            BindAddress = "127.0.0.1",
            Port = 0,
            EnableLanDiscovery = false,
            MaxPlayers = 32,
            DatabasePath = ":memory:",
            ModPolicy = new ModPolicyConfig
            {
                ClientOptionalAllowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "rimsphere.multiplayer",
                    "jaxe.rimhud",
                    "brrainz.cameraplus"
                }
            },
            RequiredMods = serverCoreMods
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        const int totalPlayers = 20;
        var clients = new List<RimSphereClientTransport>(totalPlayers);
        var welcomed = new WelcomePacket?[totalPlayers];
        var deltaCounts = new int[totalPlayers];

        void DrainAll()
        {
            for (int i = 0; i < clients.Count; i++)
            {
                int idx = i;
                clients[idx].DrainEvents(ev =>
                {
                    if (ev.PacketData is WelcomePacket w) welcomed[idx] = w;
                    else if (ev.PacketData is ReplicaDeltaBatchPacket) deltaCounts[idx]++;
                }, maxPerTick: 256);
            }
        }

        try
        {
            // Connect 20 players concurrently, each with all 110 core mods + 5 unique client-only UI/CN mods!
            for (int i = 0; i < totalPlayers; i++)
            {
                var c = new RimSphereClientTransport();
                clients.Add(c);
                var active = new List<ModDescriptor>(serverCoreMods);
                active.Add(new ModDescriptor { PackageId = "jaxe.rimhud", Category = ModCategory.CoreContent, LoadOrderIndex = 110 });
                active.Add(new ModDescriptor { PackageId = $"player{i}.megapack.zh", Category = ModCategory.ClientOptional, LoadOrderIndex = 111 });
                active.Add(new ModDescriptor { PackageId = "brrainz.cameraplus", Category = ModCategory.CoreContent, LoadOrderIndex = 112 });

                c.Connect("127.0.0.1", server.BoundPort, new HelloPacket
                {
                    GameVersion = "1.7.5041 rev1065",
                    DisplayName = $"StressP{i:00}",
                    RequestedMode = i < 10 ? PlayMode.Independent : PlayMode.PureCoop,
                    ActiveMods = active
                });
            }

            await WaitUntilAsync(() => { DrainAll(); return welcomed.All(w => w != null); }, 8000);
            Assert.All(welcomed, w => Assert.NotNull(w));

            // 2 host colonies (index 0 and 1) register; 5 co-op viewers subscribe to Host 0 (indices 10..14)
            // and 5 co-op viewers subscribe to Host 1 (indices 15..19). Players 2..9 stay idle independent colonies!
            clients[0].Send(new SettlementRegisterPacket { SettlementKey = "stl_host0", SettlementName = "NorthBase", TileId = 100, CoopOpen = true });
            clients[1].Send(new SettlementRegisterPacket { SettlementKey = "stl_host1", SettlementName = "SouthBase", TileId = 200, CoopOpen = true });
            await WaitUntilAsync(() => server.Database.GetAllSettlements().Count == 2, 3000);

            for (int v = 10; v < 15; v++)
                clients[v].Send(new ReplicaSubscribePacket { TargetSettlementKey = "stl_host0", RequestControl = true });
            for (int v = 15; v < 20; v++)
                clients[v].Send(new ReplicaSubscribePacket { TargetSettlementKey = "stl_host1", RequestControl = true });

            await WaitUntilAsync(() =>
                server.ReplicaRouter.GetViewers("stl_host0").Count == 5 &&
                server.ReplicaRouter.GetViewers("stl_host1").Count == 5, 3000);

            // Stream 15 consecutive heavy combat ticks (30 moving pawns + 8 projectiles per tick) from EACH host!
            const int ticks = 15;
            long viewerBytesBefore = clients[10].Telemetry.TotalWireReceived;

            for (int t = 0; t < ticks; t++)
            {
                foreach (int hostIdx in new[] { 0, 1 })
                {
                    var batch = new ReplicaDeltaBatchPacket
                    {
                        SettlementKey = hostIdx == 0 ? "stl_host0" : "stl_host1",
                        Sequence = (uint)(t + 1),
                        HostSimTime = t * 0.1f
                    };
                    for (int p = 0; p < 30; p++)
                    {
                        batch.PawnDeltas.Add(new CompactPawnDelta
                        {
                            ThingId = 500 + p,
                            X = 80f + p + t * 0.2f,
                            Z = 90f + (p % 6),
                            Rotation = (byte)(t % 4),
                            HealthPercent = 95,
                            Flags = 0x09,
                            PathSignature = 1000 + p,
                            DestX = 120f,
                            DestZ = 95f
                        });
                    }
                    for (int fx = 0; fx < 8; fx++)
                    {
                        batch.CombatVisuals.Add(new CombatVisualEvent
                        {
                            Kind = CombatVisualKind.ProjectileLaunch,
                            DefName = "Bullet_AssaultRifle",
                            SourceThingId = 500 + fx,
                            StartX = 85f,
                            StartZ = 92f,
                            TargetX = 115f,
                            TargetZ = 94f,
                            Value = 65f
                        });
                    }
                    clients[hostIdx].Send(batch);
                }
            }

            await WaitUntilAsync(() =>
            {
                DrainAll();
                return Enumerable.Range(10, 10).All(i => deltaCounts[i] == ticks);
            }, 6000);

            // All 10 subscribed co-op viewers received every single tick via 1-to-5 server fan-out!
            for (int v = 10; v < 20; v++) Assert.Equal(ticks, deltaCounts[v]);
            // All 8 idle independent colonies received ZERO replica traffic!
            for (int idle = 2; idle < 10; idle++) Assert.Equal(0, deltaCounts[idle]);

            // Measure average bytes per heavy combat tick received by a viewer (at 10Hz => bytesPerTick * 10 = B/s):
            long deltaWireBytes = clients[10].Telemetry.TotalWireReceived - viewerBytesBefore;
            double bytesPerTick = (double)deltaWireBytes / ticks;
            double projectedBytesPerSecAt10Hz = bytesPerTick * 10.0;
            Assert.True(projectedBytesPerSecAt10Hz < 20 * 1024,
                $"Expected heavy 30-pawn combat stream < 20 KB/s at 10Hz, got {projectedBytesPerSecAt10Hz / 1024.0:0.1} KB/s");
        }
        finally
        {
            foreach (var c in clients) c.Dispose();
        }
    }

    [Fact]
    public async Task LanDiscovery_ResponderAndClient_RoundtripOverLoopback()
    {
        await using var responder = new LanDiscoveryResponder(0, () => new LanServerBeacon
        {
            ServerName = "LAN RimSphere Room",
            TcpPort = 25670,
            OnlinePlayers = 4,
            MaxPlayers = 16,
            GameVersion = "1.7",
            RequiredCoreMods = 42,
            PasswordProtected = false
        });

        var found = await LanDiscoveryClient.ProbeAsync(responder.BoundPort, timeoutMs: 800, targetAddress: IPAddress.Loopback);
        Assert.Single(found);
        Assert.Equal("LAN RimSphere Room", found[0].ServerName);
        Assert.Equal(25670, found[0].TcpPort);
        Assert.Equal(42, found[0].RequiredCoreMods);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25);
        }
    }
}
