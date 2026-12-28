using Microsoft.Data.Sqlite;
using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    private static SettlementRegisterPacket RegisterSite(string key, int tile, int layer = 0) => new()
    {
        SettlementKey = key,
        SettlementName = "Home-" + key,
        TileId = tile,
        LayerId = layer,
        CoopOpen = true
    };

    private static HelloPacket LandHello(string name) => new()
    {
        DisplayName = name,
        GameVersion = "1.7.5041",
        RequestedMode = PlayMode.Independent,
        SupportsWorldSetup = true
    };

    private static RimSphereServerHost LandServer(bool embedded = false) => new(new ServerConfig
    {
        Port = 0,
        BindAddress = "127.0.0.1",
        DatabasePath = ":memory:",
        EnforceModPolicy = false,
        EnableLanDiscovery = false,
        EnableMotionPreview = false
    }, _ => { }, sessionOnlySettlements: embedded);

    private static async Task<WelcomePacket> SubscribeLand(Peer p)
    {
        var welcome = await p.Wait<WelcomePacket>();
        Assert.True(welcome.SupportsLand);
        p.Send(new LandPacket { Op = LandOp.Query });
        await p.Wait<LandPacket>(x => x.Op == LandOp.Directory);
        return welcome;
    }

    [Fact]
    public void LandBatchIsAtomicAndSwitchingMapsNeverReleasesAHome()
    {
        using var db = new ServerDatabase(":memory:");
        db.UpsertSettlement("a", "Alpha", RegisterSite("one", 47), 0);
        db.UpsertSettlement("a", "Alpha", RegisterSite("one", 48), 0);
        db.UpsertSettlement("b", "Beta", RegisterSite("two", 47, 1), 0);
        Assert.Equal(3, db.GetLandClaims().Count);
        var ex = Assert.Throws<LandConflictException>(() => db.UpsertSettlement("b", "Beta", RegisterSite("two", 51), 0,
            [new(new(0, 50), "Spare"), new(new(0, 47), "Conflict")]));
        Assert.Contains("Alpha", ex.Message);
        Assert.Null(db.GetLand(new(0, 50)));
        Assert.Null(db.GetLand(new(0, 51)));
        Assert.Equal("a", db.GetLand(new(0, 47))!.Player);
        Assert.Equal("b", db.GetLand(new(1, 47))!.Player);
        Assert.Equal(1, db.GetAllSettlements().Single(h => h.OwnerPlayerId == "b").LayerId);
        Assert.Throws<LandConflictException>(() => db.UpsertSettlement("b", "Beta", RegisterSite("ONE", 55), 0));
        Assert.Throws<LandConflictException>(() => db.UpsertSettlement("b", "Beta", RegisterSite("one", 55), 0));
        Assert.Throws<LandConflictException>(() => db.UpsertSettlement("b", "Beta", RegisterSite("two", -1), 0));
        db.ResetAllWorldData("admin");
        Assert.Empty(db.GetLandClaims());
    }

    [Fact]
    public async Task LandExactlyOneWinnerForSimultaneousRegistrations()
    {
        using var db = new ServerDatabase(":memory:");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = Enumerable.Range(0, 16).Select(async i =>
        {
            await start.Task;
            string id = "claim" + i;
            try { return db.UpsertSettlement(id, id, RegisterSite(id, 0), 0).OwnerPlayerId; }
            catch (LandConflictException) { return null; }
        }).ToArray();
        start.SetResult();
        var result = await Task.WhenAll(writes);
        string? winner = Assert.Single(result, x => x != null);
        Assert.Equal(winner, Assert.Single(db.GetAllSettlements()).OwnerPlayerId);
        Assert.Equal(winner, Assert.Single(db.GetLandClaims()).Player);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LandReservationOfflineAndMultiHomeRelease(bool embedded)
    {
        await using var server = LandServer(embedded);
        server.Start();
        using var a = new Peer(server.BoundPort, LandHello("Alpha"));
        var identity = await SubscribeLand(a);
        using var b = new Peer(server.BoundPort, LandHello("Beta"));
        await SubscribeLand(b);
        HomeTile site = new(0, 47);
        a.Send(new LandPacket { Op = LandOp.Reserve, Site = site, Request = 11 });
        Assert.Equal(site, (await a.Wait<LandPacket>(p => p.Op == LandOp.Granted && p.Request == 11)).Site);
        b.Send(new LandPacket { Op = LandOp.Reserve, Site = site, Request = 21 });
        await b.Wait<LandPacket>(p => p.Op == LandOp.Denied && p.Request == 21);
        b.Send(RegisterSite("b", 47));
        await b.Wait<ServerNoticePacket>(p => p.Code == "LAND_CONFLICT");
        Assert.Empty(server.Database.GetAllSettlements());
        var registration = RegisterSite("a", 47);
        registration.WorldSetup = new WorldParamsDto { SeedString = "land-test", DefaultMapSize = 250 };
        a.Send(new LandPacket { Op = LandOp.Register, Registration = registration, Claims = [new(new(0, 48), "Camp")] });
        var directory = await b.Wait<LandPacket>(p => p.Op == LandOp.Directory && p.Claims.Count == 2);
        Assert.All(directory.Claims, c => Assert.Equal(a.Id, c.Player));
        Assert.Equal("land-test", server.Config.WorldParams.SeedString);
        b.Send(new LandPacket { Op = LandOp.Release, Site = site, Text = "a" });
        await b.Wait<ServerNoticePacket>(p => p.Code == "LAND_RELEASE_DENIED");
        a.Send(new LandPacket { Op = LandOp.Release, Site = site, Text = "a" });
        await b.Wait<LandPacket>(p => p.Op == LandOp.Directory && p.Claims.Count == 1 && p.Claims[0].Site.Tile == 48);
        Assert.Equal(48, Assert.Single(server.Database.GetAllSettlements()).TileId);
        b.Send(RegisterSite("b", 47));
        await b.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "b"));
        a.Link.Disconnect();
        await b.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "b") &&
            !p.Settlements.Any(s => s.SettlementKey == "a" && s.CoopOpen));
        using var observer = new Peer(server.BoundPort, LandHello("Observer"));
        await SubscribeLand(observer);
        Assert.Contains(observer.Inbox.OfType<LandPacket>().Single(p => p.Op == LandOp.Directory).Claims,
            c => c.Site.Tile == 48 && c.Player == identity.AssignedPlayerId);
        observer.Send(RegisterSite("other", 48));
        Assert.Contains("Alpha", (await observer.Wait<ServerNoticePacket>(p => p.Code == "LAND_CONFLICT")).Message);

        var admin = new AdminCommandProcessor(server);
        string release = $"/release-tile 0 48 {identity.AssignedPlayerId} confirm";
        Assert.False(admin.Execute(PlayerRole.Player, b.Id, release).Ok);
        Assert.False(admin.Execute(PlayerRole.Admin, b.Id, $"/release-tile 0 48 {b.Id} confirm").Ok);
        Assert.True(admin.Execute(PlayerRole.Admin, b.Id, release).Ok);
        Assert.Null(server.Database.GetLand(new(0, 48)));
        Assert.Equal(b.Id, server.Database.GetLand(site)!.Player);
    }

    [Fact]
    public async Task LandRegistrationCannotBypassStrictSaveApproval()
    {
        await using var server = new RimSphereServerHost(ManagedConfig(), _ => { });
        server.Start();
        using var p = new Peer(server.BoundPort, ManagedHello("Waiting"));
        await SubscribeLand(p);
        p.Send(new LandPacket
        {
            Op = LandOp.Register,
            Registration = RegisterSite("unapproved", 8),
            Claims = [new(new(0, 9), "Other home")]
        });
        await p.Wait<ServerNoticePacket>(n => n.Code == "SAVE_REQUIRED");
        Assert.Empty(server.Database.GetLandClaims());
        Assert.Empty(server.Database.GetAllSettlements());
    }

    [Fact]
    public async Task LandOwnerMayReleaseLastHomeButStaleReleaseCannotRemoveNewOwner()
    {
        await using var server = LandServer();
        server.Start();
        using var a = new Peer(server.BoundPort, LandHello("Alpha"));
        await SubscribeLand(a);
        using var b = new Peer(server.BoundPort, LandHello("Beta"));
        await SubscribeLand(b);
        a.Send(RegisterSite("a", 9));
        await a.Wait<LandPacket>(p => p.Claims.Any(c => c.Player == a.Id));
        var release = new LandPacket { Op = LandOp.Release, Site = new(0, 9), Text = "a" };
        a.Send(release);
        a.Inbox.RemoveAll(p => p is LandPacket { Op: LandOp.Directory });
        await a.Wait<LandPacket>(p => p.Op == LandOp.Directory && p.Claims.Count == 0);
        Assert.Empty(server.Database.GetAllSettlements());
        b.Send(RegisterSite("b", 9));
        await b.Wait<LandPacket>(p => p.Claims.Any(c => c.Player == b.Id));
        a.Send(release);
        await a.Wait<ServerNoticePacket>(n => n.Code == "LAND_RELEASE_DENIED");
        Assert.Equal(b.Id, server.Database.GetLand(new(0, 9))!.Player);
    }

    [Fact]
    public async Task LandCancelAndDisconnectOnlyFreeTemporarySelections()
    {
        await using var server = LandServer();
        server.Start();
        using var a = new Peer(server.BoundPort, LandHello("Alpha"));
        await SubscribeLand(a);
        using var b = new Peer(server.BoundPort, LandHello("Beta"));
        await SubscribeLand(b);
        HomeTile site = new(0, 55);
        a.Send(new LandPacket { Op = LandOp.Reserve, Site = site, Request = 1 });
        await a.Wait<LandPacket>(p => p.Op == LandOp.Granted);
        a.Send(new LandPacket { Op = LandOp.Cancel, Site = site, Request = 1 });
        a.Send(RegisterSite("a", 73));
        await b.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.TileId == 73));
        b.Send(new LandPacket { Op = LandOp.Reserve, Site = site, Request = 2 });
        await b.Wait<LandPacket>(p => p.Op == LandOp.Granted);
        b.Link.Disconnect();
        await a.Wait<PlayerListPacket>(p => p.Players.Count == 1 && p.Players.Any(s => s.ActiveColonyKey == "a"));
        a.Send(RegisterSite("a", 55));
        await a.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.TileId == 55));
        Assert.Equal(2, server.Database.GetLandClaims().Count);
    }

    [Fact]
    public void LandMigratesOldCollisionsWithoutOverwritingOrReclaimingAfterRestart()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sqlite");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                conn.Open();
                using var sql = conn.CreateCommand();
                sql.CommandText = """
                    CREATE TABLE settlements(settlement_key TEXT PRIMARY KEY,owner_player_id TEXT,owner_name TEXT,
                      settlement_name TEXT,tile_id INTEGER,layer_id INTEGER,colonists INTEGER,wealth INTEGER,
                      days_passed INTEGER,coop_open INTEGER,under_raid INTEGER,protection_until_unix INTEGER,last_active_at INTEGER);
                    INSERT INTO settlements VALUES('first','alpha','A','One',3,0,0,0,0,0,0,0,1);
                    INSERT INTO settlements VALUES('second','beta','B','Two',3,0,0,0,0,0,0,0,99);
                    """;
                sql.ExecuteNonQuery();
            }
            using (var db = new ServerDatabase(path))
            {
                Assert.Equal("first", Assert.Single(db.GetAllSettlements()).SettlementKey);
                Assert.Throws<LandConflictException>(() => db.UpsertSettlement("beta", "B", RegisterSite("second", 3), 0));
                db.UpsertSettlement("alpha", "A", RegisterSite("first", 4), 0);
            }
            using (var db = new ServerDatabase(path))
            {
                Assert.Equal("first", db.GetLand(new(0, 3))!.Key);
                Assert.Equal("first", db.GetLand(new(0, 4))!.Key);
                db.UpsertSettlement("beta", "B", RegisterSite("second", 5), 0);
                Assert.Equal(3, db.GetLandClaims().Count);
            }
        }
        finally
        {
            using var pooled = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared }.ToString());
            SqliteConnection.ClearPool(pooled);
            File.Delete(path);
        }
    }
}
