using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class ServerAccountsTests
{
    [Fact]
    public void OldSettingsAreImportedOnlyForThePreviousAddress()
    {
        var accounts = new ServerAccounts();
        accounts.Load(null, "Old.Example:25670", "first", "a");
        Assert.Equal(("first", "a"), accounts.AccountFor("old.example"));
        Assert.Equal(("", ""), accounts.AccountFor("new.example"));
        Assert.Equal(("", ""), accounts.AccountFor("old.example:25671"));
        Assert.Equal(("", ""), accounts.AccountFor("old.example.other"));

        // A failed connection can change LastServerAddress before the next
        // launch. Neither a legacy pair nor another server's ID may follow it.
        var restored = new ServerAccounts();
        restored.Load(accounts.Save(), "new.example", "first", "a");
        Assert.Equal(("", ""), restored.AccountFor("new.example"));
        Assert.Equal(("first", "a"), restored.AccountFor("OLD.EXAMPLE"));
    }

    [Fact]
    public void LocalTestPortsRemainSeparateAndRejoiningUsesTheLatestPair()
    {
        const string owner = "127.0.0.1:35770", friend = "127.0.0.1:35771";
        var accounts = new ServerAccounts();
        accounts.Load(null, owner, "", "");
        Assert.Equal(("", ""), accounts.AccountFor(owner));
        accounts.RememberAccount(owner, "host", "one");
        Assert.Equal(("", ""), accounts.AccountFor(friend));
        accounts.RememberAccount(friend, "guest", "two");
        accounts.RememberAccount(owner, "host", "updated");
        var restored = new ServerAccounts();
        restored.Load(accounts.Save(), friend, "", "");
        Assert.Equal(("host", "updated"), restored.AccountFor(owner));
        Assert.Equal(("guest", "two"), restored.AccountFor(friend));
        Assert.Equal(("", ""), restored.AccountFor("localhost:35770"));
        Assert.Equal(("", ""), restored.AccountFor("127.0.0.1"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{bad")]
    [InlineData("null")]
    [InlineData("""{"example.com:25670":{"PlayerId":"incomplete"}}""")]
    public void EmptyIncompleteOrDamagedTableDoesNotFallBackToLegacyFields(string saved)
    {
        var accounts = new ServerAccounts();
        accounts.Load(saved, "example.com", "legacy", "a");
        Assert.Equal(("", ""), accounts.AccountFor("example.com"));
    }

    [Theory]
    [InlineData(" Home.Example ", "home.example:25670")]
    [InlineData("localhost:28010", "localhost:28010")]
    [InlineData("127.0.0.1:35771", "127.0.0.1:35771")]
    [InlineData("::1", "[::1]:25670")]
    [InlineData("[2001:db8::1]:1234", "[2001:db8::1]:1234")]
    public void CanonicalAddressSurvivesRestart(string address, string expected)
    {
        Assert.True(ServerAccounts.TryParseAddress(address, out string host, out int port));
        Assert.Equal(expected, ServerAccounts.Address(host, port));
        var accounts = new ServerAccounts();
        accounts.RememberAccount(address, "id", "key");
        Assert.Equal(("id", "key"), accounts.AccountFor(expected));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData(":25670")]
    [InlineData("example.com:")]
    [InlineData("example.com:0")]
    [InlineData("example.com:65536")]
    [InlineData("example.com:25670/")]
    [InlineData("example.com:25670:1")]
    [InlineData("example.com@other.example")]
    [InlineData("https://example.com")]
    [InlineData("example.com\0.other")]
    [InlineData("[::1]:65536")]
    [InlineData("[::1]other")]
    [InlineData("[::1%unknown]")]
    public void InvalidAddressNeverGetsAPair(string? address)
    {
        var accounts = new ServerAccounts();
        accounts.RememberAccount("example.com", "id", "key");
        accounts.RememberAccount(address, "invalid", "wrong");
        Assert.False(ServerAccounts.TryParseAddress(address, out _, out _));
        Assert.Equal(("", ""), accounts.AccountFor(address));
        Assert.Equal(("id", "key"), accounts.AccountFor("example.com"));
    }
}
