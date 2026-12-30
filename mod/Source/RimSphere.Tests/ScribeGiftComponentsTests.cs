using System.Xml;
using System.Xml.Linq;
using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ScribeGiftComponentsTests
{
    [Fact]
    public void LearnedAbilityAndCastVerbKeepTheSameHolderAfterTransfer()
    {
        var doc = XDocument.Parse("""
            <li>
              <learnedAbilities><li Class="VanillaPsycastsExpanded.Ability">
                <pawn>Thing_Human133008</pawn><def>VPE_PlantTimeskip</def><cooldown>45</cooldown>
                <verb><loadID>Ability_VPE_PlantTimeskip_Thing_Human133008_Verb</loadID>
                  <ability>Ability_VPE_PlantTimeskip_Thing_Human133008</ability></verb>
              </li></learnedAbilities>
              <currentlyCasting>Ability_VPE_PlantTimeskip_Thing_Human133008</currentlyCasting>
              <verbRef>Verb_Ability_VPE_PlantTimeskip_Thing_Human133008_Verb</verbRef>
              <outside>Ability_VPE_PlantTimeskip_Thing_Human1330080</outside>
              <unrelated>Ability_Other_Thing_Human133008</unrelated>
              <native>Ability_42</native>
            </li>
            """);
        var refs = new Dictionary<string, string> { ["Ability_42"] = "Ability_53" };
        ScribeXmlScrubber.RegisterTransferOwner(doc.Root!, "Human133008", "Human804", refs);
        ScribeXmlScrubber.RemapTransferReferences(doc, refs);
        const string ability = "Ability_VPE_PlantTimeskip_Thing_Human804";
        string Field(string name) => doc.Descendants(name).Single().Value;
        Assert.Equal("Thing_Human804", Field("pawn"));
        Assert.Equal("45", Field("cooldown"));
        Assert.Equal(ability, Field("currentlyCasting"));
        Assert.Equal(ability, Field("ability"));
        Assert.Equal(ability + "_Verb", Field("loadID"));
        Assert.Equal("Verb_" + ability + "_Verb", Field("verbRef"));
        Assert.Equal("Ability_VPE_PlantTimeskip_Thing_Human1330080", Field("outside"));
        Assert.Equal("Ability_Other_Thing_Human133008", Field("unrelated"));
        Assert.Equal("Ability_53", Field("native"));
    }

    [Fact]
    public void ItemsWithLearnedAbilitiesDoNotRequireAnEquipmentTracker()
    {
        var doc = XDocument.Parse("""
            <li><def>PowerBelt</def><id>PowerBelt47</id>
              <learnedAbilities><li><def>VPE_My_Thing_Ability</def></li></learnedAbilities>
              <currentlyCasting>Ability_VPE_My_Thing_Ability_Thing_PowerBelt47</currentlyCasting>
            </li>
            """);
        var refs = new Dictionary<string, string>();
        ScribeXmlScrubber.ReassignTransferItem(doc.Root!, 70, refs);
        ScribeXmlScrubber.RemapTransferReferences(doc, refs);
        Assert.Equal("Ability_VPE_My_Thing_Ability_Thing_PowerBelt70", doc.Root!.Element("currentlyCasting")!.Value);
    }

    [Fact]
    public void TerrainVerbAndCurrentMeleeReferenceRetainTheManeuverAndLastShot()
    {
        var doc = XDocument.Parse("""
            <li><meleeVerbs>
              <curMeleeVerb>Verb_TerrainVerbs_Human3442_0_KickMaterialInEyes</curMeleeVerb>
              <terrainVerbs><tracker><verbs>
                <li><loadID>TerrainVerbs_Human3442_0_KickMaterialInEyes</loadID><lastShotTick>23</lastShotTick></li>
                <li><loadID>TerrainVerbs_Human34421_0_Other</loadID></li>
              </verbs></tracker></terrainVerbs>
            </meleeVerbs></li>
            """);
        var refs = new Dictionary<string, string>();
        ScribeXmlScrubber.RegisterTransferOwner(doc.Root!, "Human3442", "Human40000", refs);
        ScribeXmlScrubber.RemapTransferReferences(doc, refs);
        Assert.Equal("Verb_TerrainVerbs_Human40000_0_KickMaterialInEyes", doc.Descendants("curMeleeVerb").Single().Value);
        Assert.Equal("TerrainVerbs_Human40000_0_KickMaterialInEyes", doc.Descendants("loadID").First().Value);
        Assert.Equal("TerrainVerbs_Human34421_0_Other", doc.Descendants("loadID").Last().Value);
        Assert.Equal("23", doc.Descendants("lastShotTick").Single().Value);
    }

    private static XmlElement Owner(string fields)
    {
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml("<li>" + fields + "</li>");
        return doc.DocumentElement!;
    }

    [Fact]
    public void EmpireArtCreatorsFollowTheirOwnTaleAndOptionalText()
    {
        var item = Owner("""
            <authorName>First</authorName><title>One</title>
            <taleRef><tale>Tale_1</tale></taleRef><VFEE_ArtCreator>Thing_Human9</VFEE_ArtCreator>
            <taleRef IsNull="True"/><VFEE_ArtCreator>null</VFEE_ArtCreator>
            <title>Three</title><taleRef><tale>Tale_3</tale></taleRef>
            """);
        var first = item[ScribeXmlScrubber.TransferDecorationNode(item, true, 0)]!;
        var second = item[ScribeXmlScrubber.TransferDecorationNode(item, true, 1)]!;
        var third = item[ScribeXmlScrubber.TransferDecorationNode(item, true, 2)]!;
        Assert.Equal("First", first["authorName"]!.InnerText);
        Assert.Equal("One", first["title"]!.InnerText);
        Assert.Equal("Tale_1", first["taleRef"]!["tale"]!.InnerText);
        Assert.Equal("Thing_Human9", first["VFEE_ArtCreator"]!.InnerText);
        Assert.Null(second["authorName"]);
        Assert.Null(second["title"]);
        Assert.Equal("True", second["taleRef"]!.GetAttribute("IsNull"));
        Assert.Equal("null", second["VFEE_ArtCreator"]!.InnerText);
        Assert.Null(third["authorName"]);
        Assert.Equal("Three", third["title"]!.InnerText);
        Assert.Null(third["VFEE_ArtCreator"]);
        Assert.Equal(second.Name, ScribeXmlScrubber.TransferDecorationNode(null, true, 1));
        Assert.Equal(3, item.SelectNodes("taleRef")!.Count);
    }

    [Fact]
    public void RepeatedStyleableReadsIndependentPreceptsStylesAndOptionalFlags()
    {
        var item = Owner("""
            <sourcePrecept>null</sourcePrecept><styleDef>Industrial</styleDef>
            <sourcePrecept>Precept_22</sourcePrecept><everSeenByPlayer>True</everSeenByPlayer>
            <other>no</other><styleDef>Unrelated</styleDef>
            """);
        var first = item[ScribeXmlScrubber.TransferDecorationNode(item, false, 0)]!;
        var second = item[ScribeXmlScrubber.TransferDecorationNode(item, false, 1)]!;
        Assert.NotEqual(first.Name, second.Name);
        Assert.Equal("null", first["sourcePrecept"]!.InnerText);
        Assert.Equal("Industrial", first["styleDef"]!.InnerText);
        Assert.Null(first["everSeenByPlayer"]);
        Assert.Equal("Precept_22", second["sourcePrecept"]!.InnerText);
        Assert.Equal("True", second["everSeenByPlayer"]!.InnerText);
        Assert.Null(second["styleDef"]);
        Assert.Equal(second.Name, ScribeXmlScrubber.TransferDecorationNode(null, false, 1));
    }

    [Fact]
    public void DuplicateApparelVerbIdsHaveTemporaryAliasesAndSeparateChargeCounters()
    {
        const string id0 = "CompVerbOwner_Milira_fannypack130555_0";
        const string id1 = "CompVerbOwner_Milira_fannypack130555_1";
        var item = Owner($"""
            <verbTracker><verbs><li><loadID>{id0}</loadID><lastShotTick>10</lastShotTick></li>
              <li><loadID>{id1}</loadID></li></verbs></verbTracker>
            <remainingCharges>5</remainingCharges><replenishInTicks>18</replenishInTicks><targetCharges>5</targetCharges>
            <verbTracker><verbs><li><loadID>{id0}</loadID><lastShotTick>33</lastShotTick></li>
              <li><loadID>{id1}</loadID></li></verbs></verbTracker>
            <remainingCharges>0</remainingCharges><targetCharges>4</targetCharges><other>no</other>
            """);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        string first = ScribeXmlScrubber.TransferComponentNode(item, false, 0);
        string second = ScribeXmlScrubber.TransferComponentNode(item, false, 1);
        ScribeXmlScrubber.AliasRepeatedTransferVerbs(item, first, 0, aliases);
        ScribeXmlScrubber.AliasRepeatedTransferVerbs(item, second, 1, aliases);
        Assert.Equal(2, aliases.Count);
        var a = item[first]!;
        var b = item[second]!;
        Assert.Equal("5", a["remainingCharges"]!.InnerText);
        Assert.Equal("0", b["remainingCharges"]!.InnerText);
        Assert.Equal("18", a["replenishInTicks"]!.InnerText);
        Assert.Null(b["replenishInTicks"]);
        Assert.Equal("4", b["targetCharges"]!.InnerText);
        Assert.Null(b["other"]);
        Assert.Equal("33", b.SelectSingleNode("verbTracker/verbs/li/lastShotTick")!.InnerText);
        string[] LoadIds(XmlNode root) => root.SelectNodes("verbTracker/verbs/li/loadID")!
            .Cast<XmlElement>().Select(x => x.InnerText).ToArray();
        Assert.Equal(new[] { id0, id1, id0, id1 }, LoadIds(item));
        Assert.Equal(new[] { id0, id1 }, LoadIds(a));
        Assert.Equal(4, LoadIds(a).Concat(LoadIds(b)).Distinct().Count());
        Assert.Equal(LoadIds(a), LoadIds(b).Select(x => aliases[x]).ToArray());
    }

    [Fact]
    public void NonCollidingVerbOwnerTypesAndModIdsRemainNative()
    {
        var item = Owner("""
            <verbTracker><verbs><li><loadID>CompVerbOwner_Belt5_0</loadID></li><li><loadID>Mod_1</loadID></li></verbs></verbTracker>
            <verbTracker><verbs><li><loadID>CompEquippable_Belt5_0</loadID></li><li><loadID>Mod_1</loadID></li></verbs></verbTracker>
            """);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        string node = ScribeXmlScrubber.TransferComponentNode(item, false, 1);
        ScribeXmlScrubber.AliasRepeatedTransferVerbs(item, node, 1, aliases);
        Assert.Empty(aliases);
        Assert.Equal(item.SelectSingleNode("verbTracker[2]")!.OuterXml, item[node]!["verbTracker"]!.OuterXml);
    }

    [Theory]
    [InlineData(true, "<RimSphere_Art_0/><taleRef/>")]
    [InlineData(false, "<RimSphere_Style_0/><sourcePrecept>null</sourcePrecept>")]
    [InlineData(true, "<title>orphan</title>")]
    [InlineData(false, "<styleDef>orphan</styleDef>")]
    public void SpoofedOrMissingDecorationNodesFailClosed(bool art, string fields)
    {
        Assert.Throws<InvalidDataException>(() => ScribeXmlScrubber.TransferDecorationNode(Owner(fields), art, 0));
    }
}
