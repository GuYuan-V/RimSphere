using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace RimSphere.Protocol;

public static partial class ScribeXmlScrubber
{
    // Biocodable writes its required reference last. Use each codedPawn as
    // the end marker, as the two preceding values are omitted when default.
    public static string TransferBiocodeNode(XmlNode? owner, int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        string name = "RimSphere_Biocode_" + slot.ToString(CultureInfo.InvariantCulture);
        if (owner == null) return name;
        if (owner[name] != null) throw new InvalidDataException($"Duplicate transfer component node {name}.");
        var view = owner.OwnerDocument!.CreateElement(name);
        int index = 0;
        foreach (XmlNode node in owner.ChildNodes)
        {
            if (node is not XmlElement field || field.Name is not ("biocoded" or "biocodedPawnLabel" or "codedPawn"))
                continue;
            if (index == slot) view.AppendChild(field.CloneNode(true));
            if (field.Name == "codedPawn" && index++ == slot)
            {
                owner.AppendChild(view);
                return name;
            }
        }
        throw new InvalidDataException($"Missing codedPawn at slot {slot}.");
    }

    public static void RegisterTransferOwner(XElement owner, string previous, string fresh,
        Dictionary<string, string> references)
    {
        references.TryAdd("Thing_" + previous, "Thing_" + fresh);

        // VEF.Abilities.Ability builds its key from the definition and the
        // complete holder key. A prefix-only Thing_ remap misses both the
        // verb's back-reference and currentlyCasting. Trust only definitions
        // actually present on this holder, not arbitrary strings from a mod.
        foreach (var ability in owner.Elements("learnedAbilities").Elements("li"))
        {
            if (ability.Element("def")?.Value.Trim() is not { Length: > 0 } def) continue;
            string prefix = "Ability_" + def + "_Thing_";
            references.TryAdd(prefix + previous, prefix + fresh);
            references.TryAdd(prefix + previous + "_Verb", prefix + fresh + "_Verb");
        }

        // Terrain melee verbs use ThingID without the normal Thing_ prefix.
        // Preserve the exact tool and maneuver suffix when the pawn changes ID.
        var terrain = owner.Element("meleeVerbs")?.Element("terrainVerbs")?.Element("tracker");
        if (terrain == null) return;
        string oldPrefix = "TerrainVerbs_" + previous + "_";
        foreach (var load in terrain.Elements("verbs").Elements("li").Elements("loadID"))
        {
            string old = load.Value;
            if (!old.StartsWith(oldPrefix, StringComparison.Ordinal) || old.Length == oldPrefix.Length) continue;
            load.Value = "TerrainVerbs_" + fresh + "_" + old[oldPrefix.Length..];
            references.TryAdd("Verb_" + old, "Verb_" + load.Value);
        }
    }

    // VerbTracker matches the serialized loadID to the current gear's ThingID
    // during ResolveAllCrossReferences. Changing only the item ID makes the
    // game silently recreate the verb, losing any serialized state.
    public static void ReassignTransferItem(XElement item, int id, Dictionary<string, string> references)
    {
        if (item.Element("def")?.Value.Trim() is not { Length: > 0 } name)
            throw new InvalidDataException("Missing transfer item definition.");
        string? previous = item.Element("id")?.Value.Trim();
        string number = id.ToString(CultureInfo.InvariantCulture);
        string fresh = name + number;
        item.SetElementValue("id", char.IsDigit(name[^1]) ? number : fresh);
        if (!string.IsNullOrEmpty(previous)) RegisterTransferOwner(item, previous, fresh, references);
        foreach (var load in item.Elements("verbTracker").Elements("verbs").Elements("li").Elements("loadID"))
        {
            string old = load.Value;
            string prefix;
            if (old.StartsWith("CompVerbOwner_", StringComparison.Ordinal)) prefix = "CompVerbOwner_";
            else if (old.StartsWith("CompEquippable_", StringComparison.Ordinal)) prefix = "CompEquippable_";
            else continue;
            // Earlier item deliveries could already have a new ThingID but
            // keep the old owner number in their tracker. Trust only a local
            // tracker, exact def and numeric owner followed by the verb suffix.
            if (!old.AsSpan(prefix.Length).StartsWith(name, StringComparison.Ordinal)) continue;
            int start = prefix.Length + name.Length;
            int end = start;
            while (end < old.Length && char.IsAsciiDigit(old[end])) end++;
            if (end == start || end >= old.Length - 1 || old[end] != '_') continue;
            load.Value = prefix + fresh + old[end..];
            references.TryAdd("Verb_" + old, "Verb_" + load.Value);
        }
    }

    // Romance On The Rim stores absent partners in a list and a dictionary.
    // Scribe resolves each before PostLoadInit. Check the complete old-ID map
    // before remapping, including partners in later slots of the same payload.
    public static void PruneAbsentRomancePartners(XElement[] slots, IReadOnlyDictionary<string, string> references)
    {
        bool OutsidePayload(XElement entry) =>
            !entry.HasElements && entry.Value is { Length: > 7 } id &&
            id.StartsWith("Thing_", StringComparison.Ordinal) && char.IsAsciiDigit(id[^1]) &&
            !references.ContainsKey(id);

        foreach (var need in slots.Elements("needs").Elements("needs").Elements("li"))
        {
            if ((string?)need.Attribute("Class") != "RomanceOnTheRim.Need_Romance") continue;
            var ticks = need.Element("separateTick");
            if (ticks is { HasElements: true })
            {
                var keys = ticks.Element("keys")?.Elements("li").ToArray();
                var values = ticks.Element("values")?.Elements("li").ToArray();
                // Don't guess about malformed or changed formats. A tick follows
                // its own key index, independent of the separatedPawns order.
                if (keys == null || values == null || keys.Length != values.Length) continue;
                for (int i = 0; i < keys.Length; i++)
                {
                    if (!OutsidePayload(keys[i])) continue;
                    keys[i].Remove();
                    values[i].Remove();
                }
            }
            need.Element("separatedPawns")?.Elements("li").Where(OutsidePayload).Remove();
        }
    }

    public static void RemapTransferReferences(XDocument doc, Dictionary<string, string> references)
    {
        // Remap complete IDs, never e.g. Human1 inside Human10.
        foreach (var leaf in doc.Descendants().Where(e => !e.HasElements))
        {
            string text = leaf.Value;
            int start = text.StartsWith("Verb_", StringComparison.Ordinal) ? "Verb_".Length : 0;
            if (start > 0 && references.TryGetValue(text, out string? verb))
            {
                leaf.Value = verb;
                continue;
            }
            var field = text.AsSpan(start);
            if (!field.StartsWith("Thing_", StringComparison.Ordinal) && !field.StartsWith("Gene_", StringComparison.Ordinal) &&
                !field.StartsWith("Hediff_", StringComparison.Ordinal) && !field.StartsWith("Ability_", StringComparison.Ordinal)) continue;
            string value = text[start..];
            if (references.TryGetValue(value, out string? replacement))
                leaf.Value = text[..start] + replacement;
            else
                foreach (var pair in references)
                    if (value.Length > pair.Key.Length && value[pair.Key.Length] == '_' &&
                        value.StartsWith(pair.Key, StringComparison.Ordinal))
                    {
                        leaf.Value = text[..start] + pair.Value + value[pair.Key.Length..];
                        break;
                    }
        }
    }

    // CompUniqueWeapon stores a ColorDef name, whereas CompColorable stores
    // a numeric RGB(A) tuple under the same key, only when dye is active.
    // Don't depend on the component order or assume both colors were written.
    public static string TransferWeaponColorNode(XmlNode owner, bool unique)
    {
        string name = unique ? "RimSphere_UniqueWeapon" : "RimSphere_Colorable";
        if (owner[name] != null) throw new InvalidDataException($"Duplicate transfer component node {name}.");
        var view = owner.OwnerDocument!.CreateElement(name);
        foreach (XmlNode node in owner.ChildNodes)
        {
            if (node is not XmlElement field) continue;
            bool include = field.Name switch
            {
                "color" => unique != field.InnerText.Contains(','),
                "traits" or "name" => unique,
                "desiredColor" or "colorActive" => !unique,
                _ => false
            };
            if (include) view.AppendChild(field.CloneNode(true));
        }
        owner.AppendChild(view);
        return name;
    }

    // Art always writes taleRef, including when null. Style always writes
    // sourcePrecept. Use these as anchors; every other field is optional.
    public static string TransferDecorationNode(XmlNode? owner, bool art, int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        string name = (art ? "RimSphere_Art_" : "RimSphere_Style_") + slot.ToString(CultureInfo.InvariantCulture);
        if (owner == null) return name;
        if (owner[name] != null) throw new InvalidDataException($"Duplicate transfer component node {name}.");
        string anchor = art ? "taleRef" : "sourcePrecept";
        var fields = owner.ChildNodes.OfType<XmlElement>().ToArray();
        int index = 0;
        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i].Name != anchor || index++ != slot) continue;
            int first = i, last = i;
            if (art)
            {
                if (first > 0 && fields[first - 1].Name == "title") first--;
                if (first > 0 && fields[first - 1].Name == "authorName") first--;
                // Vanilla Factions Expanded - Empire appends a creator reference.
                if (last + 1 < fields.Length && fields[last + 1].Name == "VFEE_ArtCreator") last++;
            }
            else
            {
                if (last + 1 < fields.Length && fields[last + 1].Name == "styleDef") last++;
                if (last + 1 < fields.Length && fields[last + 1].Name == "everSeenByPlayer") last++;
            }
            var view = owner.OwnerDocument!.CreateElement(name);
            for (int j = first; j <= last; j++) view.AppendChild(fields[j].CloneNode(true));
            owner.AppendChild(view);
            return name;
        }
        throw new InvalidDataException($"Missing {anchor} at slot {slot}.");
    }

    // Two apparel comps on one thing can generate identical native verb IDs.
    // Only the second copy needs an alias during Scribe directory registration.
    // External references still target the first, unambiguous native ID.
    public static void AliasRepeatedTransferVerbs(XmlNode owner, string node, int slot,
        Dictionary<string, string> aliases)
    {
        if (slot <= 0) return;
        var view = owner[node] ?? throw new InvalidDataException($"Missing transfer component node {node}.");
        var previous = owner.ChildNodes.OfType<XmlElement>().Where(x => x.Name == "verbTracker").Take(slot)
            .SelectMany(x => x.SelectNodes("verbs/li/loadID")!.OfType<XmlElement>())
            .Select(x => x.InnerText).ToHashSet(StringComparer.Ordinal);
        foreach (XmlElement id in view.SelectNodes("verbTracker/verbs/li/loadID")!)
        {
            string native = id.InnerText;
            if (!previous.Contains(native) || !(native.StartsWith("CompVerbOwner_", StringComparison.Ordinal) ||
                native.StartsWith("CompEquippable_", StringComparison.Ordinal))) continue;
            string temporary = "RimSphereSlot" + slot.ToString(CultureInfo.InvariantCulture) + "_" + native;
            aliases.Add(temporary, native);
            id.InnerText = temporary;
        }
    }

    // Scribe saves ThingComp fields as siblings. Reading by name always
    // returns the first sibling, even when several components wrote the same
    // field. Build a private view for the component currently being loaded.
    // The raw transfer and the original siblings are never rewritten.
    public static string TransferComponentNode(XmlNode? owner, bool explosive, int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        string name = (explosive ? "RimSphere_Explosive_" : "RimSphere_VerbOwner_")
            + slot.ToString(CultureInfo.InvariantCulture);
        // ResolvingCrossRefs has a path but no XML cursor.
        if (owner == null) return name;
        if (owner[name] != null) throw new InvalidDataException($"Duplicate transfer component node {name}.");

        var view = owner.OwnerDocument!.CreateElement(name);
        string start = explosive ? "instigator" : "verbTracker";
        int ordinal = -1;
        foreach (XmlNode node in owner.ChildNodes)
        {
            if (node is not XmlElement field) continue;
            // CompExplosive always writes instigator, even when null. Other
            // scalar fields are optional, so never match them by index alone.
            if (field.Name == start && ++ordinal > slot) break;
            if (ordinal != slot) continue;
            if (explosive && field.Name is not ("instigator" or "thingsIgnoredByExplosion" or
                "wickStarted" or "wickTicksLeft" or "destroyedThroughDetonation" or
                "countdownTicksLeft" or "explosiveRadius")) break;
            if (!explosive && field.Name is not ("verbTracker" or "remainingCharges" or
                "replenishInTicks" or "targetCharges")) break;
            view.AppendChild(field.CloneNode(true));
        }
        if (!view.HasChildNodes)
            throw new InvalidDataException($"Missing transfer component field {start} at slot {slot}.");
        owner.AppendChild(view);
        return name;
    }
}
