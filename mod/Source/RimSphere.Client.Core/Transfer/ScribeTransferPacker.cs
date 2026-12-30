using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using HarmonyLib;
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
    [ThreadStatic] private static bool _readingTransfer;
    [ThreadStatic] private static Dictionary<string, string>? _transferVerbAliases;

    // Scribe registers all loaded objects before it calls ExposeData again.
    // Restore native IDs at that point so VerbTracker can match the original
    // verbs instead of replacing them and losing charges or cooldowns.
    [HarmonyPatch(typeof(VerbTracker), nameof(VerbTracker.ExposeData))]
    private static class RestoreTransferVerbIds
    {
        private static void Prefix(List<Verb>? ___verbs)
        {
            if (!_readingTransfer || _transferVerbAliases is not { Count: > 0 } aliases ||
                Scribe.mode != LoadSaveMode.ResolvingCrossRefs || ___verbs == null) return;
            foreach (var verb in ___verbs)
                if (verb?.loadID is { } id && aliases.Remove(id, out var native))
                    verb.loadID = native;
        }
    }

    // Only while decoding a RimSphere payload. Both apparel and equipment
    // serialize a verbTracker directly on the item. Multiple explosives also
    // register references at identical paths. Give each occurrence the same
    // unique Scribe path during LoadingVars and ResolvingCrossRefs.
    [HarmonyPatch]
    private static class TransferComponentPaths
    {
        private static Type? _ancotReloadable;

        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(CompEquippable), nameof(ThingComp.PostExposeData));
            yield return AccessTools.DeclaredMethod(typeof(CompApparelVerbOwner), nameof(ThingComp.PostExposeData));
            yield return AccessTools.DeclaredMethod(typeof(CompApparelVerbOwner_Charged), nameof(ThingComp.PostExposeData));
            yield return AccessTools.DeclaredMethod(typeof(CompArt), nameof(ThingComp.PostExposeData));
            yield return AccessTools.DeclaredMethod(typeof(CompStyleable), nameof(ThingComp.PostExposeData));
            var custom = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.FullName?.StartsWith("AncotLibrary,", StringComparison.Ordinal) == true)
                ?.GetType("AncotLibrary.CompApparelReloadable_Custom", throwOnError: false);
            if (custom != null && typeof(CompApparelVerbOwner_Charged).IsAssignableFrom(custom) &&
                custom.GetMethod(nameof(ThingComp.PostExposeData), Type.EmptyTypes) is { } method &&
                method.DeclaringType == custom)
            {
                _ancotReloadable = custom;
                yield return method;
            }
            yield return AccessTools.DeclaredMethod(typeof(CompExplosive), nameof(ThingComp.PostExposeData));
            yield return AccessTools.DeclaredMethod(typeof(CompBiocodable), nameof(ThingComp.PostExposeData));
            yield return AccessTools.DeclaredMethod(typeof(CompColorable), nameof(ThingComp.PostExposeData));
            yield return AccessTools.DeclaredMethod(typeof(CompUniqueWeapon), nameof(ThingComp.PostExposeData));
        }

        private static void Prefix(ThingComp __instance, System.Reflection.MethodBase __originalMethod, out bool __state)
        {
            __state = false;
            if (!_readingTransfer || Scribe.mode is not (LoadSaveMode.LoadingVars or LoadSaveMode.ResolvingCrossRefs) ||
                __instance.parent?.AllComps is not { Count: > 1 } comps) return;
            if (__instance is CompUniqueWeapon or CompColorable)
            {
                // Both are pure values/defs, so no second lookup in Resolve.
                if (Scribe.mode != LoadSaveMode.LoadingVars) return;
                bool unique = __instance is CompUniqueWeapon;
                if (unique ? !comps.Any(c => c is CompColorable) : !comps.Any(c => c is CompUniqueWeapon)) return;
                string colorNode = ScribeXmlScrubber.TransferWeaponColorNode(Scribe.loader.curXmlParent, unique);
                if (!Scribe.EnterNode(colorNode)) throw new InvalidDataException($"Cannot read transfer component {colorNode}.");
                __state = true;
                return;
            }
            // The derived class serializes charge counters after calling base.
            // Open one view around that whole call, never nest the base view.
            if (__instance is CompApparelVerbOwner_Charged)
            {
                Type? outer = _ancotReloadable?.IsInstanceOfType(__instance) == true
                    ? _ancotReloadable : typeof(CompApparelVerbOwner_Charged);
                if (__originalMethod.DeclaringType != outer) return;
            }
            bool explosive = __instance is CompExplosive;
            bool biocode = __instance is CompBiocodable;
            bool art = __instance is CompArt;
            bool style = __instance is CompStyleable;
            int slot = -1, count = 0;
            foreach (var comp in comps)
            {
                if (art ? comp is not CompArt : style ? comp is not CompStyleable :
                    biocode ? comp is not CompBiocodable :
                    explosive ? comp is not CompExplosive : comp is not (CompEquippable or CompApparelVerbOwner)) continue;
                if (ReferenceEquals(comp, __instance)) slot = count;
                count++;
            }
            if (count < 2 || slot < 0) return;
            var parent = Scribe.mode == LoadSaveMode.LoadingVars ? Scribe.loader.curXmlParent : null;
            string node = art || style ? ScribeXmlScrubber.TransferDecorationNode(parent, art, slot)
                : biocode ? ScribeXmlScrubber.TransferBiocodeNode(parent, slot)
                : ScribeXmlScrubber.TransferComponentNode(parent, explosive, slot);
            if (slot > 0 && parent != null && __instance is CompEquippable or CompApparelVerbOwner)
                ScribeXmlScrubber.AliasRepeatedTransferVerbs(parent, node, slot,
                    _transferVerbAliases ??= new(StringComparer.Ordinal));
            if (!Scribe.EnterNode(node)) throw new InvalidDataException($"Cannot read transfer component {node}.");
            __state = true;
        }

        private static void Finalizer(bool __state)
        {
            if (__state) Scribe.ExitNode();
        }
    }

    // During a live transfer the game stays in Playing. Food is constructed before
    // Scribe reconnects addictions to their pawn and chemical needs. Use the same
    // maximum as a normal save load until those references are available.
    [HarmonyPatch(typeof(Need_Food), nameof(Need_Food.MaxLevel), MethodType.Getter)]
    private static class LoadingFoodMaximum
    {
        private static bool Prefix(Pawn ___pawn, ref float __result)
        {
            if (!_readingTransfer || Scribe.mode != LoadSaveMode.LoadingVars ||
                Current.ProgramState != ProgramState.Playing || ___pawn.Spawned)
                return true;

            __result = ___pawn.BodySize * ___pawn.ageTracker.CurLifeStage.foodMaxFactor;
            return false;
        }
    }

    public static byte[] PackReplicaPawns(List<Pawn> pawns, bool includeRecords = false)
    {
        if (pawns == null || pawns.Count == 0 || Scribe.mode != LoadSaveMode.Inactive)
            return Array.Empty<byte>();

        string xml = SerializeToScrubbedXml(pawns, isPawnPayload: true, replica: true, includeRecords: includeRecords);
        return CompressBrotli(Encoding.UTF8.GetBytes(xml));
    }

    public static List<Pawn> UnpackReplicaPawns(byte[] compressedPayload, Faction assignFaction)
    {
        if (compressedPayload == null || compressedPayload.Length == 0 || Scribe.mode != LoadSaveMode.Inactive)
            return new List<Pawn>();

        // Each list slot corresponds to one remote ThingId. Never shift a later colonist
        // into a missing slot if a mod couldn't deserialize a pawn.
        string xml = Encoding.UTF8.GetString(DecompressBrotli(compressedPayload));
        xml = AssignFreshPawnIds(xml, assignFaction, out var localPawnIds);
        List<Pawn> pawns;
        bool prevUnpack = Replica.ReplicaPawnRegistration.UnpackingReplicaPawns;
        Replica.ReplicaPawnRegistration.UnpackingReplicaPawns = true;
        try { pawns = DeserializeFromXml<Pawn>(xml, preserveSlots: true); }
        finally { Replica.ReplicaPawnRegistration.UnpackingReplicaPawns = prevUnpack; }
        for (int i = 0; i < pawns.Count; i++)
        {
            Pawn pawn = pawns[i];
            if (pawn == null) continue;
            try
            {
                if (i >= localPawnIds.Length || pawn.thingIDNumber != localPawnIds[i])
                    throw new InvalidDataException(RimText.Get("人物载入后的本地编号不匹配。"));
                if (assignFaction != null && pawn.Faction != assignFaction)
                    pawn.SetFactionDirect(assignFaction);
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
            // Stats such as MaxNutrition can be requested before Spawn. The first
            // adult stage lookup has no previous stage and is not a birthday.
            if (pawn.RaceProps?.Humanlike == true && pawn.Faction == Faction.OfPlayer)
                using (Replica.ReplicaPawnRegistration.SuppressInitialAdultLoad(pawn))
                    WarmLifeStage(pawn, "REPLICA");
        }
        return pawns;
    }

    private static void WarmLifeStage(Pawn pawn, string channel)
    {
        try { _ = pawn.ageTracker?.CurLifeStageIndex; }
        catch (Exception ex) { RimSphereLog.Warn(channel, $"传输人物 {pawn.LabelShortCap} 预热年龄阶段失败：{ex.Message}"); }
    }

    // Thing.GetHashCode() uses thingIDNumber. Loading a pawn can already put it
    // in the game's portrait atlas, before Scribe.loader.FinalizeLoading returns.
    // Set its final ID before loading, never re-key an existing pawn in place.
    private static string AssignFreshPawnIds(string xml, Faction? assignFaction, out int[] localIds)
    {
        var doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        var slots = doc.Root?.Element("items")?.Elements("li").ToArray()
            ?? throw new InvalidDataException(RimText.Get("镜像人物列表缺失。"));
        localIds = new int[slots.Length];
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        string? assignFactionId = assignFaction?.GetUniqueLoadID();
        for (int i = 0; i < slots.Length; i++)
        {
            var slot = slots[i];
            var def = slot.Element("def")?.Value.Trim();
            if (string.IsNullOrEmpty(def)) continue; // Keep null slots in place.
            // Pre-inject faction before DeserializeFromXml so faction-gated mod ExposeData hooks
            // (e.g. WantsAndQuirks / Character Development) see pawn.IsColonist == true.
            if (!string.IsNullOrEmpty(assignFactionId))
            {
                var facEl = slot.Element("faction");
                string cur = facEl?.Value.Trim() ?? string.Empty;
                if (facEl == null || cur.Length == 0 || cur == "null")
                    slot.SetElementValue("faction", assignFactionId);
            }
            string? previous = slot.Element("id")?.Value.Trim();
            int id = localIds[i] = Find.UniqueIDsManager.GetNextThingID();
            string number = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // ThingID's setter parses all trailing digits, including a digit
            // at the end of a modded race's defName. Its getter adds the def.
            slot.SetElementValue("id", char.IsDigit(def[^1]) ? number : def + number);
            if (!string.IsNullOrEmpty(previous))
                ScribeXmlScrubber.RegisterTransferOwner(slot, previous, def + number, references);

            // A transferred pawn lives in a different save. Re-key its owned objects
            // before Scribe registers them or resolves references such as gene overrides.
            var ids = Find.UniqueIDsManager;
            void Reassign(IEnumerable<XElement>? entries, string tag, string prefix, Func<int> next)
            {
                if (entries == null) return;
                foreach (var entry in entries)
                {
                    if (entry.Element("def") == null) continue;
                    string? old = entry.Element(tag)?.Value.Trim();
                    var replacement = next().ToString(System.Globalization.CultureInfo.InvariantCulture);
                    entry.SetElementValue(tag, replacement);
                    if (!string.IsNullOrEmpty(old))
                        references.TryAdd(prefix + old, prefix + replacement);
                }
            }
            foreach (var collection in new[] { "endogenes", "xenogenes" })
                Reassign(slot.Element("genes")?.Element(collection)?.Elements("li"), "loadID", "Gene_", ids.GetNextGeneID);
            Reassign(slot.Element("healthTracker")?.Element("hediffSet")?.Element("hediffs")?.Elements("li"),
                "loadID", "Hediff_", ids.GetNextHediffID);
            Reassign(slot.Element("abilities")?.Element("abilities")?.Elements("li"), "Id", "Ability_", ids.GetNextAbilityID);
            foreach (var container in new[] { slot.Element("equipment")?.Element("equipment"),
                         slot.Element("apparel")?.Element("wornApparel"), slot.Element("inventory")?.Element("innerContainer") })
            {
                if (container?.Element("innerList") is not { } list) continue;
                foreach (var item in list.Elements("li"))
                {
                    if (string.IsNullOrWhiteSpace(item.Element("def")?.Value)) continue;
                    ScribeXmlScrubber.ReassignTransferItem(item, ids.GetNextThingID(), references);
                }
            }
        }
        // A social thought about an absent pawn cannot bind to a local pawn
        // with the same number. Keep thoughts about people travelling together.
        foreach (var memory in slots.SelectMany(s => s.Descendants("otherPawn"))
                     .Where(n => n.Parent?.Name == "li" && n.Parent.Parent?.Name == "memories" &&
                                 n.Value.StartsWith("Thing_", StringComparison.Ordinal) &&
                                 !references.ContainsKey(n.Value)).ToList())
            memory.Parent!.Remove();
        ScribeXmlScrubber.PruneAbsentRomancePartners(slots, references);
        ScribeXmlScrubber.RemapTransferReferences(doc, references);
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    // Reconnect pawn trackers after deserialization.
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
        string unitWord = hasAnimal ? RimText.Get("个单位") : RimText.Get("人");
        summary = names.Count <= 3
            ? string.Join("、", names)
            : string.Format(RimText.Get("{0} 等 {1} {2}"), string.Join("、", names.Take(3)), names.Count, unitWord);

        string xml = SerializeToScrubbedXml(pawns, isPawnPayload: true);
        return CompressBrotli(Encoding.UTF8.GetBytes(xml));
    }

    // Resolve cross-references across the transferred group.
    public static List<Pawn> UnpackPawns(byte[] compressedPayload, Faction assignFaction)
    {
        if (compressedPayload == null || compressedPayload.Length == 0)
            return new List<Pawn>();
        if (Scribe.mode != LoadSaveMode.Inactive)
            throw new InvalidOperationException("Scribe is currently busy.");

        string xml = Encoding.UTF8.GetString(DecompressBrotli(compressedPayload));
        xml = AssignFreshPawnIds(xml, assignFaction: null, out int[] localPawnIds);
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

                WarmLifeStage(pawn, "TRANSFER");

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

    // The general transfer scrubber deliberately strips the guest tracker and all
    // world faction references. Permanent sales need a portable role, independent
    // of faction IDs, without replaying arrest, enslavement or recruitment events.
    private enum ExchangeRole : byte { Colonist, Prisoner, Slave, Animal }

    private static ExchangeRole RoleOf(Pawn p) => p.IsPrisonerOfColony ? ExchangeRole.Prisoner :
        p.IsSlaveOfColony ? ExchangeRole.Slave : p.RaceProps.Animal ? ExchangeRole.Animal : ExchangeRole.Colonist;

    internal static string RoleLabel(Pawn p) => RoleOf(p) switch
    {
        ExchangeRole.Prisoner => RimText.Get("囚犯"),
        ExchangeRole.Slave => RimText.Get("奴隶"),
        ExchangeRole.Animal => RimText.Get("动物"),
        _ => RimText.Get("殖民者")
    };

    // RimWorld prices a pawn separately from the contents of its trackers.
    // A transfer includes all of them, so they must count towards the server limit.
    internal static int ExchangeValue(Thing lot)
    {
        static double Value(Thing item) => (double)item.MarketValue * item.stackCount;
        double total = Value(lot);
        if (lot is Pawn pawn)
        {
            if (pawn.equipment != null) total += pawn.equipment.AllEquipmentListForReading.Sum(Value);
            if (pawn.apparel != null) total += pawn.apparel.WornApparel.Sum(Value);
            if (pawn.inventory != null) total += pawn.inventory.innerContainer.Sum(Value);
        }
        return double.IsFinite(total) && total >= 0 && total < int.MaxValue
            ? (int)Math.Ceiling(total) : int.MaxValue;
    }

    public static byte[] PackExchangePawn(Pawn pawn, out int marketValue, out string summary)
    {
        if (Scribe.mode != LoadSaveMode.Inactive || pawn.Dead) throw new InvalidOperationException(RimText.Get("当前无法转让该角色。"));
        byte[] data = PackPawns([pawn], out _, out _);
        marketValue = ExchangeValue(pawn);
        summary = string.Format(RimText.Get("【{0}】{1} · {2} · {3} 岁"), RoleLabel(pawn), pawn.LabelShortCap, pawn.kindDef.label, pawn.ageTracker.AgeBiologicalYears);
        using var w = new BinaryPackWriter();
        w.WriteByte(1);
        w.WriteByte((byte)RoleOf(pawn));
        w.WriteString((pawn.IsSlaveOfColony ? pawn.guest?.SlaveFaction : pawn.Faction)?.def.defName ?? "");
        w.WriteSingle(pawn.guest?.resistance ?? -1f);
        w.WriteSingle(pawn.guest?.will ?? -1f);
        w.WriteBool(pawn.guest?.Recruitable ?? false);
        w.WriteSingle(pawn.needs?.TryGetNeed<Need_Suppression>()?.CurLevel ?? -1f);
        w.WriteBytes(data);
        return w.ToArray();
    }

    public static Pawn UnpackExchangePawn(byte[] payload, string uid)
    {
        var reader = new BinaryPackReader(payload);
        if (reader.ReadByte() != 1 || string.IsNullOrWhiteSpace(uid))
            throw new InvalidDataException(RimText.Get("无法识别该角色交易。"));
        ExchangeRole role = (ExchangeRole)reader.ReadByte();
        string factionDef = reader.ReadString();
        float resistance = reader.ReadSingle(), will = reader.ReadSingle();
        bool recruitable = reader.ReadBool();
        float suppression = reader.ReadSingle();
        byte[] body = reader.ReadBytes();
        if (reader.Remaining != 0 || !Enum.IsDefined(role) || !float.IsFinite(resistance) ||
            !float.IsFinite(will) || !float.IsFinite(suppression) || (role == ExchangeRole.Slave && !ModsConfig.IdeologyActive))
            throw new InvalidDataException(RimText.Get("无法在本局恢复转让角色的身份。"));

        Faction? origin = Find.FactionManager.AllFactionsListForReading.FirstOrDefault(
            f => !f.IsPlayer && f.def.humanlikeFaction && f.def.defName == factionDef);
        var pawns = UnpackPawns(body, role == ExchangeRole.Prisoner ? origin! : Faction.OfPlayer);
        if (pawns.Count != 1 || pawns[0].Dead || (role == ExchangeRole.Animal ?
                !pawns[0].RaceProps.Animal : !pawns[0].RaceProps.Humanlike))
            throw new InvalidDataException(RimText.Get("转让角色载入不完整。"));
        Pawn p = pawns[0];
        Replica.ReplicaHostility.ApplyPawnFaction(null, p, role == ExchangeRole.Prisoner ? origin : Faction.OfPlayer,
            isPrisoner: role == ExchangeRole.Prisoner, isSlave: role == ExchangeRole.Slave);
        if (role is ExchangeRole.Prisoner or ExchangeRole.Slave)
        {
            p.guest.resistance = resistance;
            p.guest.will = will;
            p.guest.Recruitable = recruitable;
            if (role == ExchangeRole.Slave)
            {
                AccessTools.Field(typeof(Pawn_GuestTracker), "slaveFactionInt").SetValue(p.guest, origin);
                AccessTools.Field(typeof(Pawn_GuestTracker), "everEnslaved").SetValue(p.guest, true);
            }
            PawnComponentsUtility.AddAndRemoveDynamicComponents(p);
            p.needs?.AddOrRemoveNeedsAsAppropriate();
            if (suppression is >= 0f and <= 1f && p.needs?.TryGetNeed<Need_Suppression>() is { } need)
                need.CurLevel = suppression;
        }
        if (RoleOf(p) != role) throw new InvalidDataException(RimText.Get("转让角色身份还原失败。"));
        ExchangeLedger.Bind(p, uid);
        return p;
    }

    public static byte[] PackItems(List<Thing> items, out int totalMarketValue, out string summary)
    {
        if (Scribe.mode != LoadSaveMode.Inactive || items.Count == 0 ||
            items.Any(t => t == null || t.Destroyed || t is Pawn || t.stackCount <= 0))
            throw new InvalidOperationException(RimText.Get("物资清单无效。人员或动物需要单独转让或派遣。"));
        totalMarketValue = 0;
        var labels = new List<string>();
        foreach (var t in items)
        {
            totalMarketValue = checked(totalMarketValue + ExchangeValue(t));
            labels.Add(t.LabelCap);
        }
        summary = labels.Count <= 3
            ? string.Join("、", labels)
            : string.Format(RimText.Get("{0} 等 {1} 项"), string.Join("、", labels.Take(3)), labels.Count);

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
        bool assignedBeforeLoad = xml.Contains("<verbTracker", StringComparison.Ordinal) ||
                                  xml.Contains("<learnedAbilities", StringComparison.Ordinal);
        if (assignedBeforeLoad)
        {
            var doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
            var slots = doc.Root?.Element("items")?.Elements("li")
                ?? throw new InvalidDataException(RimText.Get("物资包缺少清单。"));
            var references = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in slots)
                ScribeXmlScrubber.ReassignTransferItem(item, Find.UniqueIDsManager.GetNextThingID(), references);
            ScribeXmlScrubber.RemapTransferReferences(doc, references);
            xml = doc.ToString(SaveOptions.DisableFormatting);
        }
        List<Thing> items = DeserializeFromXml<Thing>(xml, preserveSlots: true);
        if (items.Count == 0 || items.Any(t => t == null || t.def == null || t.Destroyed || t is Pawn || t.stackCount <= 0))
            throw new InvalidDataException(RimText.Get("物资包不完整，未签收。"));
        foreach (var item in items)
        {
            if (!assignedBeforeLoad) item.thingIDNumber = Find.UniqueIDsManager.GetNextThingID();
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

    private static string SerializeToScrubbedXml<T>(List<T> items, bool isPawnPayload, bool replica = false, bool includeRecords = false) where T : IExposable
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
            IEnumerable<string>? keepNodes = includeRecords ? new[] { "records" } : null;
            return ScribeXmlScrubber.Scrub(rawXml, isPawnPayload, scrubNodes, keepNodes);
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
            bool previous = _readingTransfer;
            var previousAliases = _transferVerbAliases;
            try
            {
                _readingTransfer = true;
                _transferVerbAliases = null;
                Scribe_Collections.Look(ref list, "items", LookMode.Deep);
            }
            finally
            {
                try { Scribe.loader.FinalizeLoading(); }
                finally
                {
                    _transferVerbAliases = previousAliases;
                    _readingTransfer = previous;
                }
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
