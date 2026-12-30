using RimSphere.Compat.Api;
using RimSphere.Protocol;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    private class Marker
    {
        public int Status, Writes, Updates;
        public bool Locked;
    }
    private sealed class DifferentMarker : Marker;
    private sealed class MarkerTransport : IBuildingSettingTransport
    {
        public bool Supports(Type type) => type == typeof(Marker);
        public bool Request(BuildingSetting setting, object component, int desired) => setting.TrySet(component, desired);
    }
    private sealed class MarkerModule(Action<IBuildingSettingsHost> initialize,
        string id = "example.adapter", string target = "example.building") : IRimSphereCompatModule
    {
        public string ModuleId => id;
        public string TargetModPackageId => target;
        public void Initialize(IRimSphereCompatHost host) => initialize((IBuildingSettingsHost)host);
    }

    private static IBuildingSetting<Marker> BindMarker(IBuildingSettingsHost host, string key = "mark", int version = 1,
        int max = 2) => host.RegisterBuildingSetting<Marker>(key, version, 0, max, c => c.Status,
            (c, v) =>
            {
                if (c.Locked) return false;
                c.Status = v;
                c.Writes++;
                return true;
            },
            (c, v) => { c.Status = v; c.Updates++; });

    private static BuildingSetting RegisteredMarker(string key = "mark", int version = 1, int max = 2)
    {
        var registry = new CompatRegistry { BuildingTransport = new MarkerTransport() };
        Assert.True(registry.TryRegisterModule(new MarkerModule(h => BindMarker(h, key, version, max)), _ => true));
        return Assert.Single(registry.SettingsFor(typeof(Marker))!);
    }

    [Fact]
    public void BuildingSettingsKeepFailedRegistrationsInactiveAndRollBackOldRules()
    {
        var registry = new CompatRegistry { BuildingTransport = new MarkerTransport() };
        IBuildingSetting<Marker>? handle = null;
        var module = new MarkerModule(h =>
        {
            h.RegisterClientOptionalMod("example.would.skip.gameplay.check");
            h.RegisterGizmoProjectionRule("must.not.trigger", true);
            h.RegisterPawnTransferScrubNode("mustNotScrub");
            handle = BindMarker(h);
            BindMarker(h, "MARK");
        });
        Assert.False(registry.TryRegisterModule(module, _ => false));
        Assert.Null(handle);
        Assert.False(registry.TryRegisterModule(module, _ => true));
        Assert.False(handle!.TryRequest(new Marker(), 2));
        Assert.Empty(registry.ExtraClientOptionalMods);
        Assert.Empty(registry.GizmoRules);
        Assert.Empty(registry.PawnTransferScrubNodes);
        Assert.Empty(registry.LoadedModules);
        Assert.False(registry.HasBuildingSettings);
        Assert.Throws<InvalidOperationException>(() => BindMarker(registry));
        Assert.True(registry.TryRegisterModule(new MarkerModule(h => BindMarker(h)), _ => true));
        Assert.False(registry.TryRegisterModule(new MarkerModule(h => BindMarker(h), "EXAMPLE.adapter"), _ => true));
        Assert.Single(registry.SettingsFor(typeof(Marker))!);
        Assert.False(handle.TryRequest(new Marker(), 1));
    }

    [Theory]
    [InlineData("", 1, 1)]
    [InlineData("a:b", 1, 1)]
    [InlineData("a", 0, 1)]
    [InlineData("a", 65536, 1)]
    [InlineData("a", 1, 0)]
    [InlineData("a", 1, -1)]
    public void BuildingSettingsRejectInvalidSchemas(string key, int version, int max)
    {
        var registry = new CompatRegistry { BuildingTransport = new MarkerTransport() };
        Assert.False(registry.TryRegisterModule(new MarkerModule(h => BindMarker(h, key, version, max)), _ => true));
        Assert.False(registry.HasBuildingSettings);
    }

    [Fact]
    public void BuildingSettingsRequireExplicitTargetTypeAndLimitRegistration()
    {
        var registry = new CompatRegistry { BuildingTransport = new MarkerTransport() };
        Assert.False(registry.TryRegisterModule(new MarkerModule(h => BindMarker(h), target: ""), _ => true));
        Assert.False(registry.TryRegisterModule(new MarkerModule(h => h.RegisterBuildingSetting<object>(
            "wrong", 1, 0, 1, _ => 0, (_, _) => true, (_, _) => { })), _ => true));
        bool Register(string id, int count) => registry.TryRegisterModule(new MarkerModule(h =>
        {
            for (int i = 0; i < count; i++) BindMarker(h, $"key{i}");
        }, id), _ => true);
        Assert.False(Register("first", 9));
        Assert.True(Register("first", 8));
        Assert.False(Register("second", 5));
        Assert.True(Register("second", 4));
        Assert.False(Register("third", 1));
        var settings = registry.SettingsFor(typeof(Marker))!;
        Assert.Equal(12, settings.Select(s => s.Schema("Heater")).Distinct().Count());
    }

    [Fact]
    public void BuildingSettingsCheckBothEndsAndAvoidReplayingWrites()
    {
        var entry = RegisteredMarker();
        var handle = Assert.IsAssignableFrom<IBuildingSetting<Marker>>(entry);
        var local = new Marker { Locked = true };
        Assert.False(handle.TryRequest(local, 1));
        local.Locked = false;
        Assert.False(handle.TryRequest(local, 3));
        Assert.False(entry.TrySet(local, -1));
        Assert.False(handle.TryRequest(new DifferentMarker(), 2));
        Assert.False(entry.TrySet(new object(), 2));
        Assert.False(entry.TryRead(new Marker { Status = 3 }, out _));
        Assert.True(handle.TryRequest(local, 2));
        Assert.True(handle.TryRequest(local, 2));
        Assert.Equal(1, local.Writes);
        Assert.Equal(0, local.Updates);
        Assert.True(entry.TryRead(local, out var result));
        var fields = new ReplicaFields { Components = { new(73, 0, 3, entry.Schema("Heater"), [result]) } };
        using var writer = new BinaryPackWriter();
        ReplicaFields.Write(writer, fields);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var row = Assert.Single(ReplicaFields.Read(ref reader)!.Components);
        Assert.Equal(entry.Schema("Heater"), row.Schema);
        var replica = new Marker();
        Assert.False(entry.ApplyReplica(replica, int.MinValue));
        Assert.True(entry.ApplyReplica(replica, row.Values[0]));
        Assert.True(entry.ApplyReplica(replica, row.Values[0]));
        Assert.Equal(2, replica.Status);
        Assert.Equal(1, replica.Updates);
        Assert.Equal(0, replica.Writes);
    }

    [Fact]
    public void BuildingSettingsIsolateThrowingCallbacksAndRejectReentrancy()
    {
        List<string> warnings = [];
        var registry = new CompatRegistry(warnSink: warnings.Add) { BuildingTransport = new MarkerTransport() };
        IBuildingSetting<Marker>? reentrant = null;
        bool recursiveRequest = true;
        Assert.True(registry.TryRegisterModule(new MarkerModule(h =>
        {
            h.RegisterBuildingSetting<Marker>("bad", 1, 0, 1,
                c => c.Status, (_, _) => throw new Exception(), (_, _) => throw new Exception());
            reentrant = h.RegisterBuildingSetting<Marker>("good", 1, 0, 1, c => c.Status,
                (c, v) => { recursiveRequest = reentrant!.TryRequest(c, v); c.Status = v; return true; }, (c, v) => c.Status = v);
        }), _ => true));
        var bad = registry.SettingsFor(typeof(Marker))![0];
        var marker = new Marker();
        Assert.False(bad.TrySet(marker, 1));
        Assert.False(bad.ApplyReplica(marker, 1));
        Assert.Single(warnings);
        Assert.True(reentrant!.TryRequest(marker, 1));
        Assert.False(recursiveRequest);
    }

    [Fact]
    public void BuildingSettingsBindDefComponentSlotAndVersion()
    {
        var entry = RegisteredMarker();
        string key = entry.Command(255, "Heater");
        Assert.Equal(key, RegisteredMarker("MARK").Command(255, "Heater"));
        Assert.NotEqual(key, RegisteredMarker(version: 2).Command(255, "Heater"));
        Assert.NotEqual(key, RegisteredMarker(max: 5).Command(255, "Heater"));
        Assert.NotEqual(key, entry.Command(255, "Cooler"));
        Assert.NotEqual(key, entry.Command(1, "Heater"));
        Assert.True(BuildingSetting.TryGetSlot(key, out var slot));
        Assert.Equal(255, slot);
        foreach (string wrong in new[] { "", "rs1:", "rs1:1:unknown", key + "0", key.Replace("255", "256"),
            key.Replace("255", "001"), key.Replace("rs1:", "rs2:") })
            Assert.False(BuildingSetting.TryGetSlot(wrong, out _));
    }

    [Fact]
    public async Task BuildingSettingsRelayRequiresLiveComponentGrantAndOneTarget()
    {
        await using var server = InteractionServer();
        using var host = new Peer(server.BoundPort, "Owner");
        using var guest = new Peer(server.BoundPort, "Guest");
        await InteractionHome(host);
        await guest.Wait<WelcomePacket>();
        await Join(host, guest, Rights.View | Rights.Granular | Rights.BuildAndPlan);
        string key = RegisteredMarker().Command(2, "Heater");
        RemoteCommandPacket Edit(string id, params int[] targets) => new()
        {
            RequestId = id, SenderPlayerId = host.Id, SettlementKey = Home, Label = key, IntValue = 1,
            Kind = RemoteCommandKind.EditComponent, DefName = "Heater", ClickedThingIds = [.. targets]
        };
        async Task Denied(string id, params int[] targets)
        {
            guest.Send(Edit(id, targets));
            Assert.False((await guest.Wait<RemoteReplyPacket>(p => p.RequestId == id)).Success);
        }
        async Task Grant(Rights rights)
        {
            host.Send(new PermissionUpdatePacket { TargetPlayerId = guest.Id, SettlementKey = Home, Permissions = rights });
            await guest.Wait<PermissionUpdatePacket>(p => p.Permissions == rights);
        }
        await Denied("build-only", 73);
        await Grant(Rights.View | Rights.Granular | Rights.ManageTurretsAndComponents);
        await Denied("batch", 73, 74);
        guest.Send(Edit("allowed", 73));
        var relayed = await host.Wait<RemoteCommandPacket>(p => p.RequestId == "allowed");
        Assert.Equal(guest.Id, relayed.SenderPlayerId);
        Assert.Equal(key, relayed.Label);
        Assert.Equal(1, relayed.IntValue);
        Assert.Equal(73, Assert.Single(relayed.ClickedThingIds));
        await Grant(Rights.View);
        await Denied("revoked", 73);
        await Flush(guest, host);
        Assert.Single(host.Inbox.OfType<RemoteCommandPacket>());
    }
}
