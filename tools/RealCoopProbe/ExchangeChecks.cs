using HarmonyLib;
using RimSphere.Client.Transfer;
using RimSphere.Protocol;
using RimWorld;
using System.Xml.Linq;
using Verse;
using Client = RimSphere.Client.RimSphereRuntime;

namespace RimSphereLab;

internal static partial class Trial
{
    private static Pawn ExchangeFixture(Map map, string role)
    {
        Faction side = role is "SLAVE" or "PRISONER"
            ? Find.FactionManager.AllFactions.FirstOrDefault(f => f.def.humanlikeFaction && !f.Hidden && f.HostileTo(Faction.OfPlayer)) ?? Faction.OfPirates
            : Faction.OfPlayer;
        PawnKindDef kind = role == "ANIMAL" ? DefDatabase<PawnKindDef>.GetNamed("Muffalo") : PawnKindDefOf.Drifter;
        var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, side,
            PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        var origin = map.mapPawns.FreeColonistsSpawned.First().Position;
        var cell = GenRadial.RadialCellsAround(origin, 30, false).First(c =>
            c.InBounds(map) && !c.Fogged(map) && c.Standable(map) && c.GetThingList(map).Count == 0);
        GenSpawn.Spawn(p, cell, map);
        if (role is "PRISONER" or "SLAVE")
        {
            p.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
            p.guest.will = 3.75f;
            p.guest.resistance = 11.5f;
            p.guest.Recruitable = true;
            if (role == "SLAVE")
            {
                p.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Slave);
                p.needs.TryGetNeed<Need_Suppression>().CurLevel = .375f;
            }
        }
        if (role == "COLONIST")
        {
            var weapon = (ThingWithComps)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("MeleeWeapon_Knife"), ThingDefOf.Steel);
            weapon.TryGetComp<CompQuality>()?.SetQuality(QualityCategory.Excellent, ArtGenerationContext.Colony);
            p.equipment.DestroyAllEquipment();
            p.equipment.AddEquipment(weapon);
            var medicine = ThingMaker.MakeThing(ThingDefOf.MedicineIndustrial);
            medicine.stackCount = 3;
            if (!p.inventory.innerContainer.TryAdd(medicine, true)) throw new Exception("fixture inventory");
            var wound = HediffMaker.MakeHediff(GunshotDef, p, p.RaceProps.body.corePart);
            wound.Severity = 4f;
            p.health.AddHediff(wound);
        }
        return p;
    }

    private static Building_OrbitalTradeBeacon? exchangeBeacon;
    private static ExchangeOfferDto? staleOffer;
    private static int exchangeSilver, exchangeMeds, exchangeIndex;
    private static string exchangeUid = "", exchangeOffer = "";
    private static readonly Dictionary<string,string> receipts = new();
    private static Map? exchangeReload;
    private static HashSet<string>? exchangeBaseline;
    private static Pawn? exchangeBondHolder;
    private static readonly List<(int Keeper, int Subject, PawnRelationDef Relation)> sellerTies = [];

    // Look at the serialized references before LoadGame can prune them.
    // Never accept a broken relation just because it predates the first sale.
    private static HashSet<string> CaptureExchangeRelations(string name, bool? pending = null, Pawn? returned = null)
    {
        var path = Path.GetFullPath(GenFilePaths.FilePathForSavedGame(name));
        if (!Path.GetDirectoryName(path)!.Equals(Path.GetFullPath(Path.Combine(folder, "Saves")),
                StringComparison.OrdinalIgnoreCase) || File.Exists(path))
            throw new InvalidOperationException("Non-isolated or existing exchange save target");
        GameDataSaveLoader.SaveGame(name);
        var doc = XDocument.Load(path);
        if (pending.HasValue)
        {
            var ledger = doc.Descendants("li").Single(e => (string?)e.Attribute("Class") == typeof(ExchangeLedger).FullName);
            if (!string.IsNullOrEmpty((string?)ledger.Element("pending")) != pending.Value)
                throw new InvalidDataException("Unexpected seller pending state in " + name);
        }
        var ids = doc.Descendants("id").Select(e => "Thing_" + e.Value).ToHashSet(StringComparer.Ordinal);
        var missing = new HashSet<string>(StringComparer.Ordinal);
        int checkedLinks = 0;
        foreach (var rel in doc.Descendants("directRelations").Elements("li"))
        {
            string? target = rel.Element("otherPawn")?.Value;
            if (target == null || !target.StartsWith("Thing_", StringComparison.Ordinal)) continue;
            checkedLinks++;
            if (ids.Contains(target)) continue;
            var from = rel.Ancestors().Select(e => e.Element("id")?.Value).FirstOrDefault(id => id != null);
            missing.Add($"{from}/{rel.Element("def")?.Value}/{target}");
        }
        Log($"EXCHANGE_LINKS {name} checked={checkedLinks} missing={missing.Count}");
        if (missing.Count > 0) Log("EXCHANGE_BROKEN_RELATIONS " + string.Join(",", missing.Take(5)));
        if (returned != null)
        {
            var holder = exchangeBondHolder ?? throw new InvalidDataException("No original bond holder");
            var bond = PawnRelationDefOf.Bond;
            bool SavedBond(Pawn from, Pawn to) => doc.Descendants("directRelations").Elements("li").Count(rel =>
                (string?)rel.Element("def") == bond.defName && (string?)rel.Element("otherPawn") == to.GetUniqueLoadID() &&
                rel.Ancestors().Select(e => (string?)e.Element("id")).FirstOrDefault(id => id != null) == from.ThingID) == 1;
            if (!holder.relations.DirectRelationExists(bond, returned) || !returned.relations.DirectRelationExists(bond, holder) ||
                !SavedBond(holder, returned) || !SavedBond(returned, holder))
                throw new InvalidDataException("Cancelled animal lost its two-way bond");
        }
        return missing;
    }

    private static void CaptureSellerRelations(string role, string phase, Pawn? returned = null)
    {
        var after = CaptureExchangeRelations($"RSL-Seller-{role}-{phase}", phase == "Pending", returned);
        if (exchangeBaseline == null || after.Except(exchangeBaseline).Any())
            throw new InvalidDataException($"New missing pawn references on seller {role} {phase}");
        Log($"EXCHANGE_SELLER_LINKS {role} {phase} newMissing=0 bondRestored={returned != null}");
    }

    private static void VerifyReceiptReload(Map loaded)
    {
        if (owner)
        {
            if (Seen("exchange-seller-verified")) return;
            if (sellerTies.Count != 2) throw new InvalidDataException("Missing seller samples");
            foreach (var (keeper, subject, relation) in sellerTies)
            {
                var source = loaded.mapPawns.AllPawnsSpawned.Single(p => p.thingIDNumber == keeper);
                var target = source.relations.DirectRelations.Single(r => r.def == relation &&
                    r.otherPawn?.thingIDNumber == subject).otherPawn;
                if (!target.relations.DirectRelationExists(relation, source) ||
                    target.Spawned != (relation == PawnRelationDefOf.Bond) ||
                    loaded.mapPawns.AllPawnsSpawned.Count(p => p.thingIDNumber == subject) !=
                        (relation == PawnRelationDefOf.Bond ? 1 : 0))
                    throw new InvalidDataException("Seller lost or duplicated " + relation.defName);
            }
            Log("EXCHANGE_SELLER_RELOAD Bond returned; ExLover linked off-map");
            Advance("exchange-seller-verified");
            return;
        }
        if (!Seen("exchange-seller-verified")) return;
        foreach (var receipt in receipts)
        {
            var person = loaded.mapPawns.AllPawnsSpawned.Single(p => ExchangeLedger.PawnUid(p) == receipt.Value);
            bool correct = receipt.Key switch
            {
                "PRISONER" => person.IsPrisonerOfColony,
                "SLAVE" => person.IsSlaveOfColony,
                "COLONIST" => person.IsFreeNonSlaveColonist && person.equipment.Primary?.def.defName == "MeleeWeapon_Knife" &&
                    person.health.hediffSet.hediffs.Any(h => h.def == GunshotDef),
                _ => false
            };
            if (!correct) throw new InvalidDataException("lost " + receipt.Key + " on reload");
        }
        if (receipts.Count != (ModsConfig.IdeologyActive ? 3 : 2) || Silver(loaded) != exchangeSilver ||
            Medicine(loaded) != exchangeMeds + 7)
            throw new InvalidDataException("exchange inventory after reload");
        Log($"EXCHANGE_RELOAD roles={receipts.Count} silver={Silver(loaded)} medicine={Medicine(loaded)}");
        Finish("completed");
    }
    private static readonly string[] ExchangeCases = ["REJECT", "CANCEL", "ANIMAL", "RESALE", "COLONIST", "PRISONER", "ITEMS", "SLAVE"];

    // Round-trip just this game's ledger using native Scribe in the isolated probe folder.
    // Re-send the stored bytes with their original nonce before the first reply is consumed.
    private static void ReplayPending(string tag, Pawn? sold = null)
    {
        ExchangeLedger current = Current.Game.GetComponent<ExchangeLedger>();
        var saved = new ExchangeLedger(Current.Game);
        string path = Path.Combine(folder, "ledger-" + tag + ".xml");
        try
        {
            Scribe.saver.InitSaving(path, "Ledger");
            current.ExposeData();
            Scribe.saver.FinalizeSaving();
            Scribe.loader.InitLoading(path);
            saved.ExposeData();
            Scribe.loader.FinalizeLoading();
        }
        finally { if (Scribe.mode != LoadSaveMode.Inactive) Scribe.ForceStop(); }
        var type = typeof(ExchangeLedger);
        foreach (var key in new[] { "_request", "_homeId", "_owner", "_endpoint" })
        {
            var field = AccessTools.Field(type, key);
            if (!Equals(field.GetValue(current), field.GetValue(saved))) throw new Exception("ledger " + key);
        }
        if (sold != null)
        {
            var ids = (Dictionary<int, string>)AccessTools.Field(type, "_uids").GetValue(saved)!;
            if (ids[sold.thingIDNumber] != exchangeUid) throw new Exception("resale uid not saved");
        }
        // The object references were only in memory before a load. Force the serialized refund path.
        if (tag == "REJECT") AccessTools.Field(type, "_originals").SetValue(current, null);
        var request = (IPacket)AccessTools.Method(type, "ReadRequest").Invoke(saved, null)!;
        if (!Client.Transport.Send(request)) throw new Exception("resend " + tag);
        Log("EXCHANGE_SCRIBE_REPLAY " + tag);
    }

    // Follow an offer through settlement.
    private static void CheckExchange(Map map, long elapsed)
    {
        if (elapsed > 122000)
            throw new Exception($"exchange timeout case={exchangeIndex} step={stage} silver={Silver(map)} meds={Medicine(map)}");
        if (elapsed < 750) return;
        Resume();
        string peer = Client.Players.FirstOrDefault(p => p.Online && p.PlayerId != Client.LocalPlayerId)?.PlayerId ?? "";
        if (peer == "" || !Client.Settlements.Any(s => s.OwnerPlayerId == peer)) return;
        if (exchangeBeacon == null)
        {
            exchangeBaseline = CaptureExchangeRelations(owner ? "RSL-Seller-Before" : "RSL-Exchange-Before");
            var origin = map.mapPawns.FreeColonistsSpawned.First().Position;
            var cell = GenRadial.RadialCellsAround(origin, 35, false).First(c =>
                c.InBounds(map) && !c.Fogged(map) && c.Standable(map) && c.GetThingList(map).Count == 0);
            exchangeBeacon = (Building_OrbitalTradeBeacon)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("OrbitalTradeBeacon"));
            exchangeBeacon.SetFactionDirect(Faction.OfPlayer);
            GenSpawn.Spawn(exchangeBeacon, cell, map);
            exchangeBeacon.GetComp<CompPowerTrader>().PowerOn = true;
            if (!owner) SpawnByBeacon(ThingDefOf.Silver, 211);
            exchangeSilver = Silver(map);
            exchangeMeds = Medicine(map);
            Log($"EXCHANGE_READY silver={exchangeSilver} medicine={exchangeMeds}");
            return;
        }
        if (!exchangeBeacon.GetComp<CompPowerTrader>().PowerOn)
            exchangeBeacon.GetComp<CompPowerTrader>().PowerOn = true;
        Thing SpawnByBeacon(ThingDef def, int quantity)
        {
            var c = exchangeBeacon!.TradeableCells.First(x => x.Standable(map) && x.GetThingList(map).Count == 0);
            var item = ThingMaker.MakeThing(def);
            item.stackCount = quantity;
            GenSpawn.Spawn(item, c, map);
            item.SetForbidden(false);
            if (!TradeUtility.AllLaunchableThingsForTrade(map).Contains(item)) throw new Exception("beacon coverage");
            return item;
        }

        if (exchangeIndex >= ExchangeCases.Length || (!ModsConfig.IdeologyActive && ExchangeCases[exchangeIndex] == "SLAVE"))
        {
            if (owner)
            {
                if (Medicine(map) != exchangeMeds + 7) throw new Exception("seller rejection refund count");
                if (!Seen("exchange-owner-finished"))
                {
                    exchangeReload = map;
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                    CaptureSellerRelations("Final", "Complete");
                    Advance("exchange-owner-finished");
                    Client.Disconnect("reload seller");
                    GameDataSaveLoader.CheckVersionAndLoadGame("RSL-Seller-Final-Complete");
                }
            }
            else if (Seen("exchange-owner-finished"))
            {
                exchangeReload = map;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                var after = CaptureExchangeRelations("RSL-Exchange");
                if (exchangeBaseline == null || after.Except(exchangeBaseline).Any())
                    throw new InvalidDataException("New missing pawn references during exchange");
                if (exchangeBaseline.Count != 0)
                    throw new InvalidDataException("Missing pawn references in initial buyer map");
                Client.Disconnect("reload buyer");
                GameDataSaveLoader.CheckVersionAndLoadGame("RSL-Exchange");
            }
            return;
        }
        string role = ExchangeCases[exchangeIndex];
        string tag = "exchange-" + role;
        if (role == "REJECT")
        {
            if (owner)
            {
                if (stage == 0)
                {
                    Thing failed = SpawnByBeacon(ThingDefOf.MedicineIndustrial, 7);
                    if (!PawnTransferService.PostExchangeOfferFromBeacon([failed], 17, "missing_player_8d67aa5b") || failed.Spawned)
                        throw new Exception("rejection fixture");
                    ReplayPending("REJECT");
                    Advance(tag + "-submitted");
                }
                if (stage == 1 && Medicine(map) == exchangeMeds + 7)
                {
                    Log($"EXCHANGE_REFUNDED medicine={Medicine(map)} added=7");
                    Advance(tag + "-refunded");
                }
                if (!Seen(tag + "-verified")) return;
            }
            else
            {
                if (!Seen(tag + "-refunded")) return;
                if (Client.ExchangeOffers.Any(o => o.TargetPlayerId == "missing_player_8d67aa5b"))
                    throw new Exception("private listing leaked");
                Advance(tag + "-verified");
            }
            exchangeIndex++;
            stage = 0;
            return;
        }
        bool cancel = role == "CANCEL";
        bool resale = role == "RESALE";
        bool selling = resale ? !owner : owner;
        int price = role switch { "COLONIST" => 39, "ITEMS" => 11, "CANCEL" => 17, _ => 0 };
        bool isPublic = role is "ITEMS" or "CANCEL";
        string target = isPublic ? "" : (selling ? peer : Client.LocalPlayerId);
        var listed = Client.ExchangeOffers.FirstOrDefault(o =>
            o.SellerPlayerId == (selling ? Client.LocalPlayerId : peer) && o.TargetPlayerId == target && o.PriceSilver == price);
        if (selling)
        {
            bool checkSeller = owner && role is "CANCEL" or "COLONIST";
            if (stage == 0)
            {
                Thing lot = resale ? map.mapPawns.AllPawnsSpawned.Single(p => ExchangeLedger.PawnUid(p) == exchangeUid) :
                    role == "ITEMS" ? SpawnByBeacon(ThingDefOf.MedicineIndustrial, 7) :
                    ExchangeFixture(map, cancel ? "ANIMAL" : role);
                exchangeUid = lot is Pawn pawn ? ExchangeLedger.PawnUid(pawn) : "";
                if (checkSeller)
                {
                    // Only these isolated Exchange lots have local ties. Never transfer their partner.
                    var offered = (Pawn)lot;
                    var partner = map.mapPawns.FreeColonistsSpawned.First(p => p != offered && p.IsFreeNonSlaveColonist);
                    var relation = cancel ? PawnRelationDefOf.Bond : PawnRelationDefOf.ExLover;
                    partner.relations.AddDirectRelation(relation, offered);
                    if (!partner.relations.DirectRelationExists(relation, offered) ||
                        !offered.relations.DirectRelationExists(relation, partner))
                        throw new InvalidDataException("Failed to create two-way " + relation.defName);
                    if (cancel) exchangeBondHolder = partner;
                    sellerTies.Add((partner.thingIDNumber, offered.thingIDNumber, relation));
                    Log($"EXCHANGE_SELLER_FIXTURE {role} relation={relation.defName} both=true");
                }
                if (!PawnTransferService.PostExchangeOfferFromBeacon([lot], price, target) || lot.Spawned)
                    throw new Exception("posting failed " + role);
                // Still on the submitting frame, before a queued response can be consumed.
                if (checkSeller) CaptureSellerRelations(role, "Pending");
                if (resale) ReplayPending("RESALE", (Pawn)lot);
                Advance(tag + "-posted");
            }
            if (stage == 1 && listed != null)
            {
                if (listed.PawnUid != exchangeUid) throw new Exception("listing uid");
                exchangeOffer = listed.OfferId;
                if (cancel && !Seen(tag + "-opened")) return;
                if (checkSeller)
                {
                    if (AccessTools.Field(typeof(ExchangeLedger), "_request").GetValue(
                        Current.Game.GetComponent<ExchangeLedger>()) is string { Length: > 0 }) return;
                    CaptureSellerRelations(role, "Listed");
                }
                if (cancel)
                {
                    Client.Transport.Send(new ExchangeCancelPacket { OfferId = exchangeOffer });
                }
                Advance(tag + "-listed");
            }
            if (stage == 2 && Client.ExchangeOffers.All(o => o.OfferId != exchangeOffer))
            {
                if (cancel && !map.mapPawns.AllPawnsSpawned.Any(p => ExchangeLedger.PawnUid(p) == exchangeUid)) return;
                if (Silver(map) != exchangeSilver + (cancel ? 0 : price)) return;
                if (!cancel && exchangeUid != "" && map.mapPawns.AllPawnsSpawned.Any(p => ExchangeLedger.PawnUid(p) == exchangeUid))
                    throw new Exception("seller duplicate");
                if (checkSeller)
                    CaptureSellerRelations(role, cancel ? "Returned" : "Sold",
                        cancel ? map.mapPawns.AllPawnsSpawned.Single(p => ExchangeLedger.PawnUid(p) == exchangeUid) : null);
                Log($"EXCHANGE_HOST {role} silver={Silver(map)}");
                exchangeSilver = Silver(map);
                Advance(tag + "-settled");
            }
            if (stage != 3 || !Seen(tag + "-received")) return;
        }
        else
        {
            if (cancel)
            {
                if (stage == 0 && listed != null)
                {
                    staleOffer = listed;
                    Advance(tag + "-opened");
                }
                if (stage == 1 && Seen(tag + "-settled") && listed == null)
                {
                    // A pending confirmation can race a cancellation. Reproduce a delayed
                    // list refresh with the actual earlier listing, then replay the purchase.
                    Client.ExchangeOffers.Add(staleOffer!);
                    try
                    {
                        if (!PawnTransferService.BuyExchangeOffer(staleOffer!) || Silver(map) != exchangeSilver - price)
                            throw new Exception("stale offer debit");
                        ReplayPending("DECLINED");
                        PawnTransferService.OnExchangeResult(new ExchangeActionResultPacket
                        {
                            ClientNonce = "unrelated", Success = false, RefundSilver = 777
                        });
                    }
                    finally { Client.ExchangeOffers.Remove(staleOffer!); }
                    Advance(tag + "-stale");
                }
                if (stage != 2 || Silver(map) != exchangeSilver) return;
                Log($"EXCHANGE_BUY_REFUNDED silver={Silver(map)} restored={price}");
            }
            else
            {
                if (stage == 0 && Seen(tag + "-listed") && listed != null)
                {
                    if (resale && exchangeUid != listed.PawnUid) throw new Exception("resale changed uid");
                    exchangeUid = listed.PawnUid;
                    exchangeOffer = listed.OfferId;
                    if (!PawnTransferService.BuyExchangeOffer(listed)) throw new Exception("purchase failed " + role);
                    if (role == "COLONIST") ReplayPending("PAID");
                    if (PawnTransferService.BuyExchangeOffer(listed)) throw new Exception("duplicate purchase");
                    Advance(tag + "-bought");
                }
                if (stage != 1 || !Seen(tag + "-settled") ||
                    Client.ExchangeOffers.Any(o => o.OfferId == exchangeOffer) || Silver(map) != exchangeSilver - price) return;
                if (role == "ITEMS")
                {
                    if (Medicine(map) != exchangeMeds + 7) return;
                }
                else
                {
                    Pawn? p = map.mapPawns.AllPawnsSpawned.SingleOrDefault(p => ExchangeLedger.PawnUid(p) == exchangeUid);
                    if (p == null) return;
                    bool valid = role switch
                    {
                        "PRISONER" => p.IsPrisonerOfColony && p.guest.will == 3.75f,
                        "SLAVE" => p.IsSlaveOfColony,
                        "ANIMAL" or "RESALE" => p.IsColonyAnimal,
                        "COLONIST" => p.IsFreeNonSlaveColonist && p.equipment.Primary?.def.defName == "MeleeWeapon_Knife" &&
                            p.health.hediffSet.hediffs.Any(h => h.def == GunshotDef),
                        _ => false
                    };
                    if (!valid || PawnTransferService.TryGetGuestOwner(p.thingIDNumber, out _))
                        throw new Exception("incorrect permanent role " + role);
                    if (role is "PRISONER" or "SLAVE" or "COLONIST") receipts.Add(role, exchangeUid);
                }
                exchangeSilver = Silver(map);
            }
            Log($"EXCHANGE_GUEST {role} silver={Silver(map)} meds={Medicine(map)}");
            Advance(tag + "-received");
        }
        exchangeIndex++;
        stage = 0;
    }

    private static void CheckSingleExchange(Map map)
    {
        string[] roles = ModsConfig.IdeologyActive ? ["COLONIST", "ANIMAL", "PRISONER", "SLAVE"] : ["COLONIST", "ANIMAL", "PRISONER"];
        foreach (string role in roles)
        {
            SingleStep("EXCHANGE_" + role, () =>
            {
                var source = ExchangeFixture(map, role);
                Pawn? copy = null;
                try
                {
                    void Verify(string detail, bool ok) => SingleAssert($"EXCHANGE_{role}_{detail}", ok);
                    Verify("ELIGIBLE", ExchangeLedger.CanOffer(source, map));
                    var guests = PawnTransferService.GetHostedGuests();
                    var visitor = new HostedGuestRecord { LocalThingId = source.thingIDNumber };
                    guests.Add(visitor);
                    try { Verify("REJECT_VISITOR", !ExchangeLedger.CanOffer(source, map)); }
                    finally { guests.Remove(visitor); }
                    string uid = "test-role-" + source.thingIDNumber;
                    var sent = ScribeTransferPacker.PackExchangePawn(source, out int value, out string label);
                    Verify("PAYLOAD", sent.Length > 0 && value >= 0 && label.Length > 0);
                    source.DeSpawn();
                    Verify("REMOVED_CANNOT_RESELL", !ExchangeLedger.CanOffer(source, map));
                    copy = ScribeTransferPacker.UnpackExchangePawn(sent, uid);
                    Verify("LOCAL_ID", copy.thingIDNumber != source.thingIDNumber && ExchangeLedger.PawnUid(copy) == uid);
                    Verify("ROLE", copy.IsPrisonerOfColony == source.IsPrisonerOfColony &&
                        copy.IsSlaveOfColony == source.IsSlaveOfColony && copy.Faction == source.Faction &&
                        source.kindDef == copy.kindDef && copy.Name?.ToStringFull == source.Name?.ToStringFull);
                    if (role == "PRISONER")
                        Verify("WILL", copy.guest.Recruitable && copy.guest.will == 3.75f && copy.guest.resistance == 11.5f);
                    if (role == "SLAVE")
                        Verify("SUPPRESSION", copy.needs.TryGetNeed<Need_Suppression>()?.CurLevel == .375f);
                    if (role != "COLONIST") return;
                    Verify("VALUATION", value >= source.MarketValue + source.equipment.Primary.MarketValue +
                        ThingDefOf.MedicineIndustrial.BaseMarketValue * 3);
                    Verify("KNIFE", copy.equipment.Primary?.def.defName == "MeleeWeapon_Knife" &&
                        copy.equipment.Primary.TryGetComp<CompQuality>()?.Quality == QualityCategory.Excellent);
                    Verify("WOUND", copy.health.hediffSet.hediffs.Any(h => h.def == GunshotDef && h.Severity == 4f));
                    Verify("MEDICINE", copy.inventory.innerContainer.TotalStackCountOfDef(ThingDefOf.MedicineIndustrial) >= 3);
                    Verify("SKILLS", source.skills.skills.All(s => copy.skills.GetSkill(s.def)?.Level == s.Level));
                    Verify("CLOTHES", source.apparel.WornApparelCount == copy.apparel.WornApparelCount);
                    if (ModsConfig.BiotechActive)
                        Verify("GENES", source.genes.GenesListForReading.Select(g => g.def.defName).Order()
                            .SequenceEqual(copy.genes.GenesListForReading.Select(g => g.def.defName).Order()));
                }
                finally
                {
                    if (source.Spawned) source.DeSpawn();
                    if (copy?.Spawned == true) copy.DeSpawn();
                }
            });
        }
    }
}
