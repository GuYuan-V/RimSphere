using RimSphere.Client;
using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;
using static RimSphere.Protocol.ManagedSavePacket;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    [Fact]
    public async Task StrictReconnectUsesLocalCacheProofWithoutDownloadingAndCanUploadNextVersion()
    {
        await using var server = new RimSphereServerHost(ManagedConfig(), _ => { });
        server.Start();
        var rnd = new byte[220000];
        new Random(52).NextBytes(rnd);
        var first = Archive(10000, extra: "<stuff>" + Convert.ToBase64String(rnd) + "</stuff>");
        using var owner = new Peer(server.BoundPort, ManagedHello("CacheKeeper"));
        var welcome = await owner.Wait<WelcomePacket>();
        await Expect(owner, SaveOp.Empty);
        await Upload(owner, first, 0, SaveOp.Pending);
        var pending = Assert.Single(server.Database.SaveVersions(owner.Id));
        Assert.True(server.ManageSave(owner.Id, pending.Version, "approve", 0, "admin").Ok);

        var info = await Expect(owner, SaveOp.Available);
        Assert.Equal(ChallengeLength, info.Data.Length);
        owner.Send(new ManagedSavePacket
        {
            Op = SaveOp.Loaded,
            Version = info.Version,
            Digest = Hash(first),
            Data = ComputeCacheProof(info.Data, first)
        });
        var ready = await Expect(owner, SaveOp.Ready);
        Assert.Equal(info.Version, ready.Version);

        var second = Archive(12000, extra: "<stuff>v2</stuff>");
        await Upload(owner, second, info.Version, SaveOp.Saved);

        using var reconnect = new Peer(server.BoundPort, ManagedHello("CacheKeeper", welcome));
        await reconnect.Wait<WelcomePacket>();
        var head = await Expect(reconnect, SaveOp.Available);
        Assert.True(head.Version > info.Version);
        Assert.Equal(ChallengeLength, head.Data.Length);
        Assert.NotEqual(info.Data, head.Data);

        reconnect.Send(new ManagedSavePacket
        {
            Op = SaveOp.Loaded,
            Version = head.Version,
            Digest = Hash(second),
            Data = ComputeCacheProof(head.Data, second)
        });
        var ready2 = await Expect(reconnect, SaveOp.Ready);
        Assert.Equal(head.Version, ready2.Version);

        var third = Archive(14000, extra: "<stuff>v3</stuff>");
        await Upload(reconnect, third, head.Version, SaveOp.Saved);
    }

    [Fact]
    public async Task StrictCacheProofRejectsMissingWrongReplayedAndStaleProofs()
    {
        await using var server = new RimSphereServerHost(ManagedConfig(), _ => { });
        server.Start();
        var v1 = Archive(5000);
        var v2 = Archive(6000, extra: "<x>2</x>");
        using var owner = new Peer(server.BoundPort, ManagedHello("ProofGuard"));
        var welcome = await owner.Wait<WelcomePacket>();
        await Expect(owner, SaveOp.Empty);
        await Upload(owner, v1, 0, SaveOp.Pending);
        var p1 = Assert.Single(server.Database.SaveVersions(owner.Id));
        Assert.True(server.ManageSave(owner.Id, p1.Version, "approve", 0, "admin").Ok);
        var avail1 = await Expect(owner, SaveOp.Available);
        byte[] nonce1 = avail1.Data;
        Assert.Equal(ChallengeLength, nonce1.Length);

        // Missing proof without download must be denied.
        owner.Send(new ManagedSavePacket { Op = SaveOp.Loaded, Version = avail1.Version, Digest = Hash(v1) });
        await Expect(owner, SaveOp.Denied);

        // Wrong 32-byte proof must be denied.
        using var pWrong = new Peer(server.BoundPort, ManagedHello("ProofGuard", welcome));
        await pWrong.Wait<WelcomePacket>();
        var aWrong = await Expect(pWrong, SaveOp.Available);
        pWrong.Send(new ManagedSavePacket { Op = SaveOp.Loaded, Version = aWrong.Version, Digest = Hash(v1), Data = new byte[ProofLength] });
        await Expect(pWrong, SaveOp.Denied);

        // Proof computed from a previous connection's nonce must be denied.
        using var pReplay = new Peer(server.BoundPort, ManagedHello("ProofGuard", welcome));
        await pReplay.Wait<WelcomePacket>();
        var aReplay = await Expect(pReplay, SaveOp.Available);
        Assert.NotEqual(nonce1, aReplay.Data);
        pReplay.Send(new ManagedSavePacket
        {
            Op = SaveOp.Loaded,
            Version = aReplay.Version,
            Digest = Hash(v1),
            Data = ComputeCacheProof(nonce1, v1)
        });
        await Expect(pReplay, SaveOp.Denied);

        // Valid download fallback without proof still works and allows uploading v2.
        using var pDl = new Peer(server.BoundPort, ManagedHello("ProofGuard", welcome));
        await pDl.Wait<WelcomePacket>();
        var aDl = await Expect(pDl, SaveOp.Available);
        await Restore(pDl, aDl, v1);
        await Upload(pDl, v2, aDl.Version, SaveOp.Saved);
        var oldVer = aDl.Version;
        pDl.Dispose();
        await Task.Delay(50);

        // Admin restores v1 -> creates a new head version; stale old version proof is denied.
        var headV2 = server.Database.SaveVersions(owner.Id)[0].Version;
        Assert.True(server.ManageSave(owner.Id, headV2, "restore", oldVer, "admin").Ok);
        using var pStale = new Peer(server.BoundPort, ManagedHello("ProofGuard", welcome));
        await pStale.Wait<WelcomePacket>();
        var aStale = await Expect(pStale, SaveOp.Available);
        Assert.True(aStale.Version > headV2);
        pStale.Send(new ManagedSavePacket
        {
            Op = SaveOp.Loaded,
            Version = oldVer,
            Digest = Hash(v1),
            Data = ComputeCacheProof(aStale.Data, v1)
        });
        await Expect(pStale, SaveOp.Denied);
    }

    [Fact]
    public void ManagedSaveCacheWritesAtomicallyMatchesPrimaryAndCrossAddressAndRejectsTampering()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rimsphere-cache-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] payload = Archive(7777, extra: "<payload>ok</payload>");
            string digest = Hash(payload);
            string slotA = ManagedSaveCache.SlotFileName("127.0.0.1:25670/player1");
            string slotB = ManagedSaveCache.SlotFileName("example.net:25670/player1");
            Assert.NotEqual(slotA, slotB);

            ManagedSaveCache.WriteAtomic(tempDir, slotA, payload);
            Assert.True(ManagedSaveCache.TryReadVerified(tempDir, slotA, payload.Length, digest, out var hitA));
            Assert.Equal(payload, hitA);

            // Cross-address hit finds the identical verified archive and populates slotB.
            Assert.True(ManagedSaveCache.TryReadVerified(tempDir, slotB, payload.Length, digest, out var hitB));
            Assert.Equal(payload, hitB);
            Assert.True(File.Exists(Path.Combine(tempDir, slotB)));

            // Wrong expected length misses.
            Assert.False(ManagedSaveCache.TryReadVerified(tempDir, slotA, payload.Length + 1, digest, out _));

            // Tampering slotA alone self-heals from the verified copy in slotB; tampering all copies misses.
            byte[] tampered = payload.ToArray();
            tampered[^1] ^= 0xFF;
            ManagedSaveCache.WriteAtomic(tempDir, slotA, tampered);
            ManagedSaveCache.WriteAtomic(tempDir, slotB, tampered);
            Assert.False(ManagedSaveCache.TryReadVerified(tempDir, slotA, payload.Length, digest, out _));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
