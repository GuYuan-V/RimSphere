using System.Net;
using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class Round48WorkAndRoutesTests
{
    [Theory]
    [InlineData("104.21.63.219", true)]
    [InlineData("172.67.172.14", true)]
    [InlineData("2606:4700::10", true)]
    [InlineData("104.28.0.1", false)]
    [InlineData("192.168.0.1", false)]
    public async Task OnlyEdgeAddressesUpgradeDefaultService(string raw, bool edge)
    {
        var lookup = new GameDiscovery((_, _) => Task.FromResult<ServiceEntry[]>([]));
        var route = await lookup.DiscoverAsync(new("game.example.org", 25670, false), false, default);
        var selected = await lookup.SelectTransportAsync(route, [IPAddress.Parse(raw)], default);
        Assert.Equal(edge ? 443 : 25670, selected.DialPort);
        Assert.Equal(edge, selected.Service.Secure);
        Assert.Equal("game.example.org", selected.Service.Host);
        if (edge)
            Assert.Null((await selected.MotionEndpointAsync(new(IPAddress.Parse(raw), 443), lookup, false, default)).Endpoint);
    }

    [Fact]
    public async Task SyntheticAnswerRespectsTunnelAndServiceSelection()
    {
        int lookups = 0;
        var dns = new GameDiscovery((_, _) => Task.FromResult<ServiceEntry[]>([]))
        {
            LookupPublic = (name, _) =>
            {
                Assert.Equal("game.example.org", name);
                lookups++;
                return Task.FromResult<IPAddress[]>([IPAddress.Parse("104.16.230.132")]);
            }
        };
        IPAddress[] synthetic = [IPAddress.Parse("198.18.1.47")];
        var direct = await dns.DiscoverAsync(new("game.example.org", 25670, false), false, default);
        var chosen = await dns.SelectTransportAsync(direct, synthetic, default);
        Assert.Equal("wss://game.example.org:443", chosen.Service.Key);
        Assert.Equal("198.18.1.47", synthetic.Single().ToString());
        foreach (var input in new[] { new GameAddress("server.lan", 25670, false),
                     new("game.example.org", 31415, false), new("game.example.org", 8443, true),
                     new("127.0.0.1", 25670, false) })
        {
            var route = await dns.DiscoverAsync(input, false, default);
            Assert.Equal(route, await dns.SelectTransportAsync(route, synthetic, default));
        }
        var srv = direct with { ViaSrv = true };
        Assert.Equal(srv, await dns.SelectTransportAsync(srv, synthetic, default));
        Assert.Equal(1, lookups);
    }

    [Fact]
    public void CatchUpDiscardsStaleAlertTargetsButKeepsWorkAndEnergyInOrder()
    {
        static ReplicaDeltaBatchPacket Frame(int id) => new()
        {
            HasRightPanelSync = true, HostAlerts = [new RemoteAlertDto { Label = "alert" + id }],
            CustomDeltaBlob = MapDeltaEvent.EncodeList([
                new() { Kind = MapDeltaEventKind.AlertTarget, ThingId = id },
                new() { Kind = MapDeltaEventKind.MiningPage, IntValue = 8192, Label = id.ToString() },
                new() { Kind = MapDeltaEventKind.PowerDevice, ThingId = id, IntValue = -130 },
                new() { Kind = MapDeltaEventKind.PowerCircuit, ThingId = id, IntValue = 10277, Label = "4794" }])
        };
        var merged = ReplicaCatchUp.Merge([Frame(1), Frame(2)]);
        var events = MapDeltaEvent.DecodeList(merged.CustomDeltaBlob);
        Assert.Equal("alert2", Assert.Single(merged.HostAlerts).Label);
        Assert.Equal(2, Assert.Single(events, e => e.Kind == MapDeltaEventKind.AlertTarget).ThingId);
        Assert.Equal(7, events.Count);
        Assert.Equal("4794", events.Last().Label);
        Assert.Empty(FogOfWarFilter.ClipDeltaBatch(merged, new HashSet<int> { 1, 2 }, []).CustomDeltaBlob);
    }
}
