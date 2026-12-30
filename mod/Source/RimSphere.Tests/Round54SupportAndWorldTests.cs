using Microsoft.Data.Sqlite;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round54SupportAndWorldTests
{
    private static IPacket RoundTrip(IPacket packet) =>
        PacketRegistry.DeserializePayload(packet.Type, PacketRegistry.SerializePayload(packet));

    [Fact]
    public void SupportControlPacket_RoundTripsCleanly()
    {
        var src = new SupportControlPacket
        {
            TargetSettlementKey = "stl_alpha",
            OwnerPlayerId = "p_owner",
            PawnUids = new List<string> { "p_owner_p_1", "p_owner_p_2" },
            HostCanControl = true
        };

        var dst = Assert.IsType<SupportControlPacket>(RoundTrip(src));
        Assert.Equal("stl_alpha", dst.TargetSettlementKey);
        Assert.Equal("p_owner", dst.OwnerPlayerId);
        Assert.Equal(new[] { "p_owner_p_1", "p_owner_p_2" }, dst.PawnUids);
        Assert.True(dst.HostCanControl);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TransferPackets_RoundTripHostCanControl(bool hostCanControl)
    {
        var prep = new TransferPreparePacket
        {
            ClientNonce = "nonce_1",
            Kind = TransferKind.VisitSupportPawns,
            TargetPlayerId = "host_1",
            TargetSettlementKey = "stl_host",
            PawnUids = new List<string> { "sup_p_1" },
            DeclaredMarketValue = 1234,
            Summary = "Alice",
            PayloadBlob = new byte[] { 10, 20, 30 },
            HostCanControl = hostCanControl
        };
        var prepDst = Assert.IsType<TransferPreparePacket>(RoundTrip(prep));
        Assert.Equal(hostCanControl, prepDst.HostCanControl);

        var del = new TransferDeliverPacket
        {
            TransferId = "tx_1",
            Kind = TransferKind.RaidReinforcePawns,
            FromPlayerId = "sup_1",
            FromPlayerName = "Supporter",
            Summary = "Bob",
            PawnUids = new List<string> { "sup_p_2" },
            PayloadBlob = new byte[] { 40, 50 },
            HostCanControl = hostCanControl
        };
        var delDst = Assert.IsType<TransferDeliverPacket>(RoundTrip(del));
        Assert.Equal(hostCanControl, delDst.HostCanControl);
    }

    [Fact]
    public void ServerDatabase_MigratesLegacyEscrowSchema_AndPersistsHostCanControl()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"rimsphere_r54_{Guid.NewGuid():N}.db");
        try
        {
            // Seed a legacy escrow_transfers table WITHOUT host_can_control column.
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE escrow_transfers (
                        transfer_id TEXT PRIMARY KEY,
                        client_nonce TEXT NOT NULL UNIQUE,
                        kind INTEGER NOT NULL,
                        from_player_id TEXT NOT NULL,
                        from_player_name TEXT NOT NULL,
                        to_player_id TEXT NOT NULL,
                        target_settlement_key TEXT NOT NULL DEFAULT '',
                        pawn_uids_json TEXT NOT NULL DEFAULT '[]',
                        declared_value INTEGER NOT NULL DEFAULT 0,
                        summary TEXT NOT NULL DEFAULT '',
                        state INTEGER NOT NULL,
                        payload_blob BLOB NOT NULL,
                        created_at INTEGER NOT NULL,
                        updated_at INTEGER NOT NULL
                    );
                    """;
                cmd.ExecuteNonQuery();
            }

            using var db = new ServerDatabase(dbPath);
            var prep = db.TryPrepareTransfer("alice", "Alice", new TransferPreparePacket
            {
                ClientNonce = "r54_ctrl_true",
                Kind = TransferKind.VisitSupportPawns,
                TargetPlayerId = "bob",
                TargetSettlementKey = "stl_bob",
                PawnUids = new List<string> { "alice_p_7" },
                DeclaredMarketValue = 1500,
                Summary = "Scout",
                PayloadBlob = new byte[] { 1, 2, 3 },
                HostCanControl = true
            }, maxMarketValue: 250000);

            Assert.True(prep.Ok);
            var pending = db.GetPendingDeliveriesFor("bob");
            Assert.Single(pending);
            Assert.True(pending[0].HostCanControl);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task ServerHost_StampsSupportControlAndReturnAuthoritatively_AndAllowsClosedCoopSupportSubscribe()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Support Control Test",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var host = new RimSphereClientTransport();
        using var ally = new RimSphereClientTransport();

        WelcomePacket? wHost = null, wAlly = null;
        TransferDeliverPacket? hostGotTransfer = null;
        SupportControlPacket? hostGotCtrl = null;
        PawnReturnRequestPacket? hostGotReturn = null;
        ReplicaStreamStatePacket? hostStreamState = null;

        void Drain()
        {
            host.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wHost = w;
                else if (ev.PacketData is TransferDeliverPacket d) hostGotTransfer = d;
                else if (ev.PacketData is SupportControlPacket sc) hostGotCtrl = sc;
                else if (ev.PacketData is PawnReturnRequestPacket ret) hostGotReturn = ret;
                else if (ev.PacketData is ReplicaStreamStatePacket st) hostStreamState = st;
            });
            ally.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wAlly = w;
            });
        }

        host.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Host" });
        ally.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Ally" });
        await WaitUntilAsync(() => { Drain(); return wHost != null && wAlly != null; }, 4000);

        host.Send(new SettlementRegisterPacket { SettlementKey = "stl_host", SettlementName = "Home", TileId = 100, CoopOpen = false });
        await WaitUntilAsync(() => server.Database.GetAllSettlements().Any(s => s.SettlementKey == "stl_host"), 3000);

        string pawnUid = $"{wAlly!.AssignedPlayerId}_p_12";
        ally.Send(new TransferPreparePacket
        {
            ClientNonce = "r54_sup_1",
            Kind = TransferKind.VisitSupportPawns,
            TargetPlayerId = wHost!.AssignedPlayerId,
            TargetSettlementKey = "stl_host",
            PawnUids = new List<string> { pawnUid },
            DeclaredMarketValue = 2000,
            Summary = "Medic",
            PayloadBlob = new byte[] { 9, 8, 7 },
            HostCanControl = true
        });
        await WaitUntilAsync(() => { Drain(); return hostGotTransfer != null; }, 3000);
        Assert.NotNull(hostGotTransfer);
        Assert.True(hostGotTransfer!.HostCanControl);

        host.Send(new TransferAckPacket { TransferId = hostGotTransfer.TransferId, Accepted = true });
        await WaitUntilAsync(() => server.Database.GetPawnLocation(pawnUid) == PawnLocationState.AtRemoteHost, 3000);

        // Even with CoopOpen = false, supporter with active pawns can subscribe to view & command own pawns.
        ally.Send(new ReplicaSubscribePacket { TargetSettlementKey = "stl_host", RequestControl = true });
        await WaitUntilAsync(() => { Drain(); return hostStreamState != null && hostStreamState.ShouldStream; }, 3000);
        Assert.NotNull(hostStreamState);
        Assert.True(hostStreamState!.ShouldStream);

        // Spoofed OwnerPlayerId in SupportControlPacket & PawnReturnRequestPacket MUST be overwritten by server.
        ally.Send(new SupportControlPacket
        {
            TargetSettlementKey = "stl_host",
            OwnerPlayerId = "spoofed_player",
            PawnUids = new List<string> { pawnUid },
            HostCanControl = false
        });
        ally.Send(new PawnReturnRequestPacket
        {
            SettlementKey = "stl_host",
            OwnerPlayerId = "spoofed_player",
            PawnUids = new List<string> { pawnUid }
        });
        await WaitUntilAsync(() => { Drain(); return hostGotCtrl != null && hostGotReturn != null; }, 3000);
        Assert.Equal(wAlly.AssignedPlayerId, hostGotCtrl!.OwnerPlayerId);
        Assert.False(hostGotCtrl.HostCanControl);
        Assert.Equal(wAlly.AssignedPlayerId, hostGotReturn!.OwnerPlayerId);
    }

    [Fact]
    public async Task DeskMode_AllowsTwoIndependentColonies()
    {
        var cfg = new ServerConfig
        {
            ServerName = "CoopDesk Test",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { }, sessionOnlySettlements: true);
        server.Start();

        using var owner = new RimSphereClientTransport();
        using var friend = new RimSphereClientTransport();
        WelcomePacket? wOwner = null, wFriend = null;

        owner.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            DisplayName = "Owner",
            RequestedMode = PlayMode.Independent
        });
        friend.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            DisplayName = "Friend",
            RequestedMode = PlayMode.Independent
        });

        await WaitUntilAsync(() =>
        {
            owner.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) wOwner = w; });
            friend.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) wFriend = w; });
            return wOwner != null && wFriend != null;
        }, 4000);

        Assert.NotNull(wOwner);
        Assert.NotNull(wFriend);
        Assert.NotEqual(wOwner!.AssignedPlayerId, wFriend!.AssignedPlayerId);
    }

    [Fact]
    public void WorldParamsNpcLayout_RoundTripsLargeWelcomeAndSettlementRegister()
    {
        var wp = new WorldParamsDto
        {
            WorldName = "SharedTest",
            SeedString = "alpha-seed",
            PlanetCoverage = 0.3f,
            StorytellerDefName = "Cassandra",
            DifficultyDefName = "Rough",
            DefaultMapSize = 250,
            FactionDefs = new List<string> { "OutlanderCivil", "Pirate" },
            NpcFactions = new List<NpcFactionDto>
            {
                new() { DefName = "OutlanderCivil", Name = "北方联盟", ColorFromSpectrum = 0.25f },
                new() { DefName = "Pirate", Name = "铁爪帮", ColorFromSpectrum = 0.75f }
            },
            NpcSettlements = Enumerable.Range(0, 120).Select(i => new NpcSettlementDto
            {
                FactionIndex = i % 2,
                FactionDefName = i % 2 == 0 ? "OutlanderCivil" : "Pirate",
                TileId = 1000 + i * 7,
                LayerId = 0,
                Name = $"据点-{i:000}-星环测试基地名称较长以确保总长度超过四千字节"
            }).ToList()
        };

        var welcome = new WelcomePacket
        {
            ServerName = "World Sync Server",
            AssignedPlayerId = "p2",
            IssuedAuthToken = "tok",
            Role = PlayerRole.Player,
            WorldParams = wp,
            ServerCapacity = 16
        };
        byte[] welcomeBytes = PacketRegistry.SerializePayload(welcome);
        Assert.True(welcomeBytes.Length > 4096, $"Expected >4096 bytes to verify raised guard, got {welcomeBytes.Length}");
        var welcomeDst = Assert.IsType<WelcomePacket>(PacketRegistry.DeserializePayload(PacketType.Welcome, welcomeBytes));
        Assert.Equal(2, welcomeDst.WorldParams.NpcFactions.Count);
        Assert.Equal("北方联盟", welcomeDst.WorldParams.NpcFactions[0].Name);
        Assert.Equal(0.25f, welcomeDst.WorldParams.NpcFactions[0].ColorFromSpectrum, 3);
        Assert.Equal(120, welcomeDst.WorldParams.NpcSettlements.Count);
        Assert.Equal(1000 + 119 * 7, welcomeDst.WorldParams.NpcSettlements[119].TileId);
        Assert.Equal(wp.NpcSettlements[119].Name, welcomeDst.WorldParams.NpcSettlements[119].Name);

        var reg = new SettlementRegisterPacket
        {
            SettlementKey = "stl_1",
            SettlementName = "Origin",
            TileId = 500,
            LayerId = 0,
            WorldSetup = wp
        };
        var regDst = Assert.IsType<SettlementRegisterPacket>(RoundTrip(reg));
        Assert.NotNull(regDst.WorldSetup);
        Assert.Equal(2, regDst.WorldSetup!.NpcFactions.Count);
        Assert.Equal(120, regDst.WorldSetup.NpcSettlements.Count);
        Assert.Equal("铁爪帮", regDst.WorldSetup.NpcFactions[1].Name);
    }

    [Fact]
    public async Task ServerHost_PropagatesAuthoritativeNpcLayoutViaWorldLockedAndWelcome()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Authoritative World Test",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var p1 = new RimSphereClientTransport();
        using var p3 = new RimSphereClientTransport();
        WelcomePacket? w1 = null, w3 = null;
        ServerNoticePacket? p3Locked = null;

        p1.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            DisplayName = "Creator",
            RequestedMode = PlayMode.Independent,
            SupportsWorldSetup = true
        });
        p3.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            DisplayName = "Waiting",
            RequestedMode = PlayMode.Independent,
            SupportsWorldSetup = true
        });
        await WaitUntilAsync(() =>
        {
            p1.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) w1 = w; });
            p3.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) w3 = w; });
            return w1 != null && w3 != null;
        }, 4000);

        p1.Send(new SettlementRegisterPacket
        {
            SettlementKey = "stl_creator",
            SettlementName = "Capital",
            TileId = 42,
            LayerId = 0,
            WorldSetup = new WorldParamsDto
            {
                WorldName = "OneWorld",
                SeedString = "shared-seed",
                PlanetCoverage = 0.3f,
                DefaultMapSize = 250,
                FactionDefs = new List<string> { "OutlanderCivil" },
                NpcFactions = new List<NpcFactionDto>
                {
                    new() { DefName = "OutlanderCivil", Name = "晨曦联邦", ColorFromSpectrum = 0.42f }
                },
                NpcSettlements = new List<NpcSettlementDto>
                {
                    new() { FactionIndex = 0, FactionDefName = "OutlanderCivil", TileId = 777, LayerId = 0, Name = "星门哨站" }
                }
            }
        });

        await WaitUntilAsync(() =>
        {
            p3.DrainEvents(ev =>
            {
                if (ev.PacketData is ServerNoticePacket n && n.Code == "WORLD_LOCKED") p3Locked = n;
            });
            return p3Locked != null;
        }, 3000);

        Assert.NotNull(p3Locked);
        var lockedDto = System.Text.Json.JsonSerializer.Deserialize<WorldParamsDto>(p3Locked!.Message);
        Assert.NotNull(lockedDto);
        Assert.Single(lockedDto!.NpcFactions);
        Assert.Equal("晨曦联邦", lockedDto.NpcFactions[0].Name);
        Assert.Single(lockedDto.NpcSettlements);
        Assert.Equal(777, lockedDto.NpcSettlements[0].TileId);

        using var p2 = new RimSphereClientTransport();
        WelcomePacket? w2 = null;
        p2.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            DisplayName = "LateJoiner",
            RequestedMode = PlayMode.Independent,
            SupportsWorldSetup = true
        });
        await WaitUntilAsync(() =>
        {
            p2.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) w2 = w; });
            return w2 != null;
        }, 4000);

        Assert.NotNull(w2);
        Assert.Single(w2!.WorldParams.NpcFactions);
        Assert.Equal("晨曦联邦", w2.WorldParams.NpcFactions[0].Name);
        Assert.Equal(0.42f, w2.WorldParams.NpcFactions[0].ColorFromSpectrum, 3);
        Assert.Single(w2.WorldParams.NpcSettlements);
        Assert.Equal("星门哨站", w2.WorldParams.NpcSettlements[0].Name);
        Assert.Equal(777, w2.WorldParams.NpcSettlements[0].TileId);
    }

    [Fact]
    public async Task DeskMode_ExplicitAdminTogglePersistsAcrossReconnectAndAppliesLive()
    {
        var cfg = new ServerConfig
        {
            ServerName = "CoopDesk Admin Test",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false,
            BlockDevMode = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { }, sessionOnlySettlements: true);
        server.Start();

        using var owner = new RimSphereClientTransport();
        WelcomePacket? wOwner = null;
        owner.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            DisplayName = "Owner",
            RequestedMode = PlayMode.Independent
        });
        await WaitUntilAsync(() =>
        {
            owner.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) wOwner = w; });
            return wOwner != null;
        }, 4000);
        Assert.Equal(PlayerRole.SuperAdmin, wOwner!.Role);

        WelcomePacket? wFriend = null;
        PlayerListPacket? friendSawList = null;
        using (var friend = new RimSphereClientTransport())
        {
            friend.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                DisplayName = "Friend",
                RequestedMode = PlayMode.PureCoop
            });
            await WaitUntilAsync(() =>
            {
                friend.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) wFriend = w; });
                return wFriend != null;
            }, 4000);
            Assert.Equal(PlayerRole.Player, wFriend!.Role);

            // Promote Friend live via /admin add
            var (okAdd, _) = server.Admin.Execute(PlayerRole.SuperAdmin, wOwner.AssignedPlayerId, $"/admin add {wFriend.AssignedPlayerId}");
            Assert.True(okAdd);
            await WaitUntilAsync(() =>
            {
                friend.DrainEvents(ev => { if (ev.PacketData is PlayerListPacket pl) friendSawList = pl; });
                return friendSawList != null && friendSawList.Players.Any(p => p.PlayerId == wFriend.AssignedPlayerId && p.Role == PlayerRole.SuperAdmin);
            }, 3000);
            Assert.NotNull(friendSawList);
            Assert.Equal(PlayerRole.SuperAdmin, friendSawList!.Players.First(p => p.PlayerId == wFriend.AssignedPlayerId).Role);
        }

        // Reconnect as PureCoop: must STAY SuperAdmin (not overwritten back to Player by deskMode!)
        using (var friendBack = new RimSphereClientTransport())
        {
            WelcomePacket? wBack = null;
            friendBack.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = wFriend.AssignedPlayerId,
                AuthToken = wFriend.IssuedAuthToken,
                DisplayName = "Friend",
                RequestedMode = PlayMode.PureCoop
            });
            await WaitUntilAsync(() =>
            {
                friendBack.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) wBack = w; });
                return wBack != null;
            }, 4000);
            Assert.Equal(PlayerRole.SuperAdmin, wBack!.Role);
        }

        // Revoke via /admin remove -> drops back to Player on reconnect
        var (okRm, _) = server.Admin.Execute(PlayerRole.SuperAdmin, wOwner.AssignedPlayerId, $"/admin remove {wFriend.AssignedPlayerId}");
        Assert.True(okRm);
        using (var friendDemoted = new RimSphereClientTransport())
        {
            WelcomePacket? wDemoted = null;
            friendDemoted.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = wFriend.AssignedPlayerId,
                AuthToken = wFriend.IssuedAuthToken,
                DisplayName = "Friend",
                RequestedMode = PlayMode.PureCoop
            });
            await WaitUntilAsync(() =>
            {
                friendDemoted.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) wDemoted = w; });
                return wDemoted != null;
            }, 4000);
            Assert.Equal(PlayerRole.Player, wDemoted!.Role);
        }
    }

    [Fact]
    public async Task AdminCommand_AndLiveConfig_ExposeAdminIdsAndRoles()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Admin Config Test",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var p1 = new RimSphereClientTransport();
        WelcomePacket? w1 = null;
        p1.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Boss" });
        await WaitUntilAsync(() =>
        {
            p1.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) w1 = w; });
            return w1 != null;
        }, 4000);

        Assert.True(server.Admin.Execute(PlayerRole.SuperAdmin, "test", "/admin add 76561198000000999").Ok);
        var (okGet, json) = server.Admin.Execute(PlayerRole.Admin, "test", "/config get");
        Assert.True(okGet);
        var dto = System.Text.Json.JsonSerializer.Deserialize<ServerLiveConfigDto>(json);
        Assert.NotNull(dto);
        Assert.Contains("76561198000000999", dto!.AdminPlayerIds);
        Assert.Contains(dto.KnownPlayers, k => k.PlayerId == w1!.AssignedPlayerId && k.Role == PlayerRole.SuperAdmin);
        Assert.True(server.Admin.Execute(PlayerRole.SuperAdmin, "test", "/admin remove 76561198000000999").Ok);
        Assert.DoesNotContain("76561198000000999", server.Config.AdminPlayerIds);
    }

    [Fact]
    public void ScribeXmlScrubber_PawnPayload_StripsCrossSaveRefsAndPreservesModData()
    {
        const string rawXml = """
            <RimSphereTransfer>
              <items>
                <li Class="Pawn">
                  <def>Human</def>
                  <id>Human100</id>
                  <faction>Faction_1</faction>
                  <records><vals /></records>
                  <thinker><cached /></thinker>
                  <guest><hostFaction>Faction_1</hostFaction></guest>
                  <ideo><ideo>Ideo_2</ideo></ideo>
                  <connections><connectedThings /></connections>
                  <caller><ticksToNextCall>120</ticksToNextCall></caller>
                  <roping><ropees /></roping>
                  <social><directRelations /></social>
                  <treeSightings><sightings /></treeSightings>
                  <genes>
                    <xenogenes><li>CustomModGene_Alpha</li></xenogenes>
                  </genes>
                  <health>
                    <hediffSet>
                      <hediffs>
                        <li>
                          <def>CustomModHediff_Beta</def>
                          <sourceFaction>Faction_1</sourceFaction>
                        </li>
                      </hediffs>
                    </hediffSet>
                  </health>
                  <abilities>
                    <abilities>
                      <li>
                        <def>CustomModAbility_Gamma</def>
                        <verbTracker>
                          <verbs>
                            <li><currentTarget>Thing_999</currentTarget></li>
                          </verbs>
                        </verbTracker>
                      </li>
                    </abilities>
                  </abilities>
                  <equipment>
                    <innerList><li><def>CustomModWeapon_Delta</def></li></innerList>
                  </equipment>
                  <comps>
                    <li><compClass>CustomMod.CompExample</compClass><linkedIdeo>Ideo_2</linkedIdeo></li>
                  </comps>
                </li>
              </items>
            </RimSphereTransfer>
            """;

        string scrubbed = ScribeXmlScrubber.Scrub(
            rawXml,
            isPawnPayload: true,
            extraScrubNodes: new[] { "social", "treeSightings", "currentTarget" });

        var doc = System.Xml.Linq.XDocument.Parse(scrubbed);
        var pawn = doc.Root!.Element("items")!.Element("li")!;

        foreach (string removed in new[]
                 {
                     "faction", "records", "thinker", "guest", "ideo",
                     "connections", "caller", "roping", "social", "treeSightings"
                 })
        {
            Assert.Null(pawn.Element(removed));
        }

        Assert.Empty(pawn.Descendants("currentTarget"));
        Assert.Equal("null", pawn.Element("health")!.Descendants("sourceFaction").Single().Value);
        Assert.Equal("null", pawn.Element("comps")!.Descendants("linkedIdeo").Single().Value);

        // Modded genes, hediffs, abilities, equipment, and comps must remain intact.
        Assert.Contains("CustomModGene_Alpha", scrubbed);
        Assert.Contains("CustomModHediff_Beta", scrubbed);
        Assert.Contains("CustomModAbility_Gamma", scrubbed);
        Assert.Contains("CustomModWeapon_Delta", scrubbed);
        Assert.Contains("CustomMod.CompExample", scrubbed);
    }

    [Fact]
    public async Task ServerHost_EscrowsOfflineCargoSupport_AndDeliversOnLogin()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Offline Cargo Escrow Test",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        string bPlayerId, bAuthToken;
        using (var bFirst = new RimSphereClientTransport())
        {
            WelcomePacket? wb = null;
            bFirst.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                DisplayName = "Receiver",
                RequestedMode = PlayMode.Independent
            });
            await WaitUntilAsync(() =>
            {
                bFirst.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) wb = w; });
                return wb != null;
            }, 4000);
            Assert.NotNull(wb);
            bPlayerId = wb!.AssignedPlayerId;
            bAuthToken = wb.IssuedAuthToken;
        }

        // Wait until B is fully offline on the server.
        await Task.Delay(150);

        using var a = new RimSphereClientTransport();
        WelcomePacket? wa = null;
        TransferResultPacket? aRes = null;
        a.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            DisplayName = "Sender",
            RequestedMode = PlayMode.Independent
        });
        await WaitUntilAsync(() =>
        {
            a.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) wa = w; });
            return wa != null;
        }, 4000);

        a.Send(new TransferPreparePacket
        {
            ClientNonce = "r54_offline_cargo_1",
            Kind = TransferKind.GiftItems,
            TargetPlayerId = bPlayerId,
            DeclaredMarketValue = 500,
            Summary = "医药 x10",
            PayloadBlob = new byte[] { 11, 22, 33, 44 }
        });
        await WaitUntilAsync(() =>
        {
            a.DrainEvents(ev => { if (ev.PacketData is TransferResultPacket r) aRes = r; });
            return aRes != null;
        }, 3000);

        Assert.NotNull(aRes);
        Assert.Equal(TransferState.Locked, aRes!.State);

        // Now B logs back in and must automatically receive the escrowed cargo delivery.
        using var bBack = new RimSphereClientTransport();
        TransferDeliverPacket? delivered = null;
        bBack.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            PlayerId = bPlayerId,
            AuthToken = bAuthToken,
            DisplayName = "Receiver",
            RequestedMode = PlayMode.Independent
        });
        await WaitUntilAsync(() =>
        {
            bBack.DrainEvents(ev => { if (ev.PacketData is TransferDeliverPacket d) delivered = d; });
            return delivered != null;
        }, 4000);

        Assert.NotNull(delivered);
        Assert.Equal(TransferKind.GiftItems, delivered!.Kind);
        Assert.Equal("医药 x10", delivered.Summary);
        Assert.Equal(new byte[] { 11, 22, 33, 44 }, delivered.PayloadBlob);
    }

    [Fact]
    public async Task GlobalPvpPolicy_SyncsViaWelcomeAndLiveToggle_BlocksPerColonyBypass()
    {
        var peaceWelcome = new WelcomePacket { ServerAllowPvpWar = false };
        var peaceRound = Assert.IsType<WelcomePacket>(RoundTrip(peaceWelcome));
        Assert.False(peaceRound.ServerAllowPvpWar);

        var hostileWelcome = new WelcomePacket { ServerAllowPvpWar = true };
        var hostileRound = Assert.IsType<WelcomePacket>(RoundTrip(hostileWelcome));
        Assert.True(hostileRound.ServerAllowPvpWar);

        var cfg = new ServerConfig
        {
            ServerName = "Global PvP Policy Test",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false,
            AllowPvpWar = false,
            NewColonyProtectionHours = 0,
            WarPrepMinutes = 0,
            AdminPlayerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "admin_pvp_1" }
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var a = new RimSphereClientTransport();
        using var b = new RimSphereClientTransport();
        WelcomePacket? wa = null, wb = null;
        var aNotices = new List<ServerNoticePacket>();
        var bNotices = new List<ServerNoticePacket>();
        var aAdminRes = new List<AdminResponsePacket>();
        TransferResultPacket? warRes = null;
        var warStatuses = new List<WarBattleStatusPacket>();

        void Drain()
        {
            a.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wa = w;
                else if (ev.PacketData is ServerNoticePacket n) aNotices.Add(n);
                else if (ev.PacketData is AdminResponsePacket ar) aAdminRes.Add(ar);
                else if (ev.PacketData is TransferResultPacket r) warRes = r;
                else if (ev.PacketData is WarBattleStatusPacket ws) warStatuses.Add(ws);
            });
            b.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wb = w;
                else if (ev.PacketData is ServerNoticePacket n) bNotices.Add(n);
            });
        }

        a.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", PlayerId = "admin_pvp_1", DisplayName = "AdminAlpha" });
        b.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Beta" });
        await WaitUntilAsync(() => { Drain(); return wa != null && wb != null; }, 4000);

        Assert.False(wa!.ServerAllowPvpWar);
        Assert.False(wb!.ServerAllowPvpWar);

        b.Send(new SettlementRegisterPacket { SettlementKey = "stl_beta", SettlementName = "BetaBase", TileId = 200 });
        await WaitUntilAsync(() => server.Database.GetAllSettlements().Any(s => s.SettlementKey == "stl_beta"), 3000);

        // Per-colony SetHostile / SetPeace MUST be rejected.
        a.Send(new DiplomacyActionPacket { TargetPlayerId = wb.AssignedPlayerId, Action = DiplomacyActionKind.SetHostile });
        await WaitUntilAsync(() => { Drain(); return aNotices.Any(n => n.Code == "DIPLOMACY_ERR"); }, 3000);
        aNotices.Clear();
        a.Send(new DiplomacyActionPacket { TargetPlayerId = wb.AssignedPlayerId, Action = DiplomacyActionKind.SetPeace });
        await WaitUntilAsync(() => { Drain(); return aNotices.Any(n => n.Code == "DIPLOMACY_ERR"); }, 3000);
        aNotices.Clear();

        // Peace mode MUST reject WarAttackRequestPacket.
        a.Send(new WarAttackRequestPacket
        {
            ClientNonce = "atk_blocked_1",
            TargetPlayerId = wb.AssignedPlayerId,
            TargetSettlementKey = "stl_beta",
            PawnUids = new List<string> { $"{wa.AssignedPlayerId}_p_1" },
            Summary = "Squad",
            PayloadBlob = new byte[] { 1 }
        });
        await WaitUntilAsync(() => { Drain(); return warRes != null && aNotices.Any(n => n.Code == "WAR_DENIED"); }, 3000);
        Assert.Equal(TransferState.Rejected, warRes!.State);

        // Regular player cannot run /pvp on.
        var (deniedOk, _) = server.Admin.Execute(PlayerRole.Player, wb.AssignedPlayerId, "/pvp on");
        Assert.False(deniedOk);
        Assert.False(server.Config.AllowPvpWar);

        // Admin toggles /pvp on -> live PVP_POLICY="1" broadcast to all clients.
        aNotices.Clear();
        bNotices.Clear();
        a.Send(new AdminCommandPacket { RequestId = "pvp_on_1", CommandLine = "/pvp on" });
        await WaitUntilAsync(() =>
        {
            Drain();
            return aAdminRes.Any(r => r.RequestId == "pvp_on_1" && r.Ok)
                && aNotices.Any(n => n.Code == "PVP_POLICY" && n.Message == "1")
                && bNotices.Any(n => n.Code == "PVP_POLICY" && n.Message == "1");
        }, 3000);
        Assert.True(server.Config.AllowPvpWar);

        // Direct attack now succeeds WITHOUT any per-colony hostility toggle!
        a.Send(new WarAttackRequestPacket
        {
            ClientNonce = "atk_global_ok",
            TargetPlayerId = wb.AssignedPlayerId,
            TargetSettlementKey = "stl_beta",
            PawnUids = new List<string> { $"{wa.AssignedPlayerId}_p_2" },
            Summary = "RaidSquad",
            PayloadBlob = new byte[] { 2, 3 }
        });
        await WaitUntilAsync(() => { Drain(); return warStatuses.Any(s => s.Phase == WarBattlePhase.Active); }, 4000);

        // ApplyLiveConfigUpdate turning AllowPvpWar back off broadcasts PVP_POLICY="0".
        aNotices.Clear();
        bNotices.Clear();
        var liveDto = server.Config.ToLiveDto();
        liveDto.AllowPvpWar = false;
        var (okCfg, _) = server.ApplyLiveConfigUpdate(liveDto, "TEST");
        Assert.True(okCfg);
        await WaitUntilAsync(() =>
        {
            Drain();
            return aNotices.Any(n => n.Code == "PVP_POLICY" && n.Message == "0")
                && bNotices.Any(n => n.Code == "PVP_POLICY" && n.Message == "0");
        }, 3000);
        Assert.False(server.Config.AllowPvpWar);
    }

    [Fact]
    public async Task RaidHelpAlert_TogglesSettlementHelpRequestedFlag()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Aid Flag Test",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var host = new RimSphereClientTransport();
        using var ally = new RimSphereClientTransport();
        WelcomePacket? wHost = null, wAlly = null;
        SettlementListPacket? lastList = null;
        int alertPopups = 0;

        void Drain()
        {
            host.DrainEvents(ev => { if (ev.PacketData is WelcomePacket w) wHost = w; });
            ally.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wAlly = w;
                else if (ev.PacketData is SettlementListPacket sl) lastList = sl;
                else if (ev.PacketData is RaidHelpAlertPacket) alertPopups++;
            });
        }

        host.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Host" });
        ally.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Ally" });
        await WaitUntilAsync(() => { Drain(); return wHost != null && wAlly != null; }, 4000);

        host.Send(new SettlementRegisterPacket { SettlementKey = "stl_aid", SettlementName = "AidBase", TileId = 300 });
        await WaitUntilAsync(() => { Drain(); return lastList?.Settlements.Any(s => s.SettlementKey == "stl_aid") == true; }, 3000);
        Assert.False(lastList!.Settlements.Single(s => s.SettlementKey == "stl_aid").UnderRaid);

        // Turn help ON -> UnderRaid becomes true AND ally receives popup alert.
        host.Send(new RaidHelpAlertPacket
        {
            AlertId = "aid_1",
            SettlementKey = "stl_aid",
            SettlementName = "AidBase",
            EnemyFactionLabel = "求援",
            AllowDropPodAid = true
        });
        await WaitUntilAsync(() =>
        {
            Drain();
            return alertPopups == 1 && lastList?.Settlements.Any(s => s.SettlementKey == "stl_aid" && s.UnderRaid) == true;
        }, 3000);
        Assert.Equal(1, alertPopups);
        Assert.True(lastList!.Settlements.Single(s => s.SettlementKey == "stl_aid").UnderRaid);

        // Turn help OFF -> UnderRaid becomes false and NO extra popup is fired.
        host.Send(new RaidHelpAlertPacket
        {
            AlertId = "aid_2",
            SettlementKey = "stl_aid",
            SettlementName = "AidBase",
            AllowDropPodAid = false
        });
        await WaitUntilAsync(() =>
        {
            Drain();
            return lastList?.Settlements.Any(s => s.SettlementKey == "stl_aid" && !s.UnderRaid) == true;
        }, 3000);
        Assert.Equal(1, alertPopups);
        Assert.False(lastList!.Settlements.Single(s => s.SettlementKey == "stl_aid").UnderRaid);
    }

    [Fact]
    public void WorldParamsNpcLayout_RoundTripsStaticWorldObjectsAndCustomDefs()
    {
        var wp = new WorldParamsDto
        {
            WorldName = "StaticSitesWorld",
            SeedString = "site-seed",
            PlanetCoverage = 0.3f,
            NpcFactions =
            [
                new() { DefName = "TribeRough", Name = "红部落", ColorFromSpectrum = 0.1f },
                new() { DefName = "HiddenFactionMod", Name = "隐藏派系", ColorFromSpectrum = 0.8f }
            ],
            NpcSettlements =
            [
                new() { FactionIndex = 0, FactionDefName = "TribeRough", TileId = 1234, LayerId = 0, Name = "狄皮古" },
                new() { FactionIndex = 1, FactionDefName = "HiddenFactionMod", TileId = 5678, LayerId = 0, Name = "秘境前哨" }
            ],
            CustomSettlementDefs = new Dictionary<int, string> { [1] = "Mod_CustomSettlement" },
            NpcWorldObjects =
            [
                new() { DefName = "DMS_MechGraveyard", FactionIndex = -1, FactionDefName = "", TileId = 9001, LayerId = 0, Name = "机兵坟场" },
                new() { DefName = "Mod_LogisticsTerminal", FactionIndex = 1, FactionDefName = "HiddenFactionMod", TileId = 9002, LayerId = 0, Name = "物流终端站" }
            ]
        };

        var w = new BinaryPackWriter();
        wp.WriteNpcWorldLayout(w);
        byte[] layoutBytes = w.ToArray();
        var r = new BinaryPackReader(layoutBytes);
        var restored = new WorldParamsDto();
        restored.ReadNpcWorldLayout(ref r);

        Assert.Equal(2, restored.NpcFactions.Count);
        Assert.Equal(2, restored.NpcSettlements.Count);
        Assert.Equal("狄皮古", restored.NpcSettlements[0].Name);
        Assert.Equal("Mod_CustomSettlement", restored.CustomSettlementDefs[1]);
        Assert.Equal(2, restored.NpcWorldObjects.Count);
        Assert.Equal("DMS_MechGraveyard", restored.NpcWorldObjects[0].DefName);
        Assert.Equal(9001, restored.NpcWorldObjects[0].TileId);
        Assert.Equal("物流终端站", restored.NpcWorldObjects[1].Name);
        Assert.Equal(1, restored.NpcWorldObjects[1].FactionIndex);

        // Verify CoopJoinDecisionPacket carries static objects even when settlements list is empty.
        var joinOnlyStatic = new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "stl_static",
            RequesterPlayerId = "p2",
            Approved = true,
            HostWorld = new WorldParamsDto
            {
                SeedString = "only-static",
                NpcWorldObjects = [new() { DefName = "Site", TileId = 777, LayerId = 0, Name = "终端" }]
            }
        };
        var joinDst = Assert.IsType<CoopJoinDecisionPacket>(RoundTrip(joinOnlyStatic));
        Assert.NotNull(joinDst.HostWorld);
        Assert.Single(joinDst.HostWorld!.NpcWorldObjects);
        Assert.Equal(777, joinDst.HostWorld.NpcWorldObjects[0].TileId);
    }

    [Fact]
    public void WorldParamsNpcLayout_BackwardCompatibleWithoutTrailingStaticObjects()
    {
        var w = new BinaryPackWriter();
        var factions = new List<NpcFactionDto> { new() { DefName = "OutlanderCivil", Name = "旧派系", ColorFromSpectrum = 0.5f } };
        var settlements = new List<NpcSettlementDto> { new() { FactionIndex = 0, FactionDefName = "OutlanderCivil", TileId = 42, LayerId = 0, Name = "旧据点" } };
        w.WriteList(factions, static (bw, f) => f.Write(bw));
        w.WriteList(settlements, static (bw, s) => s.Write(bw));

        var r = new BinaryPackReader(w.ToArray());
        var dto = new WorldParamsDto();
        dto.ReadNpcWorldLayout(ref r);
        Assert.Single(dto.NpcFactions);
        Assert.Single(dto.NpcSettlements);
        Assert.Equal("旧据点", dto.NpcSettlements[0].Name);
        Assert.Empty(dto.NpcWorldObjects);
        Assert.Empty(dto.CustomSettlementDefs);
    }

    [Fact]
    public void ScribeXmlScrubber_KeepNodesPreservesRecordsWhileStillScrubbingUnsafeRefs()
    {
        const string rawXml = """
            <RimSphereTransfer>
              <items>
                <li Class="Pawn">
                  <def>Human</def>
                  <id>Human200</id>
                  <faction>Faction_1</faction>
                  <royalty><titles /></royalty>
                  <records><vals><li>12</li><li>34</li></vals></records>
                  <health><hediffSet><hediffs><li><def>BionicEye</def><sourceFaction>Faction_2</sourceFaction></li></hediffs></hediffSet></health>
                </li>
              </items>
            </RimSphereTransfer>
            """;

        string scrubbed = ScribeXmlScrubber.Scrub(rawXml, isPawnPayload: true, keepNodes: ["records"]);
        var doc = System.Xml.Linq.XDocument.Parse(scrubbed);
        var pawn = doc.Root!.Element("items")!.Element("li")!;
        Assert.Null(pawn.Element("faction"));
        Assert.Null(pawn.Element("royalty"));
        Assert.NotNull(pawn.Element("records"));
        Assert.Contains("34", pawn.Element("records")!.ToString());
        Assert.Equal("null", pawn.Element("health")!.Descendants("sourceFaction").Single().Value);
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
