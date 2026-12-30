using System.Xml;
using System.Xml.Linq;
using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ScribeTransferComponentTests
{
    private static XmlElement Owner(string fields)
    {
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml("<li>" + fields + "</li>");
        return doc.DocumentElement!;
    }

    [Fact]
    public void ApparelAndEquipmentReadSeparateVerbsWithoutChangingTheWireFields()
    {
        var owner = Owner("""
            <verbTracker><verbs><li><loadID>CompVerbOwner_Belt42_0</loadID><burstShotsLeft>3</burstShotsLeft></li></verbs></verbTracker>
            <remainingCharges>2</remainingCharges>
            <verbTracker><verbs><li><loadID>CompEquippable_Belt42_0</loadID><burstShotsLeft>1</burstShotsLeft></li></verbs></verbTracker>
            """);
        var originals = owner.SelectNodes("./verbTracker")!.Cast<XmlNode>().Select(e => e.OuterXml).ToArray();
        string one = ScribeXmlScrubber.TransferComponentNode(owner, false, 0);
        string two = ScribeXmlScrubber.TransferComponentNode(owner, false, 1);
        Assert.NotEqual(one, two);
        Assert.Equal(originals[0], owner[one]!["verbTracker"]!.OuterXml);
        Assert.Equal(originals[1], owner[two]!["verbTracker"]!.OuterXml);
        Assert.Equal("2", owner["remainingCharges"]!.InnerText);
        Assert.Equal(originals, owner.SelectNodes("./verbTracker")!.Cast<XmlNode>().Select(e => e.OuterXml).ToArray());
        Assert.Equal(two, ScribeXmlScrubber.TransferComponentNode(null, false, 1));
    }

    [Fact]
    public void RepeatedBiocodingKeepsOptionalFieldsWithTheCorrectPawnReference()
    {
        var owner = Owner("""
            <codedPawn>null</codedPawn>
            <biocoded>True</biocoded>
            <biocodedPawnLabel>Alex</biocodedPawnLabel>
            <codedPawn>Thing_Human17</codedPawn>
            <codedPawn>null</codedPawn>
            """);
        string first = ScribeXmlScrubber.TransferBiocodeNode(owner, 0);
        string second = ScribeXmlScrubber.TransferBiocodeNode(owner, 1);
        string third = ScribeXmlScrubber.TransferBiocodeNode(owner, 2);
        Assert.NotEqual(first, second);
        Assert.Equal("null", owner[first]!["codedPawn"]!.InnerText);
        Assert.Null(owner[first]!["biocoded"]);
        Assert.Equal("True", owner[second]!["biocoded"]!.InnerText);
        Assert.Equal("Alex", owner[second]!["biocodedPawnLabel"]!.InnerText);
        Assert.Equal("Thing_Human17", owner[second]!["codedPawn"]!.InnerText);
        Assert.Equal("null", owner[third]!["codedPawn"]!.InnerText);
        Assert.Null(owner[third]!["biocodedPawnLabel"]);
        Assert.Equal(second, ScribeXmlScrubber.TransferBiocodeNode(null, 1));
        Assert.Throws<InvalidDataException>(() => ScribeXmlScrubber.TransferBiocodeNode(owner, 3));
    }

    [Fact]
    public void TwoExplosivesKeepTheirOwnReferencesAndOmittedValues()
    {
        var owner = Owner("""
            <instigator>null</instigator>
            <thingsIgnoredByExplosion IsNull="True" />
            <wickStarted>True</wickStarted>
            <wickTicksLeft>7</wickTicksLeft>
            <instigator>Thing_Human22</instigator>
            <thingsIgnoredByExplosion><li>Thing_Steel5</li></thingsIgnoredByExplosion>
            <explosiveRadius>4.4</explosiveRadius>
            <extra>untouched</extra>
            """);
        string one = ScribeXmlScrubber.TransferComponentNode(owner, true, 0);
        string two = ScribeXmlScrubber.TransferComponentNode(owner, true, 1);
        Assert.NotEqual(one, two);
        Assert.Equal("null", owner[one]!["instigator"]!.InnerText);
        Assert.Equal("True", owner[one]!["thingsIgnoredByExplosion"]!.GetAttribute("IsNull"));
        Assert.Equal("7", owner[one]!["wickTicksLeft"]!.InnerText);
        Assert.Null(owner[one]!["explosiveRadius"]);
        Assert.Equal("Thing_Human22", owner[two]!["instigator"]!.InnerText);
        Assert.Equal("Thing_Steel5", owner[two]!["thingsIgnoredByExplosion"]!["li"]!.InnerText);
        Assert.Equal("4.4", owner[two]!["explosiveRadius"]!.InnerText);
        Assert.Null(owner[two]!["wickStarted"]);
        Assert.Null(owner[two]!["extra"]);
        Assert.Equal("untouched", owner["extra"]!.InnerText);
        Assert.Equal(one, ScribeXmlScrubber.TransferComponentNode(null, true, 0));
        Assert.Equal(two, ScribeXmlScrubber.TransferComponentNode(null, true, 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UniqueWeaponDefAndNumericDyeRoundTripInEitherOrder(bool dyeFirst)
    {
        const string unique = "<traits><li>Burning</li></traits><color>UniqueWeapon_Fire</color><name>Ember</name>";
        const string dye = "<desiredColor>RGBA(1,0,1,1)</desiredColor><color>RGBA(1,0.5,0,1)</color><colorActive>True</colorActive>";
        var owner = Owner(dyeFirst ? dye + unique : unique + dye);
        string first = ScribeXmlScrubber.TransferWeaponColorNode(owner, !dyeFirst);
        string second = ScribeXmlScrubber.TransferWeaponColorNode(owner, dyeFirst);
        Assert.Equal(dyeFirst ? dye : unique, owner[first]!.InnerXml);
        Assert.Equal(dyeFirst ? unique : dye, owner[second]!.InnerXml);
    }

    [Fact]
    public void InactiveDyeCannotConsumeUniqueColorAndNoDefIsInventedForDyeOnly()
    {
        var weapon = Owner("<color>UniqueWeapon_Fire</color><name>Ember</name>");
        string colorable = ScribeXmlScrubber.TransferWeaponColorNode(weapon, false);
        Assert.Null(weapon[colorable]!["color"]);
        Assert.Null(weapon[colorable]!["colorActive"]);
        string unique = ScribeXmlScrubber.TransferWeaponColorNode(weapon, true);
        Assert.Equal("UniqueWeapon_Fire", weapon[unique]!["color"]!.InnerText);

        var dyed = Owner("<color>(1,0,0)</color><colorActive>True</colorActive>");
        Assert.Null(dyed[ScribeXmlScrubber.TransferWeaponColorNode(dyed, true)]!["color"]);
        Assert.Equal("(1,0,0)", dyed[ScribeXmlScrubber.TransferWeaponColorNode(dyed, false)]!["color"]!.InnerText);
    }

    [Fact]
    public void MissingOrSpoofedComponentFieldsFailRatherThanCopyingAnotherSlot()
    {
        var owner = Owner("<verbTracker IsNull=\"True\"/>");
        Assert.Throws<InvalidDataException>(() => ScribeXmlScrubber.TransferComponentNode(owner, false, 1));
        var spoof = Owner("<RimSphere_Explosive_0/><instigator>null</instigator>");
        Assert.Throws<InvalidDataException>(() => ScribeXmlScrubber.TransferComponentNode(spoof, true, 0));
        Assert.Throws<InvalidDataException>(() => ScribeXmlScrubber.TransferWeaponColorNode(Owner("<RimSphere_UniqueWeapon/>"), true));
    }

    [Fact]
    public void NewThingIdsKeepBothOwnersVerbStateAndExactCrossReferences()
    {
        var doc = XDocument.Parse("""
            <items>
              <li><def>Belt</def><id>Belt71</id>
                <verbTracker><verbs><li><loadID>CompVerbOwner_Belt71_0</loadID><state>Bursting</state></li></verbs></verbTracker>
                <verbTracker><verbs>
                  <li><loadID>CompEquippable_Belt71_1_Smash</loadID><burstShotsLeft>9</burstShotsLeft></li>
                  <li><loadID>Foreign_Belt71_1</loadID></li>
                </verbs></verbTracker>
              </li>
              <li><target>Thing_Belt71</target><verb>Verb_CompVerbOwner_Belt71_0</verb>
                <other>Verb_CompEquippable_Belt71_1_Smash</other>
                <unrelated>Thing_Belt710</unrelated><extra>Verb_CompVerbOwner_Belt710_0</extra>
              </li>
            </items>
            """);
        var refs = new Dictionary<string, string>();
        var belt = doc.Root!.Element("li")!;
        ScribeXmlScrubber.ReassignTransferItem(belt, 83, refs);
        ScribeXmlScrubber.RemapTransferReferences(doc, refs);
        Assert.Equal("Belt83", belt.Element("id")!.Value);
        Assert.Equal(["CompVerbOwner_Belt83_0", "CompEquippable_Belt83_1_Smash", "Foreign_Belt71_1"],
            belt.Descendants("loadID").Select(e => e.Value).ToArray());
        Assert.Equal("Bursting", belt.Descendants("state").Single().Value);
        Assert.Equal("9", belt.Descendants("burstShotsLeft").Single().Value);
        Assert.Equal("Thing_Belt83", doc.Descendants("target").Single().Value);
        Assert.Equal("Verb_CompVerbOwner_Belt83_0", doc.Descendants("verb").Single().Value);
        Assert.Equal("Verb_CompEquippable_Belt83_1_Smash", doc.Descendants("other").Single().Value);
        Assert.Equal("Thing_Belt710", doc.Descendants("unrelated").Single().Value);
        Assert.Equal("Verb_CompVerbOwner_Belt710_0", doc.Descendants("extra").Single().Value);
    }

    [Fact]
    public void PreviousDeliveryWithStaleVerbNumberCanBeTransferredAgain()
    {
        var item = XElement.Parse("""
            <li><def>Gun2</def><id>Gun243</id>
              <verbTracker><verbs><li><loadID>CompEquippable_Gun237_0</loadID></li></verbs></verbTracker>
            </li>
            """);
        var refs = new Dictionary<string, string>();
        ScribeXmlScrubber.ReassignTransferItem(item, 84, refs);
        Assert.Equal("84", item.Element("id")!.Value);
        Assert.Equal("Thing_Gun284", refs["Thing_Gun243"]);
        Assert.Equal("CompEquippable_Gun284_0", item.Descendants("loadID").Single().Value);
    }
}
