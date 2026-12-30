using RimSphere.Compat.Api;
using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class SyncExtensionsTests
{
    private class Entity
    {
        internal int Value;
        internal bool Locked;
        internal string? Note;
    }

    private sealed class Pet : Entity;
    private sealed record Info(int Count, string Name);
    private enum Mode { Off, Auto, Manual }

    private sealed class Adapter(Action<IRimSphereCompatHost> setup,
        string module = "example.adapter", string package = "example.mod") : IRimSphereCompatModule
    {
        public string ModuleId => module;
        public string TargetModPackageId => package;
        public void Initialize(IRimSphereCompatHost host) => setup(host);
    }

    private sealed class Local : ISyncTransport
    {
        public bool Supports(Type t) => typeof(Entity).IsAssignableFrom(t);
        public bool CanRequest { get; set; } = true;
        public Func<SyncChannel, object, string, bool>? Send;
        public bool Request(SyncChannel channel, object target, string value) =>
            Send?.Invoke(channel, target, value) ?? channel.TryExecute(target, value);
    }

    private static CompatRegistry Register(Action<IRimSphereCompatHost> setup, Local? transport = null,
        Action<string>? warn = null, string module = "example.adapter", string package = "example.mod")
    {
        var registry = new CompatRegistry(null, warn) { SyncTransport = transport ?? new Local() };
        Assert.True(registry.TryRegisterModule(new Adapter(setup, module, package), _ => true));
        return registry;
    }

    [Fact]
    public void GuestRequestsChangeOnlyTheAuthorityAndRoundTripThroughAPacket()
    {
        int writes = 0, restores = 0;
        IModRequest<Entity, int>? request = null;
        void Setup(IRimSphereCompatHost host) =>
            request = host.Sync<Entity, int>("mode", t => t.Value, (t, v) => { t.Value = v; restores++; },
                v => v is >= 0 and <= 12, (t, v) => { if (t.Locked) return false; t.Value = v; writes++; return true; });
        var host = Register(Setup);
        var authority = new Pet();
        var replica = new Pet();
        var client = new Local();
        RemoteCommandPacket? pending = null;
        var guest = Register(Setup, client);
        client.Send = (channel, target, value) =>
        {
            Assert.Same(replica, target);
            pending = ModSync.Command("home", ModTarget.Pawn, 45, "Dog", 0, channel.Schema, value);
            return ModSync.Valid(pending);
        };
        client.CanRequest = false;
        Assert.False(request!.TryRequest(replica, 2));
        client.CanRequest = true;
        Assert.False(request.TryRequest(replica, 13));
        Assert.Null(pending);
        Assert.True(request.TryRequest(replica, 8));
        Assert.NotNull(pending);
        Assert.Equal(0, authority.Value);
        Assert.Equal(0, replica.Value);
        var channel = host.Channel(pending.StuffDefName)!;
        authority.Locked = true;
        Assert.False(channel.TryExecute(authority, pending.Label));
        authority.Locked = false;
        Assert.False(channel.TryExecute(authority, "100"));
        Assert.True(channel.TryExecute(authority, pending.Label));
        Assert.Equal(8, authority.Value);
        Assert.Equal(0, replica.Value);
        Assert.True(channel.TryRead(authority, out string json));
        var ev = ModSync.State(ModTarget.Pawn, 45, "Dog", 0, channel.Schema, json);
        var decoded = Assert.Single(MapDeltaEvent.DecodeList(MapDeltaEvent.EncodeList([ev])));
        Assert.True(ModSync.Valid(decoded));
        Assert.True(guest.Channel(decoded.StuffDefName)!.TryApply(replica, decoded.Label));
        Assert.Equal(8, replica.Value);
        Assert.Equal(1, writes);
        Assert.Equal(1, restores);
    }

    [Fact]
    public void MirrorAndActionCannotBeUsedInTheOppositeDirection()
    {
        IModRequest<Pet, Mode>? action = null;
        var registry = Register(h =>
        {
            h.Mirror<Entity, string>("note", e => e.Note ?? "", (e, v) => e.Note = v, e => !e.Locked);
            action = h.On<Pet, Mode>("act", (p, v) => { p.Value = (int)v; return true; }, filter: p => !p.Locked);
        });
        var mirror = Assert.Single(registry.ReadersFor(typeof(Pet)));
        var handler = Assert.Single(registry.Channels, c => c.Key == "act");
        var pet = new Pet { Note = "中文 \"label\"🐾" };
        Assert.False(mirror.TryExecute(pet, "\"other\""));
        Assert.True(mirror.TryRead(pet, out string note));
        var copy = new Pet { Locked = true };
        Assert.False(mirror.TryApply(copy, note));
        Assert.False(handler.TryRead(copy, out _));
        Assert.False(handler.TryApply(copy, "1"));
        Assert.False(handler.TryExecute(new Entity(), "1"));
        Assert.False(action!.TryRequest(copy, Mode.Auto));
        Assert.False(handler.TryExecute(copy, "1"));
        copy.Locked = false;
        Assert.True(mirror.TryApply(copy, note));
        Assert.Equal(pet.Note, copy.Note);
        Assert.False(action.TryRequest(copy, (Mode)7));
        Assert.False(handler.TryExecute(copy, "7"));
        Assert.True(action.TryRequest(copy, Mode.Manual));
        Assert.Equal(2, copy.Value);
    }

    [Fact]
    public void DuplicateOrUnsupportedRegistrationPublishesNothing()
    {
        var registry = new CompatRegistry { SyncTransport = new Local() };
        IModRequest<Entity, int>? leaked = null;
        var bad = new Adapter(h =>
        {
            h.RegisterClientOptionalMod("bad.opt");
            leaked = h.Sync<Entity, int>("tag", e => e.Value, (e, v) => e.Value = v);
            h.On<Entity, int>("TAG", (_, _) => true);
        });
        Assert.False(registry.TryRegisterModule(bad, _ => false));
        Assert.Null(leaked);
        Assert.False(registry.TryRegisterModule(bad, _ => true));
        Assert.False(leaked!.TryRequest(new Entity(), 4));
        Assert.Empty(registry.ExtraClientOptionalMods);
        Assert.False(registry.TryRegisterModule(new Adapter(h => h.On<object, int>("bad", (_, _) => true)), _ => true));
        Assert.False(registry.TryRegisterModule(new Adapter(h => h.On<Entity, Entity>("bad", (_, _) => true)), _ => true));
        Assert.False(registry.TryRegisterModule(new Adapter(h => h.On<Entity, int>("bad/name", (_, _) => true)), _ => true));
        Assert.False(registry.TryRegisterModule(new Adapter(h => h.On<Entity, int>("old", (_, _) => true, version: 0)), _ => true));
        Assert.Empty(registry.LoadedModules);
        Assert.Empty(registry.Channels);
        Assert.False(registry.HasMirrors);
        Assert.Throws<InvalidOperationException>(() => registry.On<Entity, int>("late", (_, _) => true));
        Assert.True(registry.TryRegisterModule(new Adapter(h => h.On<Entity, int>("tag", (_, _) => true)), _ => true));
        Assert.False(leaked.TryRequest(new Entity(), 5));
        Assert.False(registry.HasMirrors);
    }

    [Fact]
    public void SchemaIncludesPackageModuleTargetValueVersionAndDirection()
    {
        static string From(Action<IRimSphereCompatHost> setup, string module = "abc", string package = "mod") =>
            Assert.Single(Register(setup, module: module, package: package).Channels).Schema;
        static void Bind(IRimSphereCompatHost h) => h.Sync<Entity, int>("setting", e => e.Value, (e, v) => e.Value = v);
        string schema = From(Bind);
        Assert.Equal(schema, From(Bind, "ABC", "MOD"));
        Assert.NotEqual(schema, From(Bind, "xyz"));
        Assert.NotEqual(schema, From(Bind, "abc", "other"));
        Assert.NotEqual(schema, From(h => h.Sync<Pet, int>("setting", e => e.Value, (e, v) => e.Value = v)));
        Assert.NotEqual(schema, From(h => h.Sync<Entity, long>("setting", e => e.Value, (e, v) => e.Value = (int)v)));
        Assert.NotEqual(schema, From(h => h.Sync<Entity, int>("setting", e => e.Value, (e, v) => e.Value = v, version: 2)));
        Assert.NotEqual(schema, From(h => h.Mirror<Entity, int>("setting", e => e.Value, (e, v) => e.Value = v)));
        Assert.NotEqual(schema, From(h => h.On<Entity, int>("setting", (_, _) => true)));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"Count\":2,\"Name\":null}")]
    [InlineData("{\"Count\":2,\"Name\":\"ok\",\"Extra\":3}")]
    [InlineData("{\"Count\":2,\"Name\":\"ok\",\"Count\":5}")]
    [InlineData("{\"Count\":2,\"Name\":\"ok\"}false")]
    [InlineData("{\"Count\":-1,\"Name\":\"ok\"}")]
    [InlineData("{\"Count\":1.2,\"Name\":\"ok\"}")]
    public void TypedValuesRejectMalformedOrOutOfRangeData(string invalid)
    {
        var registry = Register(h => h.Sync<Entity, Info>("info", e => new(e.Value, e.Note ?? ""),
            (e, v) => { e.Value = v.Count; e.Note = v.Name; }, v => v.Count >= 0));
        var channel = Assert.Single(registry.Channels);
        var target = new Entity();
        Assert.False(channel.TryExecute(target, invalid));
        Assert.False(channel.TryApply(target, invalid));
        Assert.Null(target.Note);
        Assert.True(channel.TryExecute(target, "{\"Count\":4,\"Name\":\"ok\"}"));
        Assert.Equal(4, target.Value);
        Assert.Equal("ok", target.Note);
    }

    [Fact]
    public void JSONValuesBoundUnicodeBytesAndRejectNonFiniteNumbers()
    {
        IModRequest<Entity, string>? set = null;
        IModRequest<Entity, double>? number = null;
        var registry = Register(h =>
        {
            set = h.Sync<Entity, string>("text", e => e.Note ?? "", (e, v) => e.Note = v);
            number = h.On<Entity, double>("num", (_, _) => true);
        });
        var target = new Entity();
        Assert.False(number!.TryRequest(target, double.NaN));
        Assert.False(number.TryRequest(target, double.PositiveInfinity));
        Assert.True(number.TryRequest(target, 1.5));
        Assert.True(set!.TryRequest(target, new string('x', 1022)));
        Assert.False(set.TryRequest(target, new string('x', 1023)));
        var mirror = Assert.Single(registry.ReadersFor(typeof(Entity)));
        Assert.True(mirror.TryRead(target, out string ok));
        Assert.Equal(1024, ok.Length);
        Assert.True(mirror.TryApply(target, "\"" + new string('字', 340) + "\""));
        Assert.True(mirror.TryRead(target, out _));
        Assert.True(set.TryRequest(target, new string('字', 340)));
        Assert.False(set.TryRequest(target, new string('字', 341)));
        Assert.False(set.TryRequest(target, "\ud800"));
        Assert.False(mirror.TryApply(target, "\"" + new string('字', 341) + "\""));
    }

    [Fact]
    public void CallbackFailuresDoNotReenterOrDisableOtherBindings()
    {
        int warnings = 0, nested = 0;
        IModRequest<Entity, int>? second = null;
        var registry = Register(h =>
        {
            second = h.On<Entity, int>("second", (_, _) => { nested++; return true; });
            h.Sync<Entity, int>("first", e => e.Value, (e, v) =>
            {
                if (v == 0) throw new InvalidOperationException();
                second.TryRequest(e, v);
                e.Value = v;
            });
        }, warn: _ => warnings++);
        var channel = Assert.Single(registry.ReadersFor(typeof(Entity)));
        var entity = new Entity();
        Assert.False(channel.TryExecute(entity, "0"));
        Assert.False(channel.TryApply(entity, "0"));
        Assert.Equal(1, warnings);
        Assert.True(channel.TryApply(entity, "4"));
        Assert.True(channel.TryExecute(entity, "5"));
        Assert.Equal(5, entity.Value);
        Assert.Equal(0, nested);
        Assert.True(second!.TryRequest(entity, 1));
        Assert.Equal(1, nested);
    }

    [Fact]
    public void ScanIsBoundedAndResumesMidComponentAcrossLargePopulations()
    {
        int reads = 0;
        var registry = Register(h =>
        {
            for (int i = 0; i < 4; i++)
                h.Mirror<Entity, int>("state." + i, e => { reads++; return e.Value; }, (e, v) => e.Value = v);
        });
        var slots = Enumerable.Range(0, 4000).Select(i => new Pet { Value = i }).Chunk(2).ToArray();
        var page = new SyncPage();
        var seen = new HashSet<(int Id, string Key)>();
        for (int pass = 0; seen.Count < 16000 && pass < 2400; pass++)
        {
            int sent = 0;
            reads = 0;
            page.Visit(registry, slots, 4, 11, 7, 1024,
                pair => pair.Length, (pair, i) => pair[i], (_, target, channel, _) =>
                {
                    seen.Add((((Pet)target).Value, channel.Key));
                    sent++;
                    return 100;
                });
            Assert.InRange(reads, 1, 11);
            Assert.InRange(sent, 1, 7);
        }
        Assert.Equal(16000, seen.Count);
    }

    [Fact]
    public void SparseBindingsFindTheLastTargetWithinTwoPlantPasses()
    {
        int filters = 0, reads = 0;
        var targets = Enumerable.Range(0, 1000).Select(i => new Pet { Value = i }).ToArray();
        var registry = Register(h =>
        {
            bool Selected(Entity t) { filters++; return t.Value == 999; }
            int Read(Entity t) { reads++; return t.Value; }
            h.Mirror<Entity, int>("root", Read, (e, v) => e.Value = v, Selected);
            h.Mirror<Pet, int>("subtype", Read, (e, v) => e.Value = v, Selected);
        });
        var page = new SyncPage();
        var found = new List<string>();
        void Pass() => page.Visit(registry, targets, 512, 256, 16, 2048, _ => 1, (t, _) => t,
            (_, _, ch, json) => { found.Add(ch.Key + json); return 100; });
        Pass();
        Assert.Equal(1024, filters);
        Assert.Equal(0, reads);
        Assert.Empty(found);
        filters = 0;
        Pass();
        Assert.Equal(1024, filters);
        Assert.Equal(2, reads);
        Assert.Equal(["root999", "subtype999"], found);
    }

    [Fact]
    public void FilterCapResumesInsideAnObjectWithoutRepeatingOrSkippingReaders()
    {
        var visits = new List<(int Id, int Channel)>();
        var targets = Enumerable.Range(0, 1200).Select(i => new Pet { Value = i }).ToArray();
        var registry = Register(h =>
        {
            for (int i = 0; i < 3; i++)
            {
                int index = i;
                h.Mirror<Pet, int>("entry" + i, _ => 0, (_, _) => { },
                    t => { visits.Add((t.Value, index)); return false; });
            }
        });
        var page = new SyncPage();
        void Pass() => page.Visit(registry, targets, 1200, 1, 1, 200, _ => 1, (t, _) => t, (_, _, _, _) => 0);
        Pass();
        Assert.Equal(1024, visits.Count);
        Pass();
        Assert.Equal(2048, visits.Count);
        Assert.Equal(Enumerable.Range(0, 2048).Select(i => (i / 3, i % 3)), visits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadBudgetSurvivesFilteringAndSuppressedMessages(bool withFilter)
    {
        int filters = 0, reads = 0;
        var targets = Enumerable.Range(0, 400).Select(i => new Pet { Value = i }).ToArray();
        var registry = Register(h => h.Mirror<Entity, int>("value", t => { reads++; return t.Value; },
            (_, _) => { }, withFilter ? t => { filters++; return t.Value % 3 == 2; } : null));
        new SyncPage().Visit(registry, targets, 400, 16, 8, 512, _ => 1, (t, _) => t, (_, _, _, _) => 0);
        Assert.Equal(16, reads);
        Assert.Equal(withFilter ? 48 : 0, filters);
    }

    [Fact]
    public void ThrowingFiltersAreChargedAndDoNotBlockSubsequentReaders()
    {
        int filters = 0, warnings = 0, reads = 0;
        var targets = Enumerable.Range(0, 100).Select(i => new Pet { Value = i }).ToArray();
        var registry = Register(h => h.Mirror<Entity, int>("bad", t => { reads++; return t.Value; },
            (_, _) => { }, t => { filters++; return t.Value < 6 ? throw new InvalidOperationException() : true; }),
            warn: _ => warnings++);
        var page = new SyncPage();
        void Pass() => page.Visit(registry, targets, 100, 6, 8, 512, _ => 1, (t, _) => t, (_, _, _, _) => 0);
        Pass();
        Assert.Equal(6, filters);
        Assert.Equal(0, reads);
        Assert.Equal(1, warnings);
        Pass();
        Assert.Equal(6, reads);
        Assert.Equal(1, warnings);
    }

    [Fact]
    public void UnchangedValuesAreSuppressedUntilRepairAndDisappearWithTheirTarget()
    {
        var registry = Register(h => h.Mirror<Entity, int>("temp", e => e.Value, (e, v) => e.Value = v));
        var channel = Assert.Single(registry.Channels);
        var entity = new Entity();
        var history = new SyncHistory();
        Assert.True(history.ShouldSend(entity, channel, "22", 10));
        Assert.False(history.ShouldSend(entity, channel, "22", 11));
        Assert.True(history.ShouldSend(entity, channel, "23", 20));
        Assert.False(history.ShouldSend(entity, channel, "23", 5019));
        Assert.True(history.ShouldSend(entity, channel, "23", 5020));
        Assert.True(history.ShouldSend(new Entity(), channel, "23", 5021));
    }
}
