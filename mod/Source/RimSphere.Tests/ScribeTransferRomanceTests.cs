using System.Xml.Linq;
using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ScribeTransferRomanceTests
{
    private static readonly Dictionary<string, string> References = new(StringComparer.Ordinal)
    {
        ["Thing_Human1120"] = "Thing_Human39001",
        ["Thing_Human11460"] = "Thing_Human39002",
        ["Thing_CustomRace1137"] = "Thing_CustomRace39003"
    };

    private static XDocument Payload(string fields) => XDocument.Parse($"""
        <root><items>
          <li><def>Human</def><id>Human39001</id>
            <needs><needs>
              <li Class="RomanceOnTheRim.Need_Romance">{fields}</li>
            </needs></needs>
          </li>
          <li IsNull="True"/>
          <li><def>Human</def><id>Human39002</id></li>
          <li><def>CustomRace</def><id>CustomRace39003</id></li>
        </items></root>
        """);

    private static void Prune(XDocument doc) =>
        ScribeXmlScrubber.PruneAbsentRomancePartners(doc.Root!.Element("items")!.Elements("li").ToArray(), References);

    [Fact]
    public void AbsentPartnersAreRemovedWithTheirOwnTicksWhileLaterSlotsStillRemap()
    {
        var doc = Payload("""
            <separatedPawns>
              <li>Thing_Human1146</li><li>Thing_Human11460</li><li>Thing_CustomRace1137</li><li>Thing_Human963</li>
            </separatedPawns>
            <separateTick>
              <keys><li>Thing_Human963</li><li>Thing_CustomRace1137</li><li>Thing_Human1146</li><li>Thing_Human11460</li></keys>
              <values><li>10</li><li>20</li><li>30</li><li>40</li></values>
            </separateTick>
            <isWorryingAbout>Thing_CustomRace1137</isWorryingAbout>
            <lastLordCheckTick>498</lastLordCheckTick>
            """);
        Prune(doc);
        ScribeXmlScrubber.RemapTransferReferences(doc, References);
        string[] Entries(string name) => doc.Descendants(name).Single().Elements("li").Select(x => x.Value).ToArray();
        Assert.Equal(new[] { "Thing_Human39002", "Thing_CustomRace39003" }, Entries("separatedPawns"));
        Assert.Equal(new[] { "Thing_CustomRace39003", "Thing_Human39002" }, Entries("keys"));
        Assert.Equal(new[] { "20", "40" }, Entries("values"));
        Assert.Equal("Thing_CustomRace39003", doc.Descendants("isWorryingAbout").Single().Value);
        Assert.Equal("498", doc.Descendants("lastLordCheckTick").Single().Value);
        Assert.Equal(4, doc.Root!.Element("items")!.Elements("li").Count());
    }

    [Fact]
    public void OnlyExternalPartnerLeavesEmptyContainersAndUnrelatedFieldsIntact()
    {
        var doc = Payload("""
            <separatedPawns><li>Thing_Human1146</li></separatedPawns>
            <separateTick><keys><li>Thing_Human1146</li></keys><values><li>513</li></values></separateTick>
            <relationRecords><keys><li>Thing_Human1146</li></keys><values><li>original</li></values></relationRecords>
            """);
        var records = new XElement(doc.Descendants("relationRecords").Single());
        Prune(doc);
        Assert.Empty(doc.Descendants("separatedPawns").Single().Elements());
        var ticks = doc.Descendants("separateTick").Single();
        Assert.Empty(ticks.Element("keys")!.Elements());
        Assert.Empty(ticks.Element("values")!.Elements());
        Assert.True(XNode.DeepEquals(records, doc.Descendants("relationRecords").Single()));
    }

    [Theory]
    [InlineData("<separatedPawns IsNull='True'/><separateTick IsNull='True'/>")]
    [InlineData("<separatedPawns><li>null</li><li IsNull='True'/><li>Unknown</li></separatedPawns>")]
    [InlineData("<separatedPawns><li>Thing_Human963</li></separatedPawns><separateTick><keys><li>Thing_Human963</li></keys><values/></separateTick>")]
    [InlineData("<separateTick><keys><li>Thing_Human963</li></keys></separateTick>")]
    [InlineData("<separatedPawns><li>Thing_CustomRace1137</li></separatedPawns>")]
    public void UnknownIncompleteOrAlreadyValidDataIsUnchanged(string fields)
    {
        var doc = Payload(fields);
        var before = new XDocument(doc);
        Prune(doc);
        Assert.True(XNode.DeepEquals(before, doc));
    }

    [Fact]
    public void OtherNeedsAndUnrelatedXmlStructuresAreUnchanged()
    {
        var doc = Payload("<separatedPawns><li>Thing_Human1146</li></separatedPawns>");
        var need = doc.Descendants("separatedPawns").Single().Parent!;
        doc.Root!.Add(new XElement("other", new XElement(need)));
        need.SetAttributeValue("Class", "OtherMod.Need_Romance");
        var before = new XDocument(doc);
        Prune(doc);
        Assert.True(XNode.DeepEquals(before, doc));
    }
}
