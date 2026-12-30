using System.Text;
using RimSphere.Compat.Api;
using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class UiSyncAndExtrasTests
{
    [Fact]
    public void CoopJoinDecisionPacket_RoundTripsNpcWorldLayoutAndExtPermissions()
    {
        var original = new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "colony-alpha",
            RequesterPlayerId = "p2",
            Approved = true,
            GrantedPermissions = ColonyPermissionFlags.DefaultCoopMember | ColonyPermissionFlags.ManageResearch,
            Reason = "ok",
            HostWorld = new WorldParamsDto
            {
                WorldName = "TestPlanet",
                SeedString = "seed42",
                PlanetCoverage = 0.3f,
                FactionDefs = ["OutlanderCivil", "Pirate"],
                ActiveDlcIds = ["ludeon.rimworld.biotech"],
                NpcFactions =
                [
                    new NpcFactionDto { DefName = "OutlanderCivil", Name = "Green Valley", ColorFromSpectrum = 0.25f },
                    new NpcFactionDto { DefName = "Pirate", Name = "Iron Fangs", ColorFromSpectrum = 0.75f }
                ],
                NpcSettlements =
                [
                    new NpcSettlementDto { FactionIndex = 0, FactionDefName = "OutlanderCivil", TileId = 123, LayerId = 0, Name = "Oak Town" },
                    new NpcSettlementDto { FactionIndex = 1, FactionDefName = "Pirate", TileId = 456, LayerId = 0, Name = "Rust Fort" }
                ]
            }
        };

        using var writer = new BinaryPackWriter();
        original.Write(writer);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var roundTrip = CoopJoinDecisionPacket.Read(ref reader);

        Assert.True(roundTrip.Approved);
        Assert.Equal(original.GrantedPermissions, roundTrip.GrantedPermissions);
        Assert.NotNull(roundTrip.HostWorld);
        Assert.Equal(2, roundTrip.HostWorld!.NpcFactions.Count);
        Assert.Equal("Green Valley", roundTrip.HostWorld.NpcFactions[0].Name);
        Assert.Equal("Iron Fangs", roundTrip.HostWorld.NpcFactions[1].Name);
        Assert.Equal(2, roundTrip.HostWorld.NpcSettlements.Count);
        Assert.Equal(123, roundTrip.HostWorld.NpcSettlements[0].TileId);
        Assert.Equal("Rust Fort", roundTrip.HostWorld.NpcSettlements[1].Name);
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void CoopJoinDecisionPacket_WithoutNpcLayoutRemainsCompatible()
    {
        var original = new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "s1",
            RequesterPlayerId = "p2",
            Approved = true,
            GrantedPermissions = ColonyPermissionFlags.DefaultCoopMember,
            HostWorld = new WorldParamsDto { WorldName = "Legacy", SeedString = "abc", PlanetCoverage = 0.3f }
        };

        using var writer = new BinaryPackWriter();
        original.Write(writer);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var roundTrip = CoopJoinDecisionPacket.Read(ref reader);

        Assert.NotNull(roundTrip.HostWorld);
        Assert.Empty(roundTrip.HostWorld!.NpcFactions);
        Assert.Empty(roundTrip.HostWorld.NpcSettlements);
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void ReplicaColonyExtras_RoundTripsAllSevenSectionsAndMerges()
    {
        var status = new ReplicaColonyStatus
        {
            Extras = new ReplicaColonyExtras
            {
                Ideo = new ReplicaIdeoData(ReplicaColonyExtras.CompressUtf8("<IdeoRoot><ideo><name>Star</name></ideo></IdeoRoot>"), 12345, 7),
                History = new ReplicaHistoryData
                {
                    WealthTotal = 15000f,
                    WealthItems = 4000f,
                    WealthBuildings = 8000f,
                    WealthPawns = 2500f,
                    WealthFloorsOnly = 500f,
                    Curves = { new ReplicaHistoryCurve("Wealth_Total", [1000f, 5000f, 15000f]) }
                },
                Mechanitor = new ReplicaMechanitorData
                {
                    Mechanitors = { new ReplicaMechanitorRow(101, 12, 4, [new ReplicaControlGroupData(0, "Work", 0.05f, 1.0f, [201, 202])]) },
                    Mechs = { new ReplicaMechState(201, 101, 0.72f, true), new ReplicaMechState(202, 101, 0.45f, false) }
                },
                SemiRandomResearch = new ReplicaSemiRandomData
                {
                    Active = true,
                    Rerolled = true,
                    Offers = { "Electricity", "Smithing" },
                    Snoozed = { "CarpetMaking" }
                },
                Factions = [new ReplicaFactionRelation(9, "OutlanderCivil", "Valley", 35, 2, "Elder Moss", 0x33AA55)],
                Genes =
                [
                    new ReplicaGeneEntry
                    {
                        ThingId = 301,
                        Kind = ReplicaGeneOwnerKind.GeneBank,
                        ContainedPacks = { new List<string> { "DarkVision", "Beauty_Pretty" } }
                    }
                ],
                GlobalModStates = [new ReplicaGlobalModEntry("SCHEMA01", "{\"ok\":true}")]
            }
        };

        Assert.False(status.IsFogOnly());
        using var writer = new BinaryPackWriter();
        ReplicaColonyStatus.Write(writer, status);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var restored = ReplicaColonyStatus.Read(ref reader);

        Assert.NotNull(restored?.Extras);
        var ex = restored!.Extras!;
        Assert.Equal(12345, ex.Ideo!.IdeoHash);
        Assert.Contains("Star", ReplicaColonyExtras.DecompressUtf8(ex.Ideo.IdeoXmlBrotli));
        Assert.Equal(15000f, ex.History!.WealthTotal);
        Assert.Single(ex.History.Curves);
        Assert.Equal(12, ex.Mechanitor!.Mechanitors[0].TotalBandwidth);
        Assert.Equal(2, ex.Mechanitor.Mechs.Count);
        Assert.True(ex.SemiRandomResearch!.Rerolled);
        Assert.Equal(["Electricity", "Smithing"], ex.SemiRandomResearch.Offers);
        Assert.Equal("Elder Moss", ex.Factions![0].LeaderName);
        Assert.Equal(35, ex.Factions[0].Goodwill);
        Assert.Equal(ReplicaGeneOwnerKind.GeneBank, ex.Genes![0].Kind);
        Assert.Equal("{\"ok\":true}", ex.GlobalModStates![0].JsonPayload);

        // Verify tight payload limit leaves base status intact and readable.
        using var tightWriter = new BinaryPackWriter();
        tightWriter.WriteBool(true);
        tightWriter.WriteVarUInt32(0); // resources
        tightWriter.WriteVarUInt32(0); // colonists
        ReplicaWorkSchedule.Write(tightWriter, null);
        ReplicaResearch.Write(tightWriter, null);
        ReplicaPlans.Write(tightWriter, null);
        ReplicaZones.Write(tightWriter, null);
        ReplicaSleep.Write(tightWriter, null);
        ReplicaItems.Write(tightWriter, null);
        ReplicaPawns.Write(tightWriter, null);
        ReplicaBills.Write(tightWriter, null);
        ReplicaFields.Write(tightWriter, null);
        ReplicaCargo.Write(tightWriter, null);
        ReplicaTurrets.Write(tightWriter, null);
        tightWriter.WriteBytes(Array.Empty<byte>());
        var tightReader = new BinaryPackReader(tightWriter.WrittenSpan);
        var tightRestored = ReplicaColonyStatus.Read(ref tightReader);
        Assert.NotNull(tightRestored);
        Assert.Null(tightRestored!.Extras);

        // Merge preserves prior unchanged sub-sections.
        var merged = ReplicaColonyExtras.Merge(ex, new ReplicaColonyExtras
        {
            GlobalModStates = [new ReplicaGlobalModEntry("SCHEMA02", "{\"v\":2}")]
        });
        Assert.NotNull(merged!.Ideo);
        Assert.Equal(2, merged.GlobalModStates!.Count);
    }

    [Fact]
    public void ModSync_GlobalTargetSupportsUpTo16KbAndRejectsInvalid()
    {
        string okPayload = "\"" + new string('a', ModSync.MaxGlobalBytes - 2) + "\"";
        var okCmd = ModSync.Command("s1", ModTarget.Global, 0, "Global", 0, "ABC123", okPayload);
        Assert.True(ModSync.Valid(okCmd));
        Assert.True(ModSync.Allowed(ColonyPermissionFlags.View, ModTarget.Global));

        string tooBig = "\"" + new string('a', ModSync.MaxGlobalBytes) + "\"";
        var badSizeCmd = ModSync.Command("s1", ModTarget.Global, 0, "Global", 0, "ABC123", tooBig);
        Assert.False(ModSync.Valid(badSizeCmd));

        var badIdCmd = ModSync.Command("s1", ModTarget.Global, 42, "Global", 0, "ABC123", "{}");
        Assert.False(ModSync.Valid(badIdCmd));

        var badSlotCmd = ModSync.Command("s1", ModTarget.Global, 0, "Global", 1, "ABC123", "{}");
        Assert.False(ModSync.Valid(badSlotCmd));

        // Entity channels remain strictly capped at 1024 bytes.
        string entityTooBig = "\"" + new string('b', ModSync.MaxBytes) + "\"";
        var badEntity = ModSync.Command("s1", ModTarget.Building, 10, "Wall", 0, "ABC123", entityTooBig);
        Assert.False(ModSync.Valid(badEntity));
    }

    [Fact]
    public void CompatRegistry_GlobalSyncMirrorAndOnRoundTrip()
    {
        var transport = new FakeGlobalTransport();
        var registry = new CompatRegistry { SyncTransport = transport };
        var module = new FakeGlobalModule();

        Assert.True(registry.TryRegisterModule(module, _ => true));
        Assert.True(module.SyncHandle!.TryRequest("hello-world"));
        Assert.Equal("hello-world", module.State);
        Assert.True(module.ActionHandle!.TryRequest(7));
        Assert.Equal(7, module.Counter);
        Assert.Equal(2, transport.Calls.Count);
        Assert.True(Encoding.UTF8.GetByteCount(transport.Calls[0]) <= ModSync.MaxGlobalBytes);
    }

    [Fact]
    public void ReplicaWorkSchedule_RoundTripsExtendedPrioritiesUpTo9()
    {
        var sched = new ReplicaWorkSchedule { ManualPriorities = true };
        sched.WorkDefs.AddRange(["Doctor", "Mining"]);
        sched.TimeDefs.Add("Anything");
        sched.Rows.Add(new ReplicaWorkSchedule.Row(42, false, [6, 9], new byte[24]));

        using var writer = new BinaryPackWriter();
        ReplicaWorkSchedule.Write(writer, sched);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var roundTrip = ReplicaWorkSchedule.Read(ref reader);

        Assert.NotNull(roundTrip);
        Assert.True(roundTrip!.ManualPriorities);
        Assert.Equal((byte)6, roundTrip.Rows[0].Priorities[0]);
        Assert.Equal((byte)9, roundTrip.Rows[0].Priorities[1]);
    }

    [Fact]
    public void ReplicaMechanitorData_RoundTripsRechargeThresholdsAndClamps()
    {
        var mech = new ReplicaMechanitorData();
        mech.Mechanitors.Add(new ReplicaMechanitorRow(7, 18, 6,
        [
            new ReplicaControlGroupData(1, "Work", 0.20f, 0.85f, [101]),
            new ReplicaControlGroupData(2, "Escort", 0.05f, 1.00f, [102])
        ]));
        mech.Mechs.Add(new ReplicaMechState(101, 7, 0.63f, true));
        mech.Mechs.Add(new ReplicaMechState(102, 7, 0.91f, false));

        var status = new ReplicaColonyStatus { Extras = new ReplicaColonyExtras { Mechanitor = mech } };
        using var writer = new BinaryPackWriter();
        ReplicaColonyStatus.Write(writer, status);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var decoded = ReplicaColonyStatus.Read(ref reader);

        Assert.NotNull(decoded?.Extras?.Mechanitor);
        var g1 = decoded!.Extras!.Mechanitor!.Mechanitors[0].Groups[0];
        Assert.Equal(1, g1.Index);
        Assert.Equal(0.20f, g1.RechargeMin, 2);
        Assert.Equal(0.85f, g1.RechargeMax, 2);
        Assert.Single(g1.MechIds);
        Assert.Equal(101, g1.MechIds[0]);
        Assert.False(decoded.Extras.Mechanitor.Mechs[1].AutoRepair);
    }

    private sealed class FakeGlobalTransport : ISyncTransport
    {
        public readonly List<string> Calls = [];
        public bool Supports(Type target) => false;
        public bool CanRequest => true;
        public bool Request(SyncChannel channel, object target, string value) => false;
        public bool RequestGlobal(SyncChannel channel, string value)
        {
            Calls.Add(value);
            return channel.TryExecuteGlobal(value);
        }
    }

    private sealed class FakeGlobalModule : IRimSphereCompatModule
    {
        public string ModuleId => "test.global";
        public string TargetModPackageId => "";
        public string State = "init";
        public int Counter;
        public IGlobalModRequest<string>? SyncHandle;
        public IGlobalModRequest<int>? ActionHandle;

        public void Initialize(IRimSphereCompatHost host)
        {
            SyncHandle = host.SyncGlobal("state", () => State, v => State = v, valid: v => v.Length <= 64);
            host.MirrorGlobal("mirror", () => Counter, v => Counter = v);
            ActionHandle = host.OnGlobal<int>("act", v => { Counter += v; return true; }, valid: v => v > 0);
        }
    }
}
