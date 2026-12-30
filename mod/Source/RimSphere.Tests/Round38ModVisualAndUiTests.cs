using RimSphere.Client.UI;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round38ModVisualAndUiTests
{
    [Fact]
    public async Task Environment_MapComponentsAndFlecks_RoundTripAndMerge()
    {
        var f1 = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_mod",
            Sequence = 1,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment
                {
                    Flags2 = ReplicaEnvironmentFlags2.HasMapComponents | ReplicaEnvironmentFlags2.HasFlecks
                }
            }
        };
        f1.ColonyStatus.Environment.MapComponents.Add(new ReplicaModMapComponent("ModA.ShieldComp", "<c><shields><li><radius>5</radius></li></shields></c>"));
        f1.ColonyStatus.Environment.MapComponents.Add(new ReplicaModMapComponent("ModB.CircleComp", "<c><circles /></c>"));
        f1.ColonyStatus.Environment.Flecks.Add(new ReplicaFleckEvent("LightningGlow", 12.5f, 24.25f, 2.5f, 45f, 90f, 3.2f, 0x33AAFFFFu));

        var frame = FrameCodec.Encode(f1);
        using var ms = new MemoryStream(frame.Buffer);
        var read = await FrameCodec.ReadPacketAsync(ms, CancellationToken.None);
        Assert.NotNull(read);
        var decoded = (ReplicaDeltaBatchPacket)read!.Value.Packet;
        var env = decoded.ColonyStatus?.Environment;
        Assert.NotNull(env);
        Assert.Equal(2, env!.MapComponents.Count);
        Assert.Equal("ModA.ShieldComp", env.MapComponents[0].TypeName);
        Assert.Single(env.Flecks);
        Assert.Equal("LightningGlow", env.Flecks[0].DefName);
        Assert.Equal(12.5f, env.Flecks[0].X, 1);
        Assert.Equal(24.25f, env.Flecks[0].Z, 1);
        Assert.Equal(2.5f, env.Flecks[0].Scale, 1);
        Assert.Equal(0x33AAFFFFu, env.Flecks[0].ColorRgba);

        // Merge second frame updating ModA and adding a second fleck; ModB must be preserved.
        var f2 = new ReplicaDeltaBatchPacket
        {
            SettlementKey = "s_mod",
            Sequence = 2,
            HostTimeSpeed = 1,
            ColonyStatus = new ReplicaColonyStatus
            {
                Environment = new ReplicaEnvironment
                {
                    Flags2 = ReplicaEnvironmentFlags2.HasMapComponents | ReplicaEnvironmentFlags2.HasFlecks
                }
            }
        };
        f2.ColonyStatus.Environment.MapComponents.Add(new ReplicaModMapComponent("ModA.ShieldComp", "<c><shields /></c>"));
        f2.ColonyStatus.Environment.Flecks.Add(new ReplicaFleckEvent("ModBurst", 20f, 30f, 1.5f, 0f, 0f, 0f, 0xFFFFFFFFu));

        var merged = ReplicaCatchUp.Merge([f1, f2]);
        var mEnv = merged.ColonyStatus?.Environment;
        Assert.NotNull(mEnv);
        Assert.Equal(2, mEnv!.MapComponents.Count);
        Assert.Equal("<c><shields /></c>", mEnv.MapComponents.Single(m => m.TypeName == "ModA.ShieldComp").XmlPayload);
        Assert.Equal("<c><circles /></c>", mEnv.MapComponents.Single(m => m.TypeName == "ModB.CircleComp").XmlPayload);
        Assert.Equal(2, mEnv.Flecks.Count);
        Assert.Equal("ModBurst", mEnv.Flecks[1].DefName);
    }

    [Fact]
    public void Environment_MapComponents_RewindsCleanlyWhenOverBudget()
    {
        var status = new ReplicaColonyStatus
        {
            Environment = new ReplicaEnvironment { Flags2 = ReplicaEnvironmentFlags2.HasMapComponents }
        };
        status.Environment.MapComponents.Add(new ReplicaModMapComponent("ModA.BigComp", "<c>" + new string('x', 500) + "</c>"));

        using var writer = new BinaryPackWriter(256);
        var writeMethod = typeof(ReplicaColonyStatus).GetMethod("Write",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
            [typeof(BinaryPackWriter), typeof(ReplicaColonyStatus), typeof(int)])!;
        writeMethod.Invoke(null, [writer, status, 80]);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var decoded = ReplicaColonyStatus.Read(ref reader);
        Assert.NotNull(decoded);
        Assert.Null(decoded!.Environment);
        Assert.Equal(0, reader.Remaining);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChatInbox_TryParseWhisperCommand_HandlesAllFormsAndPassesAdminThrough(bool chinese)
    {
        RimSphere.Client.RimText.Chinese = chinese;
        var players = new List<PlayerInfoDto>
        {
            new() { PlayerId = "p_me", DisplayName = "Owner", Online = true },
            new() { PlayerId = "p_alice", DisplayName = "Alice", Online = true },
            new() { PlayerId = "p_bob", DisplayName = "Bob Smith", Online = true },
            new() { PlayerId = "p_off", DisplayName = "Charlie", Online = false },
            new() { PlayerId = "p_a1", DisplayName = "Alex", Online = true },
            new() { PlayerId = "p_a2", DisplayName = "Alexander", Online = true }
        };

        // /w exact match
        Assert.True(ChatInbox.TryParseWhisperCommand("/w Alice hello world", players, "p_me", "", out var id, out var name, out var body, out var err));
        Assert.Equal("p_alice", id);
        Assert.Equal("Alice", name);
        Assert.Equal("hello world", body);
        Assert.Equal("", err);

        // /msg prefix match
        Assert.True(ChatInbox.TryParseWhisperCommand("/msg Ali hi", players, "p_me", "", out id, out name, out body, out err));
        Assert.Equal("p_alice", id);
        Assert.Equal("hi", body);
        Assert.Equal("", err);

        // /tell quoted name with spaces
        Assert.True(ChatInbox.TryParseWhisperCommand("/tell \"Bob Smith\" good game", players, "p_me", "", out id, out name, out body, out err));
        Assert.Equal("p_bob", id);
        Assert.Equal("good game", body);
        Assert.Equal("", err);

        // /r reply to last partner
        Assert.True(ChatInbox.TryParseWhisperCommand("/r got it", players, "p_me", "p_alice", out id, out name, out body, out err));
        Assert.Equal("p_alice", id);
        Assert.Equal("got it", body);
        Assert.Equal("", err);

        // Ambiguous prefix error
        Assert.True(ChatInbox.TryParseWhisperCommand("/w Alyo test", players, "p_me", "", out _, out _, out _, out err));
        Assert.Contains(chinese ? "未找到" : "No player named", err);
        Assert.True(ChatInbox.TryParseWhisperCommand("/w Ale test", players, "p_me", "", out _, out _, out _, out err));
        Assert.Contains(chinese ? "多个在线玩家" : "Several players match", err);

        // Offline player error
        Assert.True(ChatInbox.TryParseWhisperCommand("/whisper Charlie yo", players, "p_me", "", out _, out _, out _, out err));
        Assert.Contains(chinese ? "未找到" : "No player named", err);

        // Non-whisper admin command passes through untouched
        Assert.False(ChatInbox.TryParseWhisperCommand("/help", players, "p_me", "p_alice", out _, out _, out _, out _));
        Assert.False(ChatInbox.TryParseWhisperCommand("/admin kick Bob", players, "p_me", "p_alice", out _, out _, out _, out _));
        Assert.False(ChatInbox.TryParseWhisperCommand("plain global text", players, "p_me", "p_alice", out _, out _, out _, out _));
    }

    [Fact]
    public async Task Server_PrivateChat_DeliveredOnlyToSenderAndTarget()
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

        using var c1 = new RimSphereClientTransport();
        using var c2 = new RimSphereClientTransport();
        using var c3 = new RimSphereClientTransport();
        var inbox1 = new List<IPacket>();
        var inbox2 = new List<IPacket>();
        var inbox3 = new List<IPacket>();

        void DrainAll()
        {
            c1.DrainEvents(e => { if (e.PacketData != null) inbox1.Add(e.PacketData); });
            c2.DrainEvents(e => { if (e.PacketData != null) inbox2.Add(e.PacketData); });
            c3.DrainEvents(e => { if (e.PacketData != null) inbox3.Add(e.PacketData); });
        }

        c1.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "One" });
        c2.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Two" });
        c3.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Three" });

        long until = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < until)
        {
            DrainAll();
            if (inbox1.OfType<WelcomePacket>().Any() &&
                inbox2.OfType<WelcomePacket>().Any() &&
                inbox3.OfType<WelcomePacket>().Any())
                break;
            await Task.Delay(10);
        }

        string u1 = inbox1.OfType<WelcomePacket>().Single().AssignedPlayerId;
        string u2 = inbox2.OfType<WelcomePacket>().Single().AssignedPlayerId;

        c1.Send(new ChatSendPacket { ChatChannel = ChatChannel.Private, TargetPlayerId = u2, Text = "secret message" });

        until = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < until)
        {
            DrainAll();
            if (inbox1.OfType<ChatBroadcastPacket>().Any(m => m.ChatChannel == ChatChannel.Private) &&
                inbox2.OfType<ChatBroadcastPacket>().Any(m => m.ChatChannel == ChatChannel.Private))
                break;
            await Task.Delay(10);
        }

        await Task.Delay(150);
        DrainAll();

        var m1 = inbox1.OfType<ChatBroadcastPacket>().Single(m => m.ChatChannel == ChatChannel.Private);
        var m2 = inbox2.OfType<ChatBroadcastPacket>().Single(m => m.ChatChannel == ChatChannel.Private);
        Assert.Equal("secret message", m1.Text);
        Assert.Equal("secret message", m2.Text);
        Assert.Equal(u1, m2.SenderId);
        Assert.Equal(u2, m2.TargetPlayerId);
        Assert.DoesNotContain(inbox3.OfType<ChatBroadcastPacket>(), m => m.ChatChannel == ChatChannel.Private);
    }
}
