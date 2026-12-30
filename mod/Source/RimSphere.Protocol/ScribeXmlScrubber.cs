using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RimSphere.Protocol;

/// <summary>
/// Cross-save XML sanitizer for RimWorld Scribe payloads.
/// Preserves multi-mod content (genes, mod Hediffs/implants, abilities, gear, ThingComps, quality/styles)
/// while stripping world/map-local object pointers that would fail to resolve in another player's save.
/// </summary>
public static partial class ScribeXmlScrubber
{
    private static readonly HashSet<string> PawnUnsafeDirectChildren = new(StringComparer.OrdinalIgnoreCase)
    {
        "map",
        "pos",
        "faction",
        "lord",
        "ownership",
        "guest",
        "guilt",
        "royalty",
        "relations",
        "ideo",
        "records",
        "jobs",
        "pather",
        "stances",
        "mindState",
        "carryTracker",
        "thinker",
        "connections",
        "caller",
        "roping",
        "drafter",
        "surroundings",
        "playerSettings",
        "timetable",
        "outfits",
        "drugs",
        "foodRestriction",
        "reading",
        "abilitiesCooldownCache"
    };

    private static readonly HashSet<string> ItemUnsafeDirectChildren = new(StringComparer.OrdinalIgnoreCase)
    {
        "map",
        "pos",
        "faction",
        "ownership",
        "holder",
        "questTags"
    };

    [GeneratedRegex(@"^(Faction|Map|Lord|WorldObject|Ideo|Area|Zone|Bill|Quest|Precept|TradeShip)_-?\d+$", RegexOptions.Compiled)]
    private static partial Regex StaleWorldRefPattern();

    public static string Scrub(string rawXml, bool isPawnPayload, IEnumerable<string>? extraScrubNodes = null, IEnumerable<string>? keepNodes = null)
    {
        if (string.IsNullOrWhiteSpace(rawXml)) return string.Empty;

        XDocument doc = XDocument.Parse(rawXml, LoadOptions.None);
        XElement? root = doc.Root;
        if (root == null) return rawXml;

        HashSet<string>? customNodes = extraScrubNodes != null
            ? new HashSet<string>(extraScrubNodes, StringComparer.OrdinalIgnoreCase)
            : null;
        HashSet<string>? keepSet = keepNodes != null
            ? new HashSet<string>(keepNodes, StringComparer.OrdinalIgnoreCase)
            : null;

        // Scribe_Collections writes <items><li>...</li></items> under document root.
        XElement? itemsNode = root.Element("items");
        IEnumerable<XElement> targets = itemsNode != null ? itemsNode.Elements("li") : new[] { root };

        var unsafeSet = isPawnPayload ? PawnUnsafeDirectChildren : ItemUnsafeDirectChildren;

        foreach (XElement entity in targets)
        {
            foreach (XElement child in entity.Elements().ToList())
            {
                string name = child.Name.LocalName;
                if (keepSet != null && keepSet.Contains(name))
                    continue;
                if (unsafeSet.Contains(name) || (customNodes != null && customNodes.Contains(name)))
                {
                    child.Remove();
                }
            }

            // Strip any deeply nested stale cross-save world/faction/map reference leaves (e.g. inside mod comps/hediffs).
            foreach (XElement leaf in entity.Descendants().Where(e => !e.HasElements).ToList())
            {
                if (customNodes != null && customNodes.Contains(leaf.Name.LocalName))
                {
                    leaf.Remove();
                    continue;
                }

                string val = leaf.Value.Trim();
                if (val.Length > 0 && StaleWorldRefPattern().IsMatch(val))
                {
                    if (leaf.Name.LocalName == "li")
                        leaf.Remove();
                    else
                        leaf.SetValue("null");
                }
            }
        }

        return doc.ToString(SaveOptions.DisableFormatting);
    }
}
