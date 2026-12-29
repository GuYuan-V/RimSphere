using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimSphere.Client.Transfer;

/// <summary>
/// High multi-mod compatibility serializer built on RimWorld 1.7's native Scribe engine
/// paired with ScribeXmlScrubber and Brotli compression.
/// Preserves mod Genes, HediffComps, Abilities, Gear, Quality, Styles, and ThingComps.
/// </summary>
public static class ScribeTransferPacker
{
    public static byte[] PackReplicaPawns(List<Pawn> pawns)
    {
        if (pawns == null || pawns.Count == 0 || Scribe.mode != LoadSaveMode.Inactive)
            return Array.Empty<byte>();

        string xml = SerializeToScrubbedXml(pawns, isPawnPayload: true, replica: true);
        return CompressBrotli(Encoding.UTF8.GetBytes(xml));
    }

    public static List<Pawn> UnpackReplicaPawns(byte[] compressedPayload, Faction assignFaction)
    {
        if (compressedPayload == null || compressedPayload.Length == 0 || Scribe.mode != LoadSaveMode.Inactive)
            return new List<Pawn>();

        // Each list slot corresponds to one remote ThingId. Never shift a later colonist
        // into a missing slot if a mod couldn't deserialize a pawn.
        string xml = Encoding.UTF8.GetString(DecompressBrotli(compressedPayload));
        xml = AssignFreshPawnIds(xml, out var localPawnIds);
        List<Pawn> pawns = DeserializeFromXml<Pawn>(xml, preserveSlots: true);
        for (int i = 0; i < pawns.Count; i++)
        {
            Pawn pawn = pawns[i];
            if (pawn == null) continue;
            try
            {
                if (i >= localPawnIds.Length || pawn.thingIDNumber != localPawnIds[i])
                    throw new InvalidDataException("人物载入后的本地编号不匹配。");
                var ids = Find.UniqueIDsManager;
                if (assignFaction != null && pawn.Faction != assignFaction)
                    pawn.SetFactionDirect(assignFaction);
                pawn.equipment?.AllEquipmentListForReading?.ForEach(eq => eq.thingIDNumber = ids.GetNextThingID());
                pawn.apparel?.WornApparel?.ForEach(ap => ap.thingIDNumber = ids.GetNextThingID());
                if (pawn.inventory?.innerContainer != null)
                    foreach (Thing item in pawn.inventory.innerContainer)
                        item.thingIDNumber = ids.GetNextThingID();
            }
            catch (Exception ex)
            {
                // A foreign ID may alias a real thing in this game. Only this slot must
                // use its compact look if we cannot allocate local IDs safely.
                pawns[i] = null!;
                RimSphereLog.Warn("REPLICA", $"镜像人物槽位 {i} 无法分配本地编号或派系，使用轻量外观：{ex}");
                continue;
            }

            RestorePawnTrackers(pawn, "REPLICA");
            // Initialize the renderer and portraits only after the replica has a map,
            // a position, and the spawn-only trackers required by modded race drawers.
        }
        return pawns;
    }

    // Thing.GetHashCode() uses thingIDNumber. Loading a pawn can already put it
    // in the game's portrait atlas, before Scribe.loader.FinalizeLoading returns.
    // Set its final ID before loading, never re-key an existing pawn in place.
    private static string AssignFreshPawnIds(string xml, out int[] localIds)
    {
        var doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        var slots = doc.Root?.Element("items")?.Elements("li").ToArray()
            ?? throw new InvalidDataException("镜像人物列表缺失。");
        localIds = new int[slots.Length];
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < slots.Length; i++)
        {
            var slot = slots[i];
            var def = slot.Element("def")?.Value.Trim();
            if (string.IsNullOrEmpty(def)) continue; // Keep null slots in place.
            string? previous = slot.Element("id")?.Value.Trim();
            int id = localIds[i] = Find.UniqueIDsManager.GetNextThingID();
            string number = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // ThingID's setter parses all trailing digits, including a digit
            // at the end of a modded race's defName. Its getter adds the def.
            slot.SetElementValue("id", char.IsDigit(def[^1]) ? number : def + number);
            if (!string.IsNullOrEmpty(previous))
                references.TryAdd("Thing_" + previous, "Thing_" + def + number);
        }
        // Scribe references and verb load IDs may point at another list member.
        // Only remap complete IDs, never e.g. Human1 inside Human10.
        foreach (var leaf in doc.Descendants().Where(e => !e.HasElements))
        {
            string text = leaf.Value;
            int start = text.StartsWith("Verb_Thing_", StringComparison.Ordinal) ? "Verb_".Length : 0;
            if (!text.AsSpan(start).StartsWith("Thing_", StringComparison.Ordinal)) continue;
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
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    private static void RestorePawnTrackers(Pawn pawn, string logTag)
    {
        // CreateInitialComponents also re-evaluates needs and dynamic components.
        // On an unspawned Scribe pawn, mod hooks in that pass can fail before the map
        // exists. Restore only missing local trackers, leaving skills, gear, genes,
        // health, story, needs and race-specific components exactly as loaded.
        void Ensure<T>(ref T? tracker, Func<Pawn, T> create) where T : class
        {
            if (tracker != null) return;
            try { tracker = create(pawn); }
            catch (Exception ex)
            {
                RimSphereLog.Warn(logTag, $"人物 {pawn.thingIDNumber} 补齐 {typeof(T).Name} 失败，保留原人物：{ex}");
            }
        }

        // Core trackers shared by all pawns (humanlikes, animals, mechanoids).
        Ensure(ref pawn.records, static p => new Pawn_RecordsTracker(p));
        Ensure(ref pawn.carryTracker, static p => new Pawn_CarryTracker(p));
        Ensure(ref pawn.mindState, static p => new Pawn_MindState(p));
        Ensure(ref pawn.ownership, static p => new Pawn_Ownership(p));
        Ensure(ref pawn.thinker, static p => new Pawn_Thinker(p));
        Ensure(ref pawn.jobs, static p => new Pawn_JobTracker(p));
        Ensure(ref pawn.stances, static p => new Pawn_StanceTracker(p));
        Ensure(ref pawn.pather, static p => new Pawn_PathFollower(p));
        Ensure(ref pawn.rotationTracker, static p => new Pawn_RotationTracker(p));
        Ensure(ref pawn.relations, static p => new Pawn_RelationsTracker(p));
        Ensure(ref pawn.inventory, static p => new Pawn_InventoryTracker(p));
        Ensure(ref pawn.playerSettings, static p => new Pawn_PlayerSettings(p));
        Ensure(ref pawn.caller, static p => new Pawn_CallTracker(p));
        Ensure(ref pawn.roping, static p => new Pawn_RopeTracker(p));
        Ensure(ref pawn.filth, static p => new Pawn_FilthTracker(p));
        Ensure(ref pawn.needs, static p => new Pawn_NeedsTracker(p));

        // Humanlike-only trackers (avoid attaching humanlike components to animals/mechs).
        if (pawn.RaceProps?.Humanlike == true)
        {
            Ensure(ref pawn.guest, static p => new Pawn_GuestTracker(p));
            Ensure(ref pawn.guilt, static p => new Pawn_GuiltTracker(p));
            Ensure(ref pawn.royalty, static p => new Pawn_RoyaltyTracker(p));
            Ensure(ref pawn.ideo, static p => new Pawn_IdeoTracker(p));
            Ensure(ref pawn.surroundings, static p => new Pawn_SurroundingsTracker(p));
            Ensure(ref pawn.inventoryStock, static p => new Pawn_InventoryStockTracker(p));
            Ensure(ref pawn.apparel, static p => new Pawn_ApparelTracker(p));
            Ensure(ref pawn.equipment, static p => new Pawn_EquipmentTracker(p));
            Ensure(ref pawn.skills, static p => new Pawn_SkillTracker(p));
            Ensure(ref pawn.workSettings, static p => new Pawn_WorkSettings(p));
            Ensure(ref pawn.drafter, static p => new Pawn_DraftController(p));
            Ensure(ref pawn.foodRestriction, static p => new Pawn_FoodRestrictionTracker(p));
            Ensure(ref pawn.outfits, static p => new Pawn_OutfitTracker(p));
            Ensure(ref pawn.drugs, static p => new Pawn_DrugPolicyTracker(p));
            Ensure(ref pawn.timetable, static p => new Pawn_TimetableTracker(p));
            Ensure(ref pawn.reading, static p => new Pawn_ReadingTracker(p));
            Ensure(ref pawn.connections, static p => new Pawn_ConnectionsTracker(p));
            Ensure(ref pawn.interactions, static p => new Pawn_InteractionsTracker(p));
            Ensure(ref pawn.style, static p => new Pawn_StyleTracker(p));
            Ensure(ref pawn.styleObserver, static p => new Pawn_StyleObserverTracker(p));
        }

        if (pawn.RaceProps?.Animal == true)
        {
            Ensure(ref pawn.training, static p => new Pawn_TrainingTracker(p));
        }

        if (pawn.needs?.AllNeeds is { } allNeeds && allNeeds.RemoveAll(static n => n == null) > 0)
        {
            try { pawn.needs.BindDirectNeedFields(); }
            catch (Exception ex) { RimSphereLog.Warn(logTag, $"人物 {pawn.thingIDNumber} 清理空需求后重绑失败：{ex.Message}"); }
        }
    }

    public static byte[] PackPawns(List<Pawn> pawns, out int totalMarketValue, out string summary)
    {
        totalMarketValue = 0;
        var names = new List<string>();
        bool hasAnimal = false;
        foreach (var p in pawns)
        {
            if (p == null) continue;
            if (p.RaceProps?.Animal == true) hasAnimal = true;
            totalMarketValue += (int)p.MarketValue;
            names.Add(p.LabelShortCap ?? p.Name?.ToStringShort ?? "Colonist");
        }
        string unitWord = hasAnimal ? "个单位" : "人";
        summary = names.Count <= 3
            ? string.Join("、", names)
            : $"{string.Join("、", names.Take(3))} 等 {names.Count} {unitWord}";

        string xml = SerializeToScrubbedXml(pawns, isPawnPayload: true);
        return CompressBrotli(Encoding.UTF8.GetBytes(xml));
    }

    public static List<Pawn> UnpackPawns(byte[] compressedPayload, Faction assignFaction)
    {
        if (compressedPayload == null || compressedPayload.Length == 0)
            return new List<Pawn>();
        if (Scribe.mode != LoadSaveMode.Inactive)
            throw new InvalidOperationException("Scribe is currently busy.");

        string xml = Encoding.UTF8.GetString(DecompressBrotli(compressedPayload));
        xml = AssignFreshPawnIds(xml, out int[] localPawnIds);
        List<Pawn> rawPawns = DeserializeFromXml<Pawn>(xml, preserveSlots: true);
        var pawns = new List<Pawn>(rawPawns.Count);
        var ids = Find.UniqueIDsManager;

        for (int i = 0; i < rawPawns.Count; i++)
        {
            Pawn pawn = rawPawns[i];
            if (pawn == null) continue;
            pawns.Add(pawn);

            try
            {
                if (i >= localPawnIds.Length || pawn.thingIDNumber != localPawnIds[i])
                    pawn.thingIDNumber = ids.GetNextThingID();
                if (assignFaction != null && pawn.Faction != assignFaction)
                    pawn.SetFactionDirect(assignFaction);
                pawn.equipment?.AllEquipmentListForReading?.ForEach(eq => eq.thingIDNumber = ids.GetNextThingID());
                pawn.apparel?.WornApparel?.ForEach(ap => ap.thingIDNumber = ids.GetNextThingID());
                if (pawn.inventory?.innerContainer != null)
                    foreach (Thing item in pawn.inventory.innerContainer)
                        item.thingIDNumber = ids.GetNextThingID();
            }
            catch (Exception ex)
            {
                RimSphereLog.Warn("TRANSFER", $"传输人物 {pawn.LabelShortCap} 分配本地编号或派系警告：{ex.Message}");
            }

            RestorePawnTrackers(pawn, "TRANSFER");

            using (Replica.ReplicaPawnRegistration.SuppressInitialAdultLoad(pawn))
            {
                try
                {
                    if (ModsConfig.IdeologyActive && pawn.RaceProps?.Humanlike == true && pawn.ideo != null && pawn.ideo.Ideo == null)
                    {
                        Ideo? targetIdeo = assignFaction?.ideos?.PrimaryIdeo
                            ?? Find.IdeoManager?.IdeosListForReading?.FirstOrDefault();
                        if (targetIdeo != null) pawn.ideo.SetIdeo(targetIdeo);
                    }
                }
                catch (Exception ex)
                {
                    RimSphereLog.Warn("TRANSFER", $"传输人物 {pawn.LabelShortCap} 初始化文化失败：{ex.Message}");
                }

                try { _ = pawn.ageTracker?.CurLifeStageIndex; }
                catch (Exception ex) { RimSphereLog.Warn("TRANSFER", $"传输人物 {pawn.LabelShortCap} 预热年龄阶段失败：{ex.Message}"); }

                try
                {
                    if (assignFaction == Faction.OfPlayer && pawn.RaceProps?.Humanlike == true)
                        pawn.workSettings?.EnableAndInitializeIfNotAlreadyInitialized();
                }
                catch (Exception ex) { RimSphereLog.Warn("TRANSFER", $"传输人物 {pawn.LabelShortCap} 初始化工作设置失败：{ex.Message}"); }

                try { pawn.needs?.AddOrRemoveNeedsAsAppropriate(); }
                catch (Exception ex) { RimSphereLog.Warn("TRANSFER", $"传输人物 {pawn.LabelShortCap} 刷新需求列表失败：{ex.Message}"); }

                try { pawn.Drawer?.renderer?.SetAllGraphicsDirty(); }
                catch (Exception ex) { RimSphereLog.Warn("TRANSFER", $"传输人物 {pawn.LabelShortCap} 刷新渲染状态失败：{ex.Message}"); }
            }
        }

        return pawns;
    }

    public static byte[] PackItems(List<Thing> items, out int totalMarketValue, out string summary)
    {
        totalMarketValue = 0;
        var labels = new List<string>();
        foreach (var t in items)
        {
            if (t == null) continue;
            totalMarketValue += (int)(t.MarketValue * t.stackCount);
            labels.Add(t.LabelCap);
        }
        summary = labels.Count <= 3
            ? string.Join("、", labels)
            : $"{string.Join("、", labels.Take(3))} 等 {labels.Count} 项";

        string xml = SerializeToScrubbedXml(items, isPawnPayload: false);
        return CompressBrotli(Encoding.UTF8.GetBytes(xml));
    }

    public static List<Thing> UnpackItems(byte[] payload)
    {
        // Fast path for server-issued silver payouts ("SILVER:<amount>").
        if (payload.Length is > 7 and < 32)
        {
            string asText = Encoding.UTF8.GetString(payload);
            if (asText.StartsWith("SILVER:", StringComparison.Ordinal) &&
                int.TryParse(asText["SILVER:".Length..], out int silverAmount) &&
                silverAmount > 0)
            {
                return MakeSilverStacks(silverAmount);
            }
        }

        string xml = Encoding.UTF8.GetString(DecompressBrotli(payload));
        List<Thing> items = DeserializeFromXml<Thing>(xml);
        foreach (var item in items)
        {
            if (item == null) continue;
            item.thingIDNumber = Find.UniqueIDsManager.GetNextThingID();
            if (item.def.CanHaveFaction && item.Faction == null)
                item.SetFactionDirect(Faction.OfPlayer);
        }
        return items;
    }

    public static List<Thing> MakeSilverStacks(int amount)
    {
        var stacks = new List<Thing>();
        int remaining = amount;
        int maxStack = ThingDefOf.Silver.stackLimit;
        while (remaining > 0)
        {
            int take = Math.Min(remaining, maxStack);
            Thing silver = ThingMaker.MakeThing(ThingDefOf.Silver);
            silver.stackCount = take;
            stacks.Add(silver);
            remaining -= take;
        }
        return stacks;
    }

    private static string SerializeToScrubbedXml<T>(List<T> items, bool isPawnPayload, bool replica = false) where T : IExposable
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"rimsphere_pack_{Guid.NewGuid():N}.xml");
        try
        {
            Scribe.saver.InitSaving(tempPath, "RimSphereTransfer");
            try
            {
                List<T> copy = items.ToList();
                Scribe_Collections.Look(ref copy, "items", LookMode.Deep);
            }
            finally
            {
                Scribe.saver.FinalizeSaving();
            }

            string rawXml = File.ReadAllText(tempPath, Encoding.UTF8);
            IEnumerable<string>? scrubNodes = RimSphereMod.Compat?.PawnTransferScrubNodes;
            if (isPawnPayload)
            {
                // 1.7 saves relations/surroundings under these names. Verb targets can
                // point at a host-only corpse or other thing missing from the payload.
                scrubNodes = (scrubNodes ?? Array.Empty<string>()).Concat(new[] { "social", "treeSightings", "currentTarget" });
            }
            return ScribeXmlScrubber.Scrub(rawXml, isPawnPayload, scrubNodes);
        }
        catch
        {
            Scribe.ForceStop();
            throw;
        }
        finally
        {
            TryDeleteTemp(tempPath);
        }
    }

    private static List<T> DeserializeFromXml<T>(string xml, bool preserveSlots = false) where T : IExposable
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"rimsphere_unpack_{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempPath, xml, Encoding.UTF8);
            Scribe.loader.InitLoading(tempPath);
            List<T>? list = null;
            try
            {
                Scribe_Collections.Look(ref list, "items", LookMode.Deep);
            }
            finally
            {
                Scribe.loader.FinalizeLoading();
            }

            if (preserveSlots) return list ?? new List<T>();
            return list?.Where(x => x != null).ToList() ?? new List<T>();
        }
        catch
        {
            Scribe.ForceStop();
            throw;
        }
        finally
        {
            TryDeleteTemp(tempPath);
        }
    }

    private static byte[] CompressBrotli(byte[] raw)
    {
        using var ms = new MemoryStream(raw.Length / 2);
        using (var bs = new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            bs.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    private static byte[] DecompressBrotli(byte[] data)
    {
        using var input = new MemoryStream(data, writable: false);
        using var bs = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        bs.CopyTo(output);
        return output.ToArray();
    }

    private static void TryDeleteTemp(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }
}
