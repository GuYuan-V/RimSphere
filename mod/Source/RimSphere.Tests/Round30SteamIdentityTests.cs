using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round30SteamIdentityTests
{
    [Fact]
    public void DefaultPlayerNamePrefersSteamMigratesSystemNameAndNeverFallsBackToOsUser()
    {
        // Empty name prefers Steam, falls back to Colonist (never OS username).
        Assert.Equal("StarPlayer", PlayerIdentityRules.ResolveDefaultPlayerName("", false, "StarPlayer", "Star"));
        Assert.Equal("Colonist", PlayerIdentityRules.ResolveDefaultPlayerName("", false, "", "Star"));

        // Legacy OS username (not locked) auto-migrates to Steam name or Colonist.
        Assert.Equal("StarPlayer", PlayerIdentityRules.ResolveDefaultPlayerName("Star", false, "StarPlayer", "Star"));
        Assert.Equal("Colonist", PlayerIdentityRules.ResolveDefaultPlayerName("Star", false, "", "Star"));

        // Explicit custom name (locked) is preserved even if it happens to match OS username.
        Assert.Equal("Star", PlayerIdentityRules.ResolveDefaultPlayerName("Star", true, "StarPlayer", "Star"));
        Assert.Equal("MyNick", PlayerIdentityRules.ResolveDefaultPlayerName("MyNick", true, "StarPlayer", "Star"));

        // CoopLab profiles never pull Steam name.
        Assert.Equal("Owner", PlayerIdentityRules.ResolveDefaultPlayerName("Owner", false, "StarPlayer", "Star", allowSteam: false));
        Assert.Equal("Friend", PlayerIdentityRules.ResolveDefaultPlayerName("Friend", false, "StarPlayer", "Star", allowSteam: false));

        // Sanitizes unsafe characters and caps at 32 chars.
        string sanitized = PlayerIdentityRules.ResolveDefaultPlayerName("", false, "<Tag>abcdefghijklmnopqrstuvwxyz1234567890", "Star");
        Assert.DoesNotContain("<", sanitized);
        Assert.DoesNotContain(">", sanitized);
        Assert.Equal(32, sanitized.Length);
    }

    [Fact]
    public void EffectivePlayerIdUsesSteamIdForNewServerPreservesExistingAndSkipsCoopLab()
    {
        const ulong steamId = 76561198012345678UL;
        Assert.Equal("steam_76561198012345678", PlayerIdentityRules.ResolveEffectivePlayerId("", steamId, allowSteam: true));
        Assert.Equal("p_legacy123456", PlayerIdentityRules.ResolveEffectivePlayerId("p_legacy123456", steamId, allowSteam: true));
        Assert.Equal("", PlayerIdentityRules.ResolveEffectivePlayerId("", steamId, allowSteam: false));
        Assert.Equal("", PlayerIdentityRules.ResolveEffectivePlayerId("", 0UL, allowSteam: true));
    }

    [Fact]
    public async Task ServerAuthenticatesSteamPlayerIdMatchesRawOrPrefixedAdminAndRejectsInvalidId()
    {
        const string steamId = "76561198012345678";
        const string playerId = "steam_76561198012345678";
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnableLanDiscovery = false,
            EnableMotionPreview = false,
            EnforceModPolicy = false,
            AdminPlayerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamId }
        }, _ => { }, sessionOnlySettlements: true);
        server.Start();

        static async Task<T> WaitFor<T>(RimSphereClientTransport link) where T : class, IPacket
        {
            long end = Environment.TickCount64 + 5000;
            T? found = null;
            do
            {
                link.DrainEvents(ev => { if (found == null && ev.PacketData is T p) found = p; });
                if (found != null) return found;
                await Task.Delay(10);
            } while (Environment.TickCount64 < end);
            throw new TimeoutException($"No {typeof(T).Name} received");
        }

        // First login with steam_<id> gets matched to raw SteamID64 in AdminPlayerIds.
        string issuedToken;
        using (var first = new RimSphereClientTransport())
        {
            first.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = playerId,
                DisplayName = "StarPlayer"
            });
            var welcome = await WaitFor<WelcomePacket>(first);
            Assert.Equal(playerId, welcome.AssignedPlayerId);
            Assert.Equal(PlayerRole.SuperAdmin, welcome.Role);
            Assert.False(string.IsNullOrEmpty(welcome.IssuedAuthToken));
            issuedToken = welcome.IssuedAuthToken;
        }

        // Spoofed login without matching token is rejected.
        using (var spoof = new RimSphereClientTransport())
        {
            spoof.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = playerId,
                AuthToken = "wrong-token",
                DisplayName = "Imposter"
            });
            var reject = await WaitFor<RejectPacket>(spoof);
            Assert.Equal(RejectReason.AuthFailed, reject.Reason);
        }

        // Reconnect with issued token succeeds.
        using (var back = new RimSphereClientTransport())
        {
            back.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = playerId,
                AuthToken = issuedToken,
                DisplayName = "StarPlayer"
            });
            var welcome = await WaitFor<WelcomePacket>(back);
            Assert.Equal(playerId, welcome.AssignedPlayerId);
            Assert.Equal(PlayerRole.SuperAdmin, welcome.Role);
        }

        // Invalid PlayerId with whitespace/control characters is rejected.
        using (var bad = new RimSphereClientTransport())
        {
            bad.Connect("127.0.0.1", server.BoundPort, new HelloPacket
            {
                GameVersion = "1.7.5041",
                PlayerId = "bad id\nwith space",
                DisplayName = "Bad"
            });
            var reject = await WaitFor<RejectPacket>(bad);
            Assert.Equal(RejectReason.InvalidName, reject.Reason);
        }
    }
}
