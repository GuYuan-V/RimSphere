using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round44DomainTokenAndResetTests
{
    private static async Task<T> WaitForPacket<T>(RimSphereClientTransport client, int timeoutMs = 4000) where T : class, IPacket
    {
        long until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            T? hit = null;
            client.DrainEvents(e =>
            {
                if (e.PacketData is T p) hit = p;
            });
            if (hit != null) return hit;
            await Task.Delay(10);
        }
        throw new TimeoutException($"Timed out waiting for {typeof(T).Name}");
    }

    [Fact]
    public async Task DomainSwitch_ReusesResolvedIpToken_ForSamePlayerId_AndDoesNotLeakToOtherPlayer()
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

        var accounts = new ServerAccounts();
        const string steamId = "steam_76561198447941730";
        string ipAddr = $"127.0.0.1:{server.BoundPort}";

        // First login via raw IP
        using (var first = new RimSphereClientTransport())
        {
            first.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                DisplayName = "Owner",
                PlayerId = steamId,
                RequestedMode = PlayMode.Independent
            });
            var welcome = await WaitForPacket<WelcomePacket>(first);
            Assert.Equal(steamId, welcome.AssignedPlayerId);
            Assert.Equal(PlayerRole.SuperAdmin, welcome.Role);
            accounts.RememberAccount(ipAddr, welcome.AssignedPlayerId, welcome.IssuedAuthToken);
        }

        // Reconnect via hostname "localhost" with empty AuthToken -> fallback lookup by resolved IP succeeds!
        using (var viaDomain = new RimSphereClientTransport())
        {
            viaDomain.Connect("localhost", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                DisplayName = "Owner",
                PlayerId = steamId,
                AuthToken = "",
                RequestedMode = PlayMode.Independent
            }, requirePublicAddress: false, resolved => accounts.AccountFor(resolved));

            var welcome = await WaitForPacket<WelcomePacket>(viaDomain);
            Assert.Equal(steamId, welcome.AssignedPlayerId);
            Assert.Equal(PlayerRole.SuperAdmin, welcome.Role);
            Assert.Equal(ipAddr, viaDomain.ResolvedEndpoint);
        }

        // Different PlayerId connecting to same resolved IP must NOT inherit Owner's token
        using (var other = new RimSphereClientTransport())
        {
            other.Connect("localhost", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                DisplayName = "Stranger",
                PlayerId = "steam_76561198000000999",
                AuthToken = "",
                RequestedMode = PlayMode.Independent
            }, requirePublicAddress: false, resolved => accounts.AccountFor(resolved));

            var welcome = await WaitForPacket<WelcomePacket>(other);
            Assert.Equal("steam_76561198000000999", welcome.AssignedPlayerId);
            Assert.Equal(PlayerRole.Player, welcome.Role);
        }
    }

    [Fact]
    public void ResetTokenCommand_SupportsSteamPrefixAndBareSteam64_AndPreservesRole()
    {
        using var db = new ServerDatabase(":memory:");
        var admins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var first = db.AuthenticateOrCreatePlayer("steam_76561198447941730", "", "Owner", "s1", 100, admins);
        Assert.True(first.Ok);
        Assert.Equal(PlayerRole.SuperAdmin, first.Role);

        // Wrong/empty token fails with clear localized message
        var bad = db.AuthenticateOrCreatePlayer("steam_76561198447941730", "", "Owner", "s1", 100, admins);
        Assert.False(bad.Ok);
        Assert.Equal(RejectReason.AuthFailed, bad.RejectReason);
        Assert.Contains("/reset-token", bad.Detail);

        // Reset using bare 17-digit Steam64 ID
        Assert.True(db.ResetPlayerAuthToken("76561198447941730"));

        // Re-login with empty token issues fresh token and preserves SuperAdmin
        var reissued = db.AuthenticateOrCreatePlayer("steam_76561198447941730", "", "Owner", "s1", 100, admins);
        Assert.True(reissued.Ok);
        Assert.Equal(PlayerRole.SuperAdmin, reissued.Role);
        Assert.False(string.IsNullOrEmpty(reissued.IssuedToken));
        Assert.NotEqual(first.IssuedToken, reissued.IssuedToken);

        // Old token is now rejected, new token succeeds
        Assert.False(db.AuthenticateOrCreatePlayer("steam_76561198447941730", first.IssuedToken, "Owner", "s1", 100, admins).Ok);
        Assert.True(db.AuthenticateOrCreatePlayer("steam_76561198447941730", reissued.IssuedToken, "Owner", "s1", 100, admins).Ok);
    }

    [Theory]
    [InlineData("steam_76561198447941730", "steam_76561198447941730")]
    [InlineData("steam_76561198447941730", "76561198447941730")]
    [InlineData("76561198447941730", "steam_76561198447941730")]
    [InlineData("steam:76561198447941730", "steam_76561198447941730")]
    [InlineData("steam_76561198447941730", "steam:76561198447941730")]
    public void ModPolicy_MatchesSteamUnderscoreColonAndBareIds(string ruleEntry, string playerId)
    {
        Assert.True(ModPolicyConfig.MatchesPlayerEntry([ruleEntry], playerId));
    }
}
