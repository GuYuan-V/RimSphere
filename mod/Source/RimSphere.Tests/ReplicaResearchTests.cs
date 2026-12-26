using RimSphere.Protocol;
using Xunit;
using Flags = RimSphere.Protocol.ReplicaResearchFlags;

namespace RimSphere.Tests;

public sealed class ReplicaResearchTests
{
    [Fact]
    public void SnapshotAndDelta_KeepCurrentFinishedAndPartialProjectsIndependent()
    {
        var state = new ReplicaResearch
        {
            GravEngineInspected = true,
            VisibleTabs = { "Main", "Anomaly", "ModTab" },
            Projects =
            {
                new("Electricity", 1600, 0, Flags.Finished),
                new("Fabrication", 493.75f, 2, Flags.Current | Flags.CanStart),
                new("AnomalyA", 4.125f, 0, Flags.CurrentKnowledge),
                new("Mod_Interrupted", 2, 1, Flags.None),
                new("AnomalyB", 0, 0, Flags.Hidden)
            }
        };
        var status = new ReplicaColonyStatus { Research = state };
        var snapshot = new MapSnapshotData { ColonyStatus = status };
        var restored = MapSnapshotData.Decode(snapshot.Encode()).ColonyStatus!.Research!;
        Assert.True(restored.GravEngineInspected);
        Assert.Equal(state.VisibleTabs, restored.VisibleTabs);
        Assert.Equal(state.Projects, restored.Projects);

        state.Projects[1] = new("Fabrication", 4000, 2, Flags.Finished);
        var batch = new ReplicaDeltaBatchPacket { ColonyStatus = status };
        using var writer = new BinaryPackWriter();
        batch.Write(writer);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var update = ReplicaDeltaBatchPacket.Read(ref reader).ColonyStatus!.Research!;
        Assert.Equal(state.Projects, update.Projects);
        Assert.DoesNotContain(update.Projects, p => p.Flags.HasFlag(Flags.Current));
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void MissingResearch_IsDistinctFromAnEmptyColony()
    {
        using var writer = new BinaryPackWriter();
        ReplicaResearch.Write(writer, null);
        ReplicaResearch.Write(writer, new ReplicaResearch());
        var reader = new BinaryPackReader(writer.WrittenSpan);
        Assert.Null(ReplicaResearch.Read(ref reader));
        Assert.Empty(ReplicaResearch.Read(ref reader)!.Projects);
        Assert.Equal(0, reader.Remaining);
    }

    [Theory]
    [InlineData(true, "Mod_Previous")]
    [InlineData(true, "")]
    [InlineData(false, "Mod_Project")]
    public void ProjectSelection_CarriesTheExpectedCurrentProject(bool start, string expected)
    {
        var request = new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.SetResearchProject,
            DefName = "Mod_Project",
            BoolFlag = start,
            StuffDefName = expected
        };
        using var writer = new BinaryPackWriter();
        request.Write(writer);
        var reader = new BinaryPackReader(writer.WrittenSpan);
        var result = RemoteCommandPacket.Read(ref reader);
        Assert.Equal(RemoteCommandKind.SetResearchProject, result.Kind);
        Assert.Equal("Mod_Project", result.DefName);
        Assert.Equal(start, result.BoolFlag);
        Assert.Equal(expected, result.StuffDefName);
        Assert.Equal(0, reader.Remaining);
    }

    [Theory]
    [InlineData(float.NaN, 1)]
    [InlineData(float.PositiveInfinity, 0)]
    [InlineData(-1f, 0)]
    [InlineData(0f, -1)]
    public void InvalidResearchValues_AreRejected(float points, int prints)
    {
        using var writer = new BinaryPackWriter();
        ReplicaResearch.Write(writer, new ReplicaResearch
        {
            Projects = { new("Mod_Project", points, prints, Flags.None) }
        });
        Assert.Throws<InvalidDataException>(() =>
        {
            var reader = new BinaryPackReader(writer.WrittenSpan);
            ReplicaResearch.Read(ref reader);
        });
    }
}
