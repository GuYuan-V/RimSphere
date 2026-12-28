using System.IO.Compression;
using System.Text;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;
using static RimSphere.Protocol.ManagedSavePacket;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    private static byte[] Archive(long tick, string id = "mapA", string extra = "")
    {
        string xml = $"<savegame><game><tickManager><ticksGame>{tick}</ticksGame></tickManager>" +
            $"<components><li><rimsphere_saveGuid>{id}</rimsphere_saveGuid></li></components>{extra}</game></savegame>";
        using var stream = new MemoryStream();
        using (var zip = new GZipStream(stream, CompressionLevel.Fastest, true)) zip.Write(Encoding.UTF8.GetBytes(xml));
        return stream.ToArray();
    }

    private static ServerConfig ManagedConfig() => new()
    {
        BindAddress = "127.0.0.1",
        Port = 0,
        EnableMotionPreview = false,
        EnableLanDiscovery = false,
        DatabasePath = ":memory:",
        StrictSaves = true,
        EnforceModPolicy = false
    };

    private static HelloPacket ManagedHello(string name, WelcomePacket? previous = null) => new()
    {
        GameVersion = "1.7.5041",
        DisplayName = name,
        RequestedMode = PlayMode.Independent,
        SupportsRoomInfo = true,
        SupportsManagedSaves = true,
        SaveGuid = "local",
        SaveTicksGame = 80000,
        PlayerId = previous?.AssignedPlayerId ?? "",
        AuthToken = previous?.IssuedAuthToken ?? ""
    };

    private static async Task<ManagedSavePacket> Expect(Peer peer, SaveOp op)
    {
        var reply = await peer.Wait<ManagedSavePacket>();
        peer.Inbox.Remove(reply);
        Assert.Equal(op, reply.Op);
        return reply;
    }

    private static async Task Upload(Peer owner, byte[] payload, long version, SaveOp expected)
    {
        owner.Send(new ManagedSavePacket { Op = SaveOp.Reserve, Version = version });
        await Expect(owner, SaveOp.Granted);
        owner.Send(new ManagedSavePacket { Op = SaveOp.Upload, Version = version, Total = payload.Length, Digest = Hash(payload) });
        for (int offset = 0; offset < payload.Length; offset += ChunkSize)
        {
            var ask = await Expect(owner, SaveOp.Next);
            Assert.Equal(offset, ask.Offset);
            owner.Send(new ManagedSavePacket
            {
                Op = SaveOp.Chunk,
                Version = version,
                Offset = offset,
                Data = payload[offset..Math.Min(offset + ChunkSize, payload.Length)]
            });
        }
        await Expect(owner, expected);
    }

    private static async Task Restore(Peer owner, ManagedSavePacket info, byte[] original)
    {
        using var bytes = new MemoryStream();
        while (bytes.Length < info.Total)
        {
            owner.Send(new ManagedSavePacket { Op = SaveOp.Download, Version = info.Version, Offset = (int)bytes.Length });
            var piece = await Expect(owner, SaveOp.Chunk);
            Assert.Equal(bytes.Length, piece.Offset);
            bytes.Write(piece.Data);
        }
        Assert.Equal(original, bytes.ToArray());
        owner.Send(new ManagedSavePacket { Op = SaveOp.Loaded, Version = info.Version, Digest = Hash(original) });
        await Expect(owner, SaveOp.Ready);
    }

    [Fact]
    public async Task StrictReconnectRestoresApprovedBytesBeforeRegistrationAndDoesNotImportOfflineBranch()
    {
        await using var server = new RimSphereServerHost(ManagedConfig(), _ => { });
        server.Start();
        var rnd = new byte[280000];
        new Random(51).NextBytes(rnd);
        var first = Archive(12345, extra: "<stuff>" + Convert.ToBase64String(rnd) + "</stuff>");
        Assert.True(first.Length > ChunkSize);
        using var owner = new Peer(server.BoundPort, ManagedHello("Keeper"));
        var welcome = await owner.Wait<WelcomePacket>();
        Assert.True(welcome.ManagedSaves);
        Assert.False(server.SetStrictSaves(false, "test").Ok);
        await Expect(owner, SaveOp.Empty);
        owner.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "local" });
        await owner.Wait<ServerNoticePacket>(p => p.Code == "SAVE_REQUIRED");
        Assert.Empty(server.Database.GetAllSettlements());
        await Upload(owner, first, 0, SaveOp.Pending);
        var pending = Assert.Single(server.Database.SaveVersions(owner.Id));
        Assert.False(pending.Approved);
        Assert.Null(server.Database.ReadSave(owner.Id, pending.Version));
        Assert.True(server.ManageSave(owner.Id, pending.Version, "approve", 0, "admin").Ok);
        var info = await Expect(owner, SaveOp.Available);
        await Restore(owner, info, first);
        owner.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "confirmed" });
        await owner.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Home));
        var backup = Archive(23456);
        await Upload(owner, backup, info.Version, SaveOp.Saved);
        using var again = new Peer(server.BoundPort, ManagedHello("Keeper", welcome));
        Assert.Equal(owner.Id, (await again.Wait<WelcomePacket>()).AssignedPlayerId);
        var head = await Expect(again, SaveOp.Available);
        Assert.True(head.Version > info.Version);
        again.Send(new TransferPreparePacket { ClientNonce = "test" });
        Assert.Equal(TransferState.Rejected, (await again.Wait<TransferResultPacket>()).State);
        again.Send(new ExchangePostPacket { ClientNonce = "test" });
        Assert.False((await again.Wait<ExchangeActionResultPacket>()).Success);
        await Restore(again, head, backup);
        var history = server.Database.SaveVersions(owner.Id);
        Assert.Equal(2, history.Count);
        Assert.Equal(23456, history[0].Tick);
        Assert.False(server.ManageSave(owner.Id, head.Version, "restore", info.Version, "admin").Ok);
        await Upload(again, Archive(24000, "different"), head.Version, SaveOp.Review);
        Assert.True(server.Database.SaveVersions(owner.Id)[0].Held);
        Assert.Equal(backup, server.Database.ReadSave(owner.Id, head.Version));
    }

    [Fact]
    public async Task StrictRejectsLegacyIndependentButPureCoopStillWorksAndCannotRegister()
    {
        await using var server = new RimSphereServerHost(ManagedConfig(), _ => { });
        server.Start();
        var old = ManagedHello("Legacy");
        old.SupportsManagedSaves = false;
        using var legacy = new Peer(server.BoundPort, old);
        Assert.Equal(RejectReason.ProtocolMismatch, (await legacy.Wait<RejectPacket>()).Reason);
        using var viewer = new Peer(server.BoundPort, "Viewer");
        Assert.False((await viewer.Wait<WelcomePacket>()).ManagedSaves);
        viewer.Send(new SettlementRegisterPacket { SettlementKey = Home });
        await viewer.Wait<ServerNoticePacket>(p => p.Code == "SAVE_REQUIRED");
        Assert.Empty(server.Database.GetAllSettlements());
    }

    [Fact]
    public async Task StrictSavesQueueUploadsAndDropAnInterruptedTransfer()
    {
        await using var server = new RimSphereServerHost(ManagedConfig(), _ => { });
        server.Start();
        using var a = new Peer(server.BoundPort, ManagedHello("One"));
        using var b = new Peer(server.BoundPort, ManagedHello("Two"));
        await Expect(a, SaveOp.Empty);
        await Expect(b, SaveOp.Empty);
        a.Send(new ManagedSavePacket { Op = SaveOp.Reserve });
        await Expect(a, SaveOp.Granted);
        b.Send(new ManagedSavePacket { Op = SaveOp.Reserve });
        await Expect(b, SaveOp.Queued);
        a.Send(new ManagedSavePacket { Op = SaveOp.Upload, Total = 100, Digest = Hash([2]) });
        await Expect(a, SaveOp.Next);
        a.Send(new ManagedSavePacket { Op = SaveOp.Chunk, Offset = 1, Data = [1] });
        await Expect(a, SaveOp.Denied);
        await Upload(b, Archive(300), 0, SaveOp.Pending);
        var only = Assert.Single(server.Database.SaveVersions());
        Assert.Equal(b.Id, only.PlayerId);
        Assert.True(server.ManageSave(b.Id, only.Version, "reject", 0, "admin").Ok);
        await Expect(b, SaveOp.Empty);
        Assert.Empty(server.Database.SaveVersions());
    }

    [Fact]
    public async Task TenConnectionsShareOneSlotInArrivalOrder()
    {
        await using var server = new RimSphereServerHost(ManagedConfig(), _ => { });
        server.Start();
        var peers = Enumerable.Range(0, 10).Select(i => new Peer(server.BoundPort, ManagedHello("Owner" + i))).ToArray();
        try
        {
            await Task.WhenAll(peers.Select(p => Expect(p, SaveOp.Empty)));
            foreach (var p in peers) p.Send(new ManagedSavePacket { Op = SaveOp.Reserve });
            var replies = await Task.WhenAll(peers.Select(p => p.Wait<ManagedSavePacket>()));
            Assert.Single(replies, r => r.Op == SaveOp.Granted);
            Assert.Equal(9, replies.Count(r => r.Op == SaveOp.Queued));
            var order = replies.Select((response, i) => (response, peer: peers[i])).OrderBy(x => x.response.Offset).ToList();
            Assert.Equal(Enumerable.Range(0, 10), order.Select(x => x.response.Offset));
            for (int i = 0; i < order.Count; i++)
            {
                var (reply, peer) = order[i];
                peer.Inbox.Remove(reply);
                if (i != 0)
                {
                    peer.Send(new ManagedSavePacket { Op = SaveOp.Reserve });
                    await Expect(peer, SaveOp.Granted);
                }
                var body = Archive(3000 + i);
                peer.Send(new ManagedSavePacket { Op = SaveOp.Upload, Total = body.Length, Digest = Hash(body) });
                await Expect(peer, SaveOp.Next);
                peer.Send(new ManagedSavePacket { Op = SaveOp.Chunk, Data = body });
                await Expect(peer, SaveOp.Pending);
            }
            Assert.Equal(10, server.Database.SaveVersions().Select(s => s.PlayerId).Distinct().Count());
        }
        finally { foreach (var p in peers) p.Dispose(); }
    }

    [Fact]
    public async Task ThreeParallelLargeSavesStaySeparateAndFourthWaits()
    {
        var config = ManagedConfig();
        config.SaveUploadSlots = 3;
        await using var server = new RimSphereServerHost(config, _ => { });
        server.Start();
        var peers = Enumerable.Range(0, 4).Select(i => new Peer(server.BoundPort, ManagedHello("Uploader" + i))).ToArray();
        try
        {
            await Task.WhenAll(peers.Select(p => Expect(p, SaveOp.Empty)));
            var random = new Random(635);
            var raw = new byte[5 * 1024 * 1024];
            var bodies = new List<byte[]>();
            for (int i = 0; i < 3; ++i)
            {
                random.NextBytes(raw);
                var data = Archive(1000 + i, "world" + i, "<items>" + Convert.ToBase64String(raw) + "</items>");
                Assert.True(data.Length > 5 * 1024 * 1024);
                bodies.Add(data);
                peers[i].Send(new ManagedSavePacket { Op = SaveOp.Reserve });
                await Expect(peers[i], SaveOp.Granted);
                peers[i].Send(new ManagedSavePacket { Op = SaveOp.Upload, Total = data.Length, Digest = Hash(data) });
                await Expect(peers[i], SaveOp.Next);
            }
            peers[3].Send(new ManagedSavePacket { Op = SaveOp.Reserve });
            await Expect(peers[3], SaveOp.Queued);
            Assert.Equal((3, 1), server.SaveCounts);
            await Task.WhenAll(bodies.Select(async (data, i) =>
            {
                for (int start = 0; start < data.Length; start += ChunkSize)
                {
                    int end = Math.Min(start + ChunkSize, data.Length);
                    peers[i].Send(new ManagedSavePacket { Op = SaveOp.Chunk, Offset = start, Data = data[start..end] });
                    if (end < data.Length) Assert.Equal(end, (await Expect(peers[i], SaveOp.Next)).Offset);
                }
                var result = await Expect(peers[i], SaveOp.Pending);
                Assert.True(server.ManageSave(peers[i].Id, result.Version, "approve", 0, "admin").Ok);
                var stored = server.Database.ReadSave(peers[i].Id, result.Version);
                Assert.True(data.AsSpan().SequenceEqual(stored));
            }));
            Assert.Equal((0, 1), server.SaveCounts);
            await Upload(peers[3], Archive(1200), 0, SaveOp.Pending);
            Assert.Equal((0, 0), server.SaveCounts);
        }
        finally { foreach (var p in peers) p.Dispose(); }
    }

    [Fact]
    public async Task RaisingAndLoweringSlotCountDoesNotInterruptExistingOwners()
    {
        await using var server = new RimSphereServerHost(ManagedConfig(), _ => { });
        server.Start();
        using var a = new Peer(server.BoundPort, ManagedHello("One"));
        using var b = new Peer(server.BoundPort, ManagedHello("Two"));
        using var c = new Peer(server.BoundPort, ManagedHello("Three"));
        foreach (var p in new[] { a, b, c }) await Expect(p, SaveOp.Empty);
        var request = new ManagedSavePacket { Op = SaveOp.Reserve };
        Assert.False(server.SetUploadSlots(0, "test").Ok);
        Assert.False(server.SetUploadSlots(257, "test").Ok);
        a.Send(request);
        await Expect(a, SaveOp.Granted);
        b.Send(request);
        await Expect(b, SaveOp.Queued);
        Assert.True(server.SetUploadSlots(2, "test").Ok);
        b.Send(request);
        await Expect(b, SaveOp.Granted);
        c.Send(request);
        await Expect(c, SaveOp.Queued);
        Assert.Equal((2, 1), server.SaveCounts);
        Assert.True(server.SetUploadSlots(1, "test").Ok);
        Assert.Equal((2, 1), server.SaveCounts);
        foreach (var owner in new[] { a, b })
        {
            byte[] data = Archive(1300);
            owner.Send(new ManagedSavePacket { Op = SaveOp.Upload, Total = data.Length, Digest = Hash(data) });
            await Expect(owner, SaveOp.Next);
            owner.Send(new ManagedSavePacket { Op = SaveOp.Chunk, Data = data });
            await Expect(owner, SaveOp.Pending);
            c.Send(request);
            await Expect(c, owner == a ? SaveOp.Queued : SaveOp.Granted);
        }
        Assert.Equal((1, 0), server.SaveCounts);
    }

    [Fact]
    public void AutoBackupsArePacedInBatchesAndManualRequestsShareSlots()
    {
        long clock = 0;
        var q = new SaveQueue(() => clock);
        var p = Enumerable.Range(0, 6).Select(_ => new ClientSession
        {
            Connection = null!,
            RateLimiter = new TokenBucketRateLimiter(1, 1)
        }).ToArray();
        Assert.Equal(0, q.Request(p[0], true, 6, 2));
        Assert.Equal(0, q.Request(p[1], true, 6, 2));
        Assert.True(q.Request(p[2], true, 6, 2) > 0);
        Assert.True(q.Request(p[3], false, 6, 2) > 0);
        q.Release(p[0]);
        Assert.True(q.Request(p[2], true, 6, 2) > 0);
        Assert.Equal(0, q.Request(p[3], false, 6, 2));
        q.Release(p[1]);
        q.Release(p[3]);
        for (clock = 10000; clock < 100000; clock += 10000)
            Assert.True(q.Request(p[2], true, 6, 2) > 0);
        Assert.Equal(0, q.Request(p[2], true, 6, 2));
        Assert.Equal(0, q.Request(p[4], true, 6, 2));
        Assert.Equal((2, 0), q.Counts);
    }

    [Fact]
    public void TenOwnersHaveDistinctAutomaticSlotsAndTimeoutDoesNotBlockQueue()
    {
        long clock = 0;
        var q = new SaveQueue(() => clock);
        var players = Enumerable.Range(0, 10).Select(_ => new ClientSession
        {
            Connection = null!,
            RateLimiter = new TokenBucketRateLimiter(1, 1)
        }).ToArray();
        for (int round = 0; round < 10; round++)
        {
            for (int i = round; i < 10; i++)
                Assert.Equal(i == round, q.Request(players[i], true, 10) == 0);
            Assert.True(q.Renew(players[round]));
            q.Release(players[round]);
            clock += 15000;
            for (int i = round + 1; i < 10; i++) Assert.True(q.Request(players[i], true, 10) > 0);
            clock += 15000;
        }
        Assert.Equal(0, q.Request(players[0], false, 10));
        Assert.True(q.Request(players[1], false, 10) > 0);
        clock += 61000;
        Assert.Equal(0, q.Request(players[1], false, 10));
        Assert.False(q.Renew(players[0]));
    }

    [Fact]
    public void HistoryIsBoundedRollbackCreatesNewHeadAndQuotaFailureIsAtomic()
    {
        using var db = new ServerDatabase(":memory:");
        Assert.Equal(0, db.SaveQuota);
        string owner = db.AuthenticateOrCreatePlayer("", "", "Owner", "", 0, new HashSet<string>()).PlayerId;
        long version = 0;
        for (int i = 0; i < 7; i++)
        {
            var bytes = Archive(1000 + i);
            db.WriteSave(owner, version, "mapA", 1000 + i, Hash(bytes), bytes);
            version = db.SaveVersions(owner)[0].Version;
            if (i == 0) Assert.True(db.ReviewSave(owner, version, "approve", 0, "admin"));
        }
        var list = db.SaveVersions(owner);
        Assert.Equal(5, list.Count);
        Assert.Null(db.ReadSave("other", version));
        db.SaveQuota = db.SaveUsage();
        Assert.Throws<SaveSpaceException>(() => db.WriteSave(owner, version, "mapA", 1008, "", new byte[10000]));
        Assert.Equal(list, db.SaveVersions(owner));
        db.SaveQuota = 0;
        Assert.False(db.ReviewSave(owner, list[1].Version, "restore", list[2].Version, "admin"));
        Assert.True(db.ReviewSave(owner, version, "restore", list[2].Version, "admin"));
        var restored = db.SaveVersions(owner)[0];
        Assert.Equal(list[2].Digest, restored.Digest);
        Assert.True(restored.Version > version);
        Assert.Throws<InvalidDataException>(() => db.WriteSave(owner, version, "mapA", 1100, "", [0]));
        Assert.True(db.ReviewSave(owner, restored.Version, "hold", 0, "admin"));
        Assert.True(db.ReviewSave(owner, restored.Version, "approve", 0, "admin"));
        db.ResetAllWorldData("admin");
        Assert.Empty(db.SaveVersions());
    }

    [Fact]
    public void PortableConfigPreservesSlotSettingsAndLegacyDefaults()
    {
        Assert.True(ServerConfigExport.TryDeserialize("{}", out var old, out _));
        Assert.Equal(1, old!.SaveUploadSlots);
        Assert.Equal(0, old.SaveQuotaMiB);
        Assert.False(old.StrictSaves);
        old.SaveUploadSlots = 3;
        old.SaveQuotaMiB = 2048;
        old.StrictSaves = true;
        var exported = ServerConfigExport.Serialize(old, false);
        Assert.True(ServerConfigExport.TryDeserialize(exported, out var copy, out _));
        Assert.Equal(3, copy!.SaveUploadSlots);
        Assert.Equal(2048, copy.SaveQuotaMiB);
        Assert.True(copy.StrictSaves);
    }

    [Fact]
    public void SaveParserChecksRootTickAndModComponentBeforePersistence()
    {
        using var raw = new MemoryStream();
        var meta = Inspect(Archive(125, "colony"), raw);
        Assert.Equal("colony", meta.Guid);
        Assert.Equal(125, meta.Tick);
        Assert.Throws<InvalidDataException>(() => Inspect(Archive(125, "")));
        Assert.Throws<InvalidDataException>(() => Inspect(Archive(-1)));
        Assert.Throws<InvalidDataException>(() => Inspect(new byte[10]));
        Assert.Throws<InvalidDataException>(() => Inspect(Archive(100, extra: "<tickManager><ticksGame>22</ticksGame></tickManager>")));
    }
}
