using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class DedicatedServerAndAntiDupeTests
{
    [Fact]
    public void EscrowLedger_BlocksDuplicateNonce_AndDoublePawnDispatch()
    {
        using var db = new ServerDatabase(":memory:");
        var admins = new HashSet<string>();
        var p1 = db.AuthenticateOrCreatePlayer("", "", "Alice", "saveA", 10000, admins);
        var p2 = db.AuthenticateOrCreatePlayer("", "", "Bob", "saveB", 10000, admins);

        var prep = new TransferPreparePacket
        {
            ClientNonce = "nonce-001",
            Kind = TransferKind.RaidReinforcePawns,
            TargetPlayerId = p2.PlayerId,
            TargetSettlementKey = "stl_bob_100",
            PawnUids = new List<string> { $"{p1.PlayerId}_pawn_42" },
            DeclaredMarketValue = 5000,
            Summary = "1 elite shooter",
            PayloadBlob = new byte[] { 1, 2, 3, 4 }
        };

        // 1. First transfer locks cleanly.
        var r1 = db.TryPrepareTransfer(p1.PlayerId, "Alice", prep, 250000);
        Assert.True(r1.Ok);
        Assert.Equal(TransferState.Locked, r1.State);
        Assert.Equal(PawnLocationState.InTransit, db.GetPawnLocation($"{p1.PlayerId}_pawn_42"));

        // 2. SL-replay with identical ClientNonce is blocked.
        var rDupNonce = db.TryPrepareTransfer(p1.PlayerId, "Alice", prep, 250000);
        Assert.False(rDupNonce.Ok);
        Assert.Equal(TransferState.Rejected, rDupNonce.State);

        // 3. Recipient acknowledges delivery -> pawn transitions to AtRemoteHost.
        Assert.True(db.AckTransfer(r1.TransferId, p2.PlayerId, accepted: true));
        Assert.Equal(PawnLocationState.AtRemoteHost, db.GetPawnLocation($"{p1.PlayerId}_pawn_42"));

        // 4. Attempting to dispatch the same pawn again with a NEW nonce is blocked by global pawn registry!
        var prep2 = new TransferPreparePacket
        {
            ClientNonce = "nonce-002",
            Kind = TransferKind.VisitSupportPawns,
            TargetPlayerId = p2.PlayerId,
            TargetSettlementKey = "stl_bob_100",
            PawnUids = new List<string> { $"{p1.PlayerId}_pawn_42" },
            DeclaredMarketValue = 5000,
            PayloadBlob = new byte[] { 5, 6 }
        };
        var rDupPawn = db.TryPrepareTransfer(p1.PlayerId, "Alice", prep2, 250000);
        Assert.False(rDupPawn.Ok);

        // 5. Return transfer transitions pawn back to Home.
        var ret = new TransferPreparePacket
        {
            ClientNonce = "nonce-ret-001",
            Kind = TransferKind.PawnReturn,
            TargetPlayerId = p1.PlayerId,
            TargetSettlementKey = "stl_alice_50",
            PawnUids = new List<string> { $"{p1.PlayerId}_pawn_42" },
            DeclaredMarketValue = 5200,
            PayloadBlob = new byte[] { 7, 8 }
        };
        var rRet = db.TryPrepareTransfer(p2.PlayerId, "Bob", ret, 250000);
        Assert.True(rRet.Ok);
        Assert.True(db.AckTransfer(rRet.TransferId, p1.PlayerId, accepted: true));
        Assert.Equal(PawnLocationState.Home, db.GetPawnLocation($"{p1.PlayerId}_pawn_42"));

        // Audit logs captured both dupe attempts.
        var logs = db.GetRecentAuditLogs(20);
        Assert.Contains(logs, l => l.Category == "DUPE_NONCE");
        Assert.Contains(logs, l => l.Category == "PAWN_DUPE");
    }

    [Fact]
    public void ServerDatabase_DetectsSaveRollback_AndRecordsAudit()
    {
        using var db = new ServerDatabase(":memory:");
        var admins = new HashSet<string>();
        var first = db.AuthenticateOrCreatePlayer("", "", "Charlie", "save_xyz", 50000, admins);
        Assert.True(first.Ok);
        Assert.False(first.SaveRollbackDetected);

        // Reconnect with an older save tick on the same SaveGuid (SL rollback).
        var second = db.AuthenticateOrCreatePlayer(first.PlayerId, first.IssuedToken, "Charlie", "save_xyz", 35000, admins);
        Assert.True(second.Ok);
        Assert.True(second.SaveRollbackDetected);

        var logs = db.GetRecentAuditLogs(10);
        Assert.Contains(logs, l => l.Category == "SL_ROLLBACK" && l.PlayerId == first.PlayerId);
    }

    [Fact]
    public async Task DedicatedServer_12ConcurrentClients_ModPolicyFanoutRaidAndAdmin()
    {
        var cfg = new ServerConfig
        {
            ServerName = "RimSphere 12-Player Test",
            BindAddress = "127.0.0.1",
            Port = 0, // ephemeral OS port
            MaxPlayers = 32,
            DatabasePath = ":memory:",
            ModPolicy = new ModPolicyConfig
            {
                ClientOptionalAllowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "rimsphere.multiplayer",
                    "jaxe.rimhud"
                }
            },
            RequiredMods = new List<ModDescriptor>
            {
                new() { PackageId = "ludeon.rimworld", Name = "Core", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
                new() { PackageId = "brrainz.harmony", Name = "Harmony", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
                new() { PackageId = "vanillaexpanded.core", Name = "VEF", Category = ModCategory.CoreContent, LoadOrderIndex = 2 }
            }
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        var clients = new List<RimSphereClientTransport>();
        var welcomed = new WelcomePacket?[12];
        var receivedDeltas = new int[12];
        var receivedRaidAlerts = new int[12];
        var adminResponses = new AdminResponsePacket?[12];

        try
        {
            // Connect 12 clients concurrently; each client has different extra client-only UI/Chinese mods.
            for (int i = 0; i < 12; i++)
            {
                var client = new RimSphereClientTransport();
                clients.Add(client);
                var hello = new HelloPacket
                {
                    GameVersion = "1.7.5041 rev1065",
                    DisplayName = $"Player{i:00}",
                    RequestedMode = i < 6 ? PlayMode.Independent : PlayMode.PureCoop,
                    ActiveMods = new List<ModDescriptor>
                    {
                        new() { PackageId = "ludeon.rimworld", Category = ModCategory.OfficialDlc, LoadOrderIndex = 0 },
                        new() { PackageId = "brrainz.harmony", Category = ModCategory.CoreContent, LoadOrderIndex = 1 },
                        new() { PackageId = "vanillaexpanded.core", Category = ModCategory.CoreContent, LoadOrderIndex = 2 },
                        new() { PackageId = $"player{i}.custom.zh", Category = ModCategory.ClientOptional, LoadOrderIndex = 3 },
                        new() { PackageId = "jaxe.rimhud", Category = ModCategory.CoreContent, LoadOrderIndex = 4 }
                    }
                };
                client.Connect("127.0.0.1", server.BoundPort, hello);
            }

            await WaitUntilAsync(() =>
            {
                DrainAll(clients, welcomed, receivedDeltas, receivedRaidAlerts, adminResponses);
                return welcomed.All(w => w != null);
            }, 5000);

            Assert.All(welcomed, w => Assert.NotNull(w));
            Assert.All(welcomed, w => Assert.Equal(2, w!.AllowedClientOptionalModCount));

            // First player registered on fresh DB becomes SuperAdmin (or find the SuperAdmin index since connects are async).
            int superAdminIdx = Array.FindIndex(welcomed, w => w!.Role == PlayerRole.SuperAdmin);
            Assert.True(superAdminIdx >= 0, "Expected one SuperAdmin on fresh DB.");
            int regularIdx = (superAdminIdx + 1) % 12;

            // Register settlement for host (index 0) and wait until server confirms registration before subscribing viewers.
            clients[0].Send(new SettlementRegisterPacket
            {
                SettlementKey = "stl_main_base",
                SettlementName = "Alpha Colony",
                TileId = 1024,
                LayerId = 0,
                CoopOpen = true
            });

            await WaitUntilAsync(() => server.Database.GetAllSettlements().Any(s => s.SettlementKey == "stl_main_base"), 3000);

            for (int v = 1; v <= 5; v++)
                clients[v].Send(new ReplicaSubscribePacket { TargetSettlementKey = "stl_main_base", RequestControl = true });

            await WaitUntilAsync(() => server.ReplicaRouter.GetViewers("stl_main_base").Count == 5, 3000);

            // Host uploads ONE delta batch -> server fans out to all 5 viewers.
            clients[0].Send(new ReplicaDeltaBatchPacket
            {
                SettlementKey = "stl_main_base",
                Sequence = 1,
                HostSimTime = 50f,
                PawnDeltas = new List<CompactPawnDelta>
                {
                    new() { ThingId = 77, X = 42.5f, Z = 88.25f, HealthPercent = 100, Flags = 0x01 }
                }
            });

            // Host broadcasts Raid Help Alert to online peers.
            clients[0].Send(new RaidHelpAlertPacket
            {
                AlertId = "raid_01",
                SettlementKey = "stl_main_base",
                SettlementName = "Alpha Colony",
                EnemyFactionLabel = "Mechanoid Hive",
                ThreatPoints = 4500f
            });

            // Admin checks /status, regular player gets denied on /ban.
            clients[superAdminIdx].Send(new AdminCommandPacket { RequestId = "a1", CommandLine = "/status" });
            clients[regularIdx].Send(new AdminCommandPacket { RequestId = "a2", CommandLine = "/ban p_fake" });

            await WaitUntilAsync(() =>
            {
                DrainAll(clients, welcomed, receivedDeltas, receivedRaidAlerts, adminResponses);
                bool all5GotDelta = Enumerable.Range(1, 5).All(i => receivedDeltas[i] >= 1);
                bool peersGotRaid = Enumerable.Range(1, 11).All(i => receivedRaidAlerts[i] >= 1);
                return all5GotDelta && peersGotRaid && adminResponses[superAdminIdx] != null && adminResponses[regularIdx] != null;
            }, 5000);

            for (int v = 1; v <= 5; v++) Assert.Equal(1, receivedDeltas[v]);
            Assert.Equal(0, receivedDeltas[0]); // Host does not echo delta back to itself.
            for (int v = 6; v < 12; v++) Assert.Equal(0, receivedDeltas[v]); // Unsubscribed players get 0 replica traffic!
            Assert.True(adminResponses[superAdminIdx]!.Ok);
            Assert.Contains("Online=12/32", adminResponses[superAdminIdx]!.Output);
            Assert.False(adminResponses[regularIdx]!.Ok);
            Assert.Contains("Permission denied", adminResponses[regularIdx]!.Output);

            // Verify idle unsubscribed client bandwidth stays minuscule (< 4 KB total even including full handshake!).
            Assert.True(clients[11].Telemetry.TotalWireReceived < 4096,
                $"Idle client received {clients[11].Telemetry.TotalWireReceived} B");
        }
        finally
        {
            foreach (var c in clients) c.Dispose();
        }
    }

    [Fact]
    public void HeartbeatRollback_LogsOnceAndDoesNotSpamRepeatedly()
    {
        using var db = new ServerDatabase(":memory:");
        var admins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var auth = db.AuthenticateOrCreatePlayer("", "", "Host", "save_alpha", 10000, admins);
        Assert.True(auth.Ok);

        db.UpsertSettlement(auth.PlayerId, "Host", new SettlementRegisterPacket
        {
            SettlementKey = "stl_host_1",
            SettlementName = "Alpha",
            TileId = 1,
            LayerId = 0,
            CoopOpen = true
        }, protectionHours: 0);

        // First regressed heartbeat (10000 -> 5000) MUST trigger rollback detection once.
        db.UpdateSettlementHeartbeat(auth.PlayerId, new ColonyStatsHeartbeatPacket
        {
            SettlementKey = "stl_host_1",
            ColonistCount = 4,
            Wealth = 1000,
            DaysPassed = 1,
            SaveTicksGame = 5000,
            CoopOpen = true
        }, out bool firstRollback);
        Assert.True(firstRollback);

        // Subsequent heartbeats at or after the new tick MUST NOT spam rollback warnings!
        db.UpdateSettlementHeartbeat(auth.PlayerId, new ColonyStatsHeartbeatPacket
        {
            SettlementKey = "stl_host_1",
            ColonistCount = 4,
            Wealth = 1000,
            DaysPassed = 1,
            SaveTicksGame = 5000,
            CoopOpen = true
        }, out bool secondRollback);
        Assert.False(secondRollback);

        db.UpdateSettlementHeartbeat(auth.PlayerId, new ColonyStatsHeartbeatPacket
        {
            SettlementKey = "stl_host_1",
            ColonistCount = 4,
            Wealth = 1000,
            DaysPassed = 1,
            SaveTicksGame = 5900,
            CoopOpen = true
        }, out bool thirdRollback);
        Assert.False(thirdRollback);
    }

    [Fact]
    public async Task EmbeddedServer_StartsAcceptsClientAndDisposesCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rimsphere_emb_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "server.json");
        var logs = new List<string>();

        try
        {
            var cfg = new ServerConfig
            {
                ServerName = "Embedded Test",
                BindAddress = "127.0.0.1",
                Port = 0, // OS ephemeral port
                DatabasePath = "server_data/embedded.db",
                EnableLanDiscovery = false
            };
            cfg.Save(cfgPath);

            using var handle = EmbeddedServerHandle.Start(cfgPath, logs.Add);
            Assert.True(handle.BoundPort > 0);
            Assert.Equal("127.0.0.1", handle.BindAddress);
            Assert.True(File.Exists(Path.Combine(tempDir, "server_data", "embedded.db")));

            using var client = new RimSphereClientTransport();
            WelcomePacket? welcome = null;
            client.Connect("127.0.0.1", handle.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041 rev1065",
                DisplayName = "EmbeddedHost",
                RequestedMode = PlayMode.Independent
            });

            await WaitUntilAsync(() =>
            {
                client.DrainEvents(ev =>
                {
                    if (ev.Kind == ClientTransportEventKind.Packet && ev.PacketData is WelcomePacket w)
                        welcome = w;
                });
                return welcome != null;
            }, 5000);

            Assert.NotNull(welcome);
            Assert.Contains(logs, l => l.Contains("Listening on 127.0.0.1:", StringComparison.Ordinal));
            Assert.Contains(logs, l => l.Contains("EmbeddedHost", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PingPacket_ReportsClientRttToServerAndBroadcastsToAllPlayers()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Ping Sync Test",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnableLanDiscovery = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var host = new RimSphereClientTransport();
        using var guest = new RimSphereClientTransport();
        bool hostWelcomed = false;
        bool guestWelcomed = false;
        int guestPingSeenByHost = 0;

        host.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Host" });
        guest.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Guest" });

        await WaitUntilAsync(() =>
        {
            host.DrainEvents(ev =>
            {
                if (ev.Kind == ClientTransportEventKind.Packet && ev.PacketData is WelcomePacket) hostWelcomed = true;
            });
            guest.DrainEvents(ev =>
            {
                if (ev.Kind == ClientTransportEventKind.Packet && ev.PacketData is WelcomePacket) guestWelcomed = true;
            });
            return hostWelcomed && guestWelcomed;
        }, 5000);

        Assert.True(hostWelcomed && guestWelcomed);

        guest.Send(new PingPacket { TimestampMs = Environment.TickCount64, ReportedPingMs = 62 });

        await WaitUntilAsync(() =>
        {
            host.DrainEvents(ev =>
            {
                if (ev.Kind == ClientTransportEventKind.Packet && ev.PacketData is PlayerListPacket pl)
                {
                    var g = pl.Players.FirstOrDefault(p => p.DisplayName == "Guest");
                    if (g != null && g.PingMs == 62) guestPingSeenByHost = g.PingMs;
                }
            });
            return guestPingSeenByHost == 62;
        }, 5000);

        Assert.Equal(62, guestPingSeenByHost);
    }

    private static void DrainAll(
        List<RimSphereClientTransport> clients,
        WelcomePacket?[] welcomed,
        int[] receivedDeltas,
        int[] receivedRaidAlerts,
        AdminResponsePacket?[] adminResponses)
    {
        for (int i = 0; i < clients.Count; i++)
        {
            int idx = i;
            clients[idx].DrainEvents(ev =>
            {
                if (ev.Kind != ClientTransportEventKind.Packet) return;
                switch (ev.PacketData)
                {
                    case WelcomePacket w: welcomed[idx] = w; break;
                    case ReplicaDeltaBatchPacket: receivedDeltas[idx]++; break;
                    case RaidHelpAlertPacket: receivedRaidAlerts[idx]++; break;
                    case AdminResponsePacket ar: adminResponses[idx] = ar; break;
                }
            });
        }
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
