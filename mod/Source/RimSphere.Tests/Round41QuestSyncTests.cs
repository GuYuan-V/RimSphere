using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round41QuestSyncTests
{
    [Fact]
    public async Task Quests_RoundTrip_WithChoicesUnmetJumpAndCarryForward()
    {
        var q1 = new ReplicaQuestEntry
        {
            Id = 101,
            ParentId = -1,
            Name = "Ancient Relic Signal",
            Description = "A signal echoes from a ruined vault.",
            State = 0, // NotYetAccepted
            Flags = ReplicaQuestFlags.CanAccept | ReplicaQuestFlags.Charity | ReplicaQuestFlags.RequiresAccepter,
            ChallengeRating = 3,
            AppearanceTick = 1000,
            AcceptanceExpireTick = 61000,
            UnmetReason = " - Need a noble pawn",
            JumpCellX = 42,
            JumpCellZ = 88,
            JumpWorldTileId = 12345
        };
        var c0 = new ReplicaQuestChoice { Index = 0, RequiresAccepter = true, TotalMarketValue = 1200f };
        c0.RewardLines.Add("500 白银");
        c0.RewardLines.Add("帝国荣誉 +6");
        c0.RewardDefs.Add("Silver");
        var c1 = new ReplicaQuestChoice { Index = 1, RequiresAccepter = false, TotalMarketValue = 900f };
        c1.RewardLines.Add("派系好感 +25");
        q1.Choices.Add(c0);
        q1.Choices.Add(c1);

        var q2 = new ReplicaQuestEntry
        {
            Id = 102,
            Name = "Defend Caravan",
            Description = "Defend incoming traders.",
            State = 1, // Ongoing
            Flags = ReplicaQuestFlags.InitiallyAccepted,
            ChallengeRating = 2,
            AcceptanceTick = 2000,
            AccepterName = "Alice",
            ActiveExpiryInfo = "剩余 2.1 天"
        };

        var q3 = new ReplicaQuestEntry
        {
            Id = 103,
            Name = "Lost Refugee",
            Description = "A traveler passed by.",
            State = 4, // EndedSuccess
            Flags = ReplicaQuestFlags.Dismissed,
            ChallengeRating = 1,
            CleanupTick = 5000
        };

        var batch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_quest",
            Sequence = 1,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus { Quests = new ReplicaQuests() }
        };
        batch.ColonyStatus.Quests.Quests.AddRange([q1, q2, q3]);

        var frame = FrameCodec.Encode(batch);
        using var ms = new MemoryStream(frame.Buffer);
        var read = await FrameCodec.ReadPacketAsync(ms, CancellationToken.None);
        Assert.NotNull(read);
        var decoded = ((ReplicaDeltaBatchPacket)read!.Value.Packet).ColonyStatus?.Quests;
        Assert.NotNull(decoded);
        Assert.Equal(3, decoded!.Quests.Count);

        var r1 = decoded.Quests[0];
        Assert.Equal(101, r1.Id);
        Assert.Equal("Ancient Relic Signal", r1.Name);
        Assert.Equal(3, r1.ChallengeRating);
        Assert.Equal(ReplicaQuestFlags.CanAccept | ReplicaQuestFlags.Charity | ReplicaQuestFlags.RequiresAccepter | ReplicaQuestFlags.HasWorldTile, r1.Flags);
        Assert.Equal(42, r1.JumpCellX);
        Assert.Equal(88, r1.JumpCellZ);
        Assert.Equal(12345, r1.JumpWorldTileId);
        Assert.True((r1.Flags & ReplicaQuestFlags.HasWorldTile) != 0);
        Assert.Equal(2, r1.Choices.Count);
        Assert.True(r1.Choices[0].RequiresAccepter);
        Assert.Equal(1200f, r1.Choices[0].TotalMarketValue, 1);
        Assert.Equal(["500 白银", "帝国荣誉 +6"], r1.Choices[0].RewardLines);
        Assert.Equal(["Silver"], r1.Choices[0].RewardDefs);
        Assert.False(r1.Choices[1].RequiresAccepter);

        Assert.Equal("Alice", decoded.Quests[1].AccepterName);
        Assert.Equal("剩余 2.1 天", decoded.Quests[1].ActiveExpiryInfo);
        Assert.Equal(4, decoded.Quests[2].State);
        Assert.True((decoded.Quests[2].Flags & ReplicaQuestFlags.Dismissed) != 0);

        // ReplicaCatchUp.Merge preserves quests when next batch omits them
        var nextBatch = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_quest",
            Sequence = 2,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus()
        };
        var merged = ReplicaCatchUp.Merge([batch, nextBatch]).ColonyStatus!;
        Assert.NotNull(merged.Quests);
        Assert.Equal(3, merged.Quests!.Quests.Count);
    }

    [Fact]
    public void Quests_BudgetRewindAndBandwidth()
    {
        var emptyStatus = FrameCodec.Encode(new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_q",
            Sequence = 1,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus()
        });
        Assert.True(emptyStatus.Buffer.Length < 128);

        // Budget rewind safety
        var big = new ReplicaColonyStatus { Quests = new ReplicaQuests() };
        for (int i = 0; i < 10; i++)
        {
            var e = new ReplicaQuestEntry
            {
                Id = 200 + i,
                Name = $"Quest Number {i}",
                Description = new string('D', 200),
                State = 0,
                Flags = ReplicaQuestFlags.CanAccept
            };
            var c = new ReplicaQuestChoice { Index = 0, TotalMarketValue = 300f };
            c.RewardLines.Add("100 钢铁");
            c.RewardLines.Add("250 白银");
            e.Choices.Add(c);
            big.Quests.Quests.Add(e);
        }

        using var writer = new BinaryPackWriter(256);
        var writeMethod = typeof(ReplicaColonyStatus).GetMethod("Write",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
            [typeof(BinaryPackWriter), typeof(ReplicaColonyStatus), typeof(int)])!;
        writeMethod.Invoke(null, [writer, big, 96]);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var rewound = ReplicaColonyStatus.Read(ref reader);
        Assert.NotNull(rewound);
        Assert.Null(rewound!.Quests);
        Assert.Equal(0, reader.Remaining);

        // Compressed bandwidth check for 10 quests
        var fullFrame = FrameCodec.Encode(new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_q",
            Sequence = 1,
            HostTimeSpeed = 1,
            ColonyStatus = big
        });
        Assert.True(fullFrame.Buffer.Length < 4096, $"Expected 10 quests < 4096 bytes compressed, got {fullFrame.Buffer.Length} bytes.");
    }

    [Fact]
    public async Task Server_EditQuest_EnforcesBuildAndPlanAndValidatesShape()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false,
            EnableLanDiscovery = false
        }, _ => { });
        server.Start();

        using var host = new RimSphereClientTransport();
        using var guest = new RimSphereClientTransport();
        var hostInbox = new List<IPacket>();
        var guestInbox = new List<IPacket>();

        void Drain()
        {
            host.DrainEvents(e => { if (e.PacketData != null) hostInbox.Add(e.PacketData); });
            guest.DrainEvents(e => { if (e.PacketData != null) guestInbox.Add(e.PacketData); });
        }

        host.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Host", RequestedMode = PlayMode.Independent });
        guest.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Guest", RequestedMode = PlayMode.PureCoop });

        long until = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < until)
        {
            Drain();
            if (hostInbox.OfType<WelcomePacket>().Any() && guestInbox.OfType<WelcomePacket>().Any()) break;
            await Task.Delay(10);
        }

        string guestId = guestInbox.OfType<WelcomePacket>().Single().AssignedPlayerId;
        host.Send(new SettlementRegisterPacket { SettlementKey = "stl_q", SettlementName = "QBase", TileId = 5, CoopOpen = true });
        await Task.Delay(80);
        Drain();

        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "stl_q", RequesterPlayerId = guestId, RequesterName = "Guest" });
        await Task.Delay(80);
        Drain();

        // Approve with View ONLY -> EditQuest must be rejected
        host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "stl_q",
            RequesterPlayerId = guestId,
            Approved = true,
            GrantedPermissions = ColonyPermissionFlags.View
        });
        await Task.Delay(80);
        Drain();

        var viewOnlyCmd = new RemoteCommandPacket
        {
            RequestId = "q_deny",
            SettlementKey = "stl_q",
            Kind = RemoteCommandKind.EditQuest,
            Label = "accept",
            IntValue = 0
        };
        viewOnlyCmd.ClickedThingIds.Add(42);
        guest.Send(viewOnlyCmd);

        until = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < until && !guestInbox.OfType<RemoteReplyPacket>().Any(r => r.RequestId == "q_deny"))
        {
            Drain();
            await Task.Delay(10);
        }
        var denied = guestInbox.OfType<RemoteReplyPacket>().Single(r => r.RequestId == "q_deny");
        Assert.False(denied.Success);

        // Grant BuildAndPlan -> valid EditQuest forwarded to host, malformed rejected
        host.Send(new PermissionUpdatePacket
        {
            SettlementKey = "stl_q",
            TargetPlayerId = guestId,
            Permissions = ColonyPermissionFlags.View | ColonyPermissionFlags.BuildAndPlan
        });
        await Task.Delay(80);
        Drain();

        var badCmd = new RemoteCommandPacket
        {
            RequestId = "q_bad",
            SettlementKey = "stl_q",
            Kind = RemoteCommandKind.EditQuest,
            Label = "hack"
        };
        badCmd.ClickedThingIds.Add(42);
        guest.Send(badCmd);

        var goodCmd = new RemoteCommandPacket
        {
            RequestId = "q_ok",
            SettlementKey = "stl_q",
            Kind = RemoteCommandKind.EditQuest,
            Label = "dismiss",
            IntValue = -1
        };
        goodCmd.ClickedThingIds.Add(42);
        guest.Send(goodCmd);

        until = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < until)
        {
            Drain();
            if (guestInbox.OfType<RemoteReplyPacket>().Any(r => r.RequestId == "q_bad") &&
                hostInbox.OfType<RemoteCommandPacket>().Any(c => c.RequestId == "q_ok"))
                break;
            await Task.Delay(10);
        }

        Assert.False(guestInbox.OfType<RemoteReplyPacket>().Single(r => r.RequestId == "q_bad").Success);
        Assert.Contains(hostInbox.OfType<RemoteCommandPacket>(), c => c.RequestId == "q_ok" && c.Label == "dismiss");
    }

    [Fact]
    public void JournalPages_PlaybackRetainsLaterEntriesAndUpdatesWithoutGrowingWireFrames()
    {
        ReplicaDeltaBatchPacket Page(int start, int value)
        {
            var env = new ReplicaEnvironment { Flags2 = ReplicaEnvironmentFlags2.HasModStateComponents };
            for (int i = 0; i < ReplicaEnvironment.MaxModStateComponents; i++)
                env.ModStateComponents.Add(new($"G:Test.Journal{start+i}", $"<value>{value}</value>"));
            return new() { SettlementKey = "map", ColonyStatus = new() { Environment = env } };
        }
        int limit = ReplicaEnvironment.MaxModStateComponents;
        var pages = new[] { Page(0, 1), Page(limit, 2), Page(0, 3) };
        var local = ReplicaCatchUp.MergeForPlayback(pages).ColonyStatus!.Environment!.ModStateComponents;
        Assert.Equal(2 * limit, local.Count);
        Assert.Equal("<value>3</value>", local.Single(x => x.TypeName == "G:Test.Journal0").XmlPayload);
        Assert.Equal(limit, ReplicaCatchUp.Merge(pages).ColonyStatus!.Environment!.ModStateComponents.Count);
    }

    [Fact]
    public async Task Environment_ModStateComponents_RoundTripMergeAndBudgetRewind()
    {
        var f1 = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_ms",
            Sequence = 1,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment
                {
                    Flags2 = ReplicaEnvironmentFlags2.HasModStateComponents
                }
            }
        };
        f1.ColonyStatus.Environment.ModStateComponents.Add(new ReplicaModMapComponent("G:ModA.QuestBook", "<c><step>1</step></c>"));
        f1.ColonyStatus.Environment.ModStateComponents.Add(new ReplicaModMapComponent("W:ModB.Codex", "<c><found>3</found></c>"));

        var frame = FrameCodec.Encode(f1);
        using var ms = new MemoryStream(frame.Buffer);
        var read = await FrameCodec.ReadPacketAsync(ms, CancellationToken.None);
        Assert.NotNull(read);
        var decoded = ((ReplicaDeltaBatchPacket)read!.Value.Packet).ColonyStatus?.Environment;
        Assert.NotNull(decoded);
        Assert.True((decoded!.Flags2 & ReplicaEnvironmentFlags2.HasModStateComponents) != 0);
        Assert.Equal(2, decoded.ModStateComponents.Count);
        Assert.Equal("G:ModA.QuestBook", decoded.ModStateComponents[0].TypeName);

        // Merge second frame updating ModA; ModB must remain intact.
        var f2 = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_ms",
            Sequence = 2,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment
                {
                    Flags2 = ReplicaEnvironmentFlags2.HasModStateComponents
                }
            }
        };
        f2.ColonyStatus.Environment.ModStateComponents.Add(new ReplicaModMapComponent("G:ModA.QuestBook", "<c><step>2</step></c>"));
        var merged = ReplicaCatchUp.Merge([f1, f2]).ColonyStatus!.Environment!;
        Assert.Equal(2, merged.ModStateComponents.Count);
        Assert.Equal("<c><step>2</step></c>", merged.ModStateComponents.Single(x => x.TypeName == "G:ModA.QuestBook").XmlPayload);
        Assert.Equal("<c><found>3</found></c>", merged.ModStateComponents.Single(x => x.TypeName == "W:ModB.Codex").XmlPayload);

        // Budget rewind safety
        var big = new ReplicaColonyStatus
        {
            Environment = new ReplicaEnvironment { Flags2 = ReplicaEnvironmentFlags2.HasModStateComponents }
        };
        big.Environment.ModStateComponents.Add(new ReplicaModMapComponent("G:ModBig.Journal", "<c>" + new string('x', 500) + "</c>"));
        using var writer = new BinaryPackWriter(256);
        var writeMethod = typeof(ReplicaColonyStatus).GetMethod("Write",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
            [typeof(BinaryPackWriter), typeof(ReplicaColonyStatus), typeof(int)])!;
        writeMethod.Invoke(null, [writer, big, 80]);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var rewound = ReplicaColonyStatus.Read(ref reader);
        Assert.NotNull(rewound);
        Assert.Null(rewound!.Environment);
        Assert.Equal(0, reader.Remaining);
    }
}
