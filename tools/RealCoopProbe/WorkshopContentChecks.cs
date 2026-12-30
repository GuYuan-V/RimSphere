using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Client.Transfer;
using RimSphere.Protocol;
using RimWorld;
using System.Text;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    private static bool contentChecked;
    private static bool reloadChecked;
    private static int[]? reloadColonists;
    private static Map? reloadPrevious;
    private static int reloadTile;

    // Called only before offline checks on a fresh isolated -quicktest home.
    // Before modifying the fixture, prove the game can save and load it.
    private static bool WorkshopReloadReady(Map home)
    {
        if (reloadChecked) return true;
        if (!File.Exists(Path.Combine(run, "request-content.flag"))) return reloadChecked = true;
        var ids = home.mapPawns.FreeColonistsSpawned.Select(p => p.thingIDNumber).Order().ToArray();
        if (ids.Length == 0) return false;
        if (reloadPrevious == null)
        {
            const string name = "RSL-Workshop";
            var path = Path.GetFullPath(GenFilePaths.FilePathForSavedGame(name));
            if (!Path.GetDirectoryName(path)!.Equals(Path.GetFullPath(Path.Combine(folder, "Saves")),
                StringComparison.OrdinalIgnoreCase) || File.Exists(path))
                throw new InvalidOperationException("Unexpected or nonempty save target");
            reloadPrevious = home;
            reloadColonists = ids;
            reloadTile = home.Tile.tileId;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            GameDataSaveLoader.SaveGame(name);
            Log($"WORKSHOP_SAVED bytes={new FileInfo(path).Length} colonists={ids.Length} tile={reloadTile}");
            GameDataSaveLoader.CheckVersionAndLoadGame(name);
            return false;
        }
        if (ReferenceEquals(home, reloadPrevious)) return false;
        SingleAssert("WORKSHOP_RELOAD", home.Tile.tileId == reloadTile && ids.SequenceEqual(reloadColonists!));
        reloadPrevious = null;
        reloadColonists = null;
        return reloadChecked = true;
    }
    [ThreadStatic] private static Action<string>? contentError;
    private static void RecordContentError(string __0) => contentError?.Invoke(__0);

    private const string PsyRing = "VanillaPsycastsExpanded.Technomancer.Psyring";
    private static void InitializeSample(Thing item)
    {
        // The crafting effect normally assigns a psycast. A bare ring is invalid
        // and VPE will destroy it on equip.
        if (item.GetType().FullName != PsyRing) return;
        var init = AccessTools.Method(item.GetType(), "Init");
        var ability = GenDefDatabase.GetAllDefsInDatabaseForDef(init.GetParameters().Single().ParameterType)
            .First(d => d.modExtensions?.Any(e => e.GetType().FullName ==
                "VanillaPsycastsExpanded.AbilityExtension_Psycast") == true);
        init.Invoke(item, [ability]);
    }

    // Scribe can return a valid-looking Thing even if two components read the
    // first sibling of a shared XML key. Verify the component contents as well.
    private static string InspectTransferComponents(Thing src, Thing dst)
    {
        if (src is not ThingWithComps original || dst is not ThingWithComps copy) return "";
        var details = new StringBuilder();
        if (original.GetType().FullName == PsyRing)
        {
            var prop = AccessTools.Property(original.GetType(), "Ability");
            if (prop.GetValue(original) is not Def a || !ReferenceEquals(a, prop.GetValue(copy)))
                throw new InvalidDataException("Psyring ability lost");
            details.Append(" ability=" + a.defName);
        }
        if (original.TryGetComp<CompUniqueWeapon>() is { } weapon &&
            original.TryGetComp<CompColorable>() is { } dye)
        {
            var other = copy.TryGetComp<CompUniqueWeapon>();
            var paint = copy.TryGetComp<CompColorable>();
            static object? Field(CompUniqueWeapon w, string name) => AccessTools.Field(typeof(CompUniqueWeapon),name).GetValue(w);
            if (other == null || paint == null || !Equals(Field(weapon,"color"), Field(other,"color")) ||
                !Equals(Field(weapon,"name"), Field(other,"name")) ||
                !weapon.TraitsListForReading.SequenceEqual(other.TraitsListForReading) ||
                dye.Active != paint.Active || (dye.Active && dye.Color != paint.Color) || dye.DesiredColor != paint.DesiredColor)
                throw new InvalidDataException("Unique weapon and dye data differ after transfer");
            details.Append(" weaponAndDye=ok");
        }
        var owners = original.AllComps.OfType<IVerbOwner>().ToArray();
        if (owners.Length > 1)
        {
            var recipients = copy.AllComps.OfType<IVerbOwner>().ToArray();
            if (recipients.Length != owners.Length) throw new InvalidDataException("Verb owners missing");
            for (int i = 0; i < owners.Length; i++)
            {
                var verbs = recipients[i].VerbTracker.AllVerbs;
                if (owners[i].GetType() != recipients[i].GetType() || verbs.Count != owners[i].VerbTracker.AllVerbs.Count ||
                    verbs.Any(verb => !ReferenceEquals(verb.verbTracker, recipients[i].VerbTracker)))
                    throw new InvalidDataException("Wrong owner of transferred verb");
                if (owners[i] is CompApparelVerbOwner_Charged source &&
                    (recipients[i] is not CompApparelVerbOwner_Charged target ||
                     source.RemainingCharges != target.RemainingCharges))
                    throw new InvalidDataException($"Remaining charges changed on component {i}");
            }
            details.Append($" verbOwners={owners.Length}");
        }
        return details.ToString();
    }

    // Call once on the isolated owner, after quicktest has produced a playable
    // home, before connecting. Never place generated things, send simulated
    // packets to a peer, modify existing objects or execute build orders.
    private static void VerifyWorkshopContent(Map map)
    {
        if (contentChecked || !owner || !map.IsPlayerHome || map.Disposed || map != Find.CurrentMap ||
            Current.ProgramState != ProgramState.Playing || Scribe.mode != LoadSaveMode.Inactive ||
            !Environment.GetCommandLineArgs().Contains("-quicktest") ||
            !File.Exists(Path.Combine(run, "workshop.txt")) ||
            !File.Exists(Path.Combine(run, "request-content.flag"))) return;
        contentChecked = true;
        // Some native components report errors without throwing. Link those
        // to the live definition (or transfer lot) while preserving the log.
        new Harmony("rimsphere.localprobe.workshop").Patch(
            AccessTools.Method(typeof(Verse.Log), nameof(Verse.Log.Error), [typeof(string)]),
            prefix: new HarmonyMethod(typeof(Trial), nameof(RecordContentError)));
        using var diagnostics = new StreamWriter(Path.Combine(folder, "workshop-content-diagnostics.tsv"), false, new UTF8Encoding(false)) { AutoFlush = true };
        diagnostics.WriteLine("PackageId\tFolder\tDefNames\tCheck\tError");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var output = new StreamWriter(Path.Combine(folder, "workshop-content.tsv"), false, new UTF8Encoding(false));
        output.WriteLine("PackageId\tFolder\tType\tDefName\tCheck\tResult\tEvidence");
        var ids = File.ReadAllLines(Path.Combine(run, "workshop.txt"))
            .Select(x => x.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int packs = 0, active = 0, failures = 0, wire = 0;
        var home = map.Center;
        var client = typeof(ReplicaClientManager).Assembly;
        var captureItem = AccessTools.Method(client.GetType("RimSphere.Client.Replica.ReplicaItemSync"), "CaptureItem");
        var captureBill = AccessTools.Method(client.GetType("RimSphere.Client.Replica.ReplicaBillSync"), "ReadRow");
        var packList = LoadedModManager.RunningModsListForReading.Where(pack =>
            ids.Contains(pack.PackageId) && !pack.PackageId.StartsWith("ludeon.", StringComparison.OrdinalIgnoreCase) &&
            !pack.PackageId.StartsWith("rimsphere.", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (string absent in ids.Where(x => x.Length > 0 && !x.StartsWith("ludeon.", StringComparison.OrdinalIgnoreCase)
            && !x.StartsWith("rimsphere.", StringComparison.OrdinalIgnoreCase)).Except(packList.Select(x => x.PackageId), StringComparer.OrdinalIgnoreCase))
        {
            output.WriteLine($"{Text(absent)}\t\t\t\tpackage\tERROR\trequested package not active");
            failures++;
        }
        static string Text(string? s) => (s ?? "").Replace('\t',' ').Replace('\r',' ').Replace('\n',' ');
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }
        static T RoundTrip<T>(T value) where T : IPacket =>
            (T)PacketRegistry.DeserializePayload(value.Type, PacketRegistry.SerializePayload(value));
        static ReplicaColonyStatus ReadStatus(ReplicaColonyStatus value) =>
            RoundTrip(new ReplicaDeltaBatchPacket { SettlementKey = "local-content", Sequence = 1, HostTimeSpeed = 1,
                HostTicksGame = Find.TickManager.TicksGame, HostFrameMs = 1, ColonyStatus = value }).ColonyStatus
                ?? throw new InvalidDataException("Colony status missing");

        foreach (var pack in packList)
        {
            packs++;
            int resolved = 0, skipped = 0, tested = 0, failed = 0;
            void Row(Def? def, string test, string result, string note)
            {
                if (result == "ERROR") { failed++; failures++; }
                if (result == "SKIP") skipped++;
                if (result == "ROUNDTRIP") { tested++; wire++; }
                output.WriteLine(string.Join('\t', Text(pack.PackageId.ToLowerInvariant()), Text(pack.FolderName),
                    Text(def?.GetType().Name), Text(def?.defName), Text(test), result, Text(note)));
            }
            void Error(Def? def, string test, Exception error)
            {
                var root = error.GetBaseException();
                var reason = $"{root.GetType().Name} {root.Message} {root.StackTrace?.Split('\n').FirstOrDefault()}";
                Row(def, test, "ERROR", reason[..Math.Min(650, reason.Length)]);
            }
            // XML, UI and patch-only packs may have no own runtime definitions.
            // Keep these distinct from a successful construction/wire check.
            Row(null, "package", "LOADED", $"assemblies={pack.assemblies.loadedAssemblies.Count}");
            output.Flush();
            var items = new List<(Thing value,string kind)>();
            void Transfer(int offset, int count, bool verifyLot = false)
            {
                if (count == 0) return;
                try
                {
                    var input = items.GetRange(offset,count).Select(x => x.value).ToList();
                    contentError = message => diagnostics.WriteLine(string.Join('\t', Text(pack.PackageId), Text(pack.FolderName),
                        Text(string.Join(",", input.Select(t => t.def.defName))), "gift", Text(message)));
                    var blob = ScribeTransferPacker.PackItems(input, out int price, out string summary);
                    var packet = RoundTrip(new TransferPreparePacket { Kind = TransferKind.GiftItems,
                        ClientNonce = "local-content", TargetPlayerId = "local", TargetSettlementKey = "local-content",
                        DeclaredMarketValue = price, Summary = summary, PayloadBlob = blob });
                    Require(packet.Kind == TransferKind.GiftItems && packet.DeclaredMarketValue == price &&
                        packet.Summary == summary && packet.PayloadBlob.AsSpan().SequenceEqual(blob), "Transfer packet changed");
                    var restored = ScribeTransferPacker.UnpackItems(packet.PayloadBlob);
                    Require(restored.Count == input.Count, "Transfer item count changed");
                    for (int i = 0; i < count; ++i)
                    {
                        var src = input[i];
                        var dst = restored[i];
                        var key = items[offset+i].kind + ".gift";
                        bool same = src.def == dst.def && src.Stuff == dst.Stuff && src.stackCount == dst.stackCount &&
                            src.GetType() == dst.GetType() && (!src.def.useHitPoints || src.HitPoints == dst.HitPoints) &&
                            src.TryGetComp<CompQuality>()?.Quality == dst.TryGetComp<CompQuality>()?.Quality &&
                            !dst.Spawned && !ReferenceEquals(src,dst) && src.thingIDNumber != dst.thingIDNumber;
                        string components;
                        if (verifyLot)
                        {
                            Require(same, $"Gift lot item changed at {i}: {src.def.defName}");
                            InspectTransferComponents(src, dst);
                            continue;
                        }
                        try { components = InspectTransferComponents(src, dst); }
                        catch (Exception e) { Error(src.def, key, e); continue; }
                        Row(src.def, key, same ? "ROUNDTRIP" : "ERROR",
                            $"batch={count} bytes={blob.Length} type={dst.GetType().Name} def={dst.def.defName} stuff={dst.Stuff?.defName} count={dst.stackCount} hp={dst.HitPoints} quality={dst.TryGetComp<CompQuality>()?.Quality}" + components);
                    }
                    if (verifyLot)
                        Row(input[0].def, $"gift.batch.{count}", "ROUNDTRIP",
                            $"bytes={blob.Length} defs={string.Join(",", input.Select(x => x.def.defName))}");
                }
                catch (Exception ex)
                {
                    if (verifyLot)
                        Error(items[offset].value.def, $"gift.batch.{count}", ex);
                    else if (count == 1)
                        Error(items[offset].value.def, items[offset].kind + ".gift", ex);
                    else
                    {
                        // Preserve the original failing lot even if its two halves work.
                        Error(items[offset].value.def, $"gift.batch.{count}", ex);
                        Transfer(offset, count/2);
                        Transfer(offset + count/2, count - count/2);
                    }
                }
                finally { contentError = null; }
            }
            void GroundItem(Thing item, string kind)
            {
                if (item.thingIDNumber <= 0) item.thingIDNumber = Find.UniqueIDsManager.GetNextThingID();
                item.Position = home;
                var row = (ReplicaItems.Row)captureItem!.Invoke(null,[item])!;
                var page = ReplicaItems.Pack(1, row.Id, [row]);
                var got = ReadStatus(new ReplicaColonyStatus { Items = page }).Items;
                Require(got != null && got.TryTake(0,map.Size.x,map.Size.z,out var rows) && rows.Length==1 &&
                    rows[0] == row && row.Id > 0 && row.Def == item.def.defName && row.Count == item.stackCount &&
                    row.Stuff == (item.Stuff?.defName ?? "") && row.HitPoints == (item.def.useHitPoints ? item.HitPoints : -1) &&
                    ReplicaItems.Quality(row.Flags) == (item.TryGetComp<CompQuality>() is { } comp ? (int)comp.Quality : -1),
                    "Ground item mismatch");
                Row(item.def,kind+".ground", "ROUNDTRIP", $"stuff={row.Stuff} count={row.Count} hp={row.HitPoints} quality={ReplicaItems.Quality(row.Flags)}");
            }
            void Building(BuildableDef buildable, ThingDef? material)
            {
                var command = RoundTrip(new RemoteCommandPacket { Kind = RemoteCommandKind.DesignateBuild,
                    DefName = buildable.defName, StuffDefName = material?.defName ?? "", Rotation = Rot4.North.AsByte,
                    PackedCells = [RemoteCommandPacket.PackCell(home.x,home.z)] });
                var resolvedBuildable = DefDatabase<ThingDef>.GetNamedSilentFail(command.DefName)
                    ?? (BuildableDef?)DefDatabase<TerrainDef>.GetNamedSilentFail(command.DefName);
                var resolvedStuff = string.IsNullOrEmpty(command.StuffDefName) ? null : DefDatabase<ThingDef>.GetNamedSilentFail(command.StuffDefName);
                RemoteCommandPacket.UnpackCell(command.PackedCells.Single(),out int x,out int z);
                Require(command.Kind == RemoteCommandKind.DesignateBuild && resolvedBuildable == buildable &&
                    resolvedStuff == material && x == home.x && z == home.z && command.Rotation == Rot4.North.AsByte,
                    "Build command mismatch");
                Row(buildable,"build.command","ROUNDTRIP",$"stuff={command.StuffDefName}");
                // A rejected location is an ordinary placement result, not an
                // engine failure or proof that the building can be constructed.
                var check = RimSphere.Client.Control.RemoteControlHost.CheckRemoteBlueprint(
                    buildable, home, Rot4.North, map, material);
                Row(buildable,"build.location",check.Accepted ? "ACCEPTED" : "REJECTED",$"x={x} z={z}");
            }
            void Recipe(RecipeDef recipe)
            {
                if (recipe.IsSurgery) { Row(recipe,"recipe","SKIP","surgery requires a patient"); return; }
                if (recipe.MakeNewBill() is not Bill_Production bill)
                { Row(recipe,"recipe","SKIP","not a production bill"); return; }
                bill.repeatMode = BillRepeatModeDefOf.RepeatCount;
                bill.repeatCount = 3;
                bill.suspended = true;
                var row = (ReplicaBills.Row)captureBill!.Invoke(null,[bill,null])!;
                var catalog = (ReplicaBills.IngredientCatalog)AccessTools.Method(captureBill.DeclaringType,
                    "BillCatalog").Invoke(null,null)!;
                byte[] data = ReplicaBills.Encode([row],catalog);
                var bills = new ReplicaBills();
                bills.Tables.Add(new ReplicaBills.Table(1,1,"",data));
                var table = ReadStatus(new ReplicaColonyStatus { Bills = bills }).Bills!.Tables.Single();
                var result = ReplicaBills.Decode(table.Data,catalog).Single();
                Require(table.Data.AsSpan().SequenceEqual(data) && result.SameSettings(row) && result.Recipe == recipe.defName &&
                    result.Times == 3 && result.Has(ReplicaBills.Options.Suspended) &&
                    DefDatabase<RecipeDef>.GetNamedSilentFail(result.Recipe) == recipe, "Bill did not survive encoding");
                int editBytes = 0;
                if (result.Filter.Allowed.Length >= 1024 && !result.Has(ReplicaBills.Options.HostOnly))
                {
                    // Verify the reverse packet too, including a changed ingredient selection.
                    // This stays local and never enqueues a job on the real worktable.
                    var changed = result with { Times = 4, Filter = result.Filter with { Allowed = result.Filter.Allowed[..^1] } };
                    var request = RoundTrip(new RemoteCommandPacket {
                        Kind = RemoteCommandKind.EditBill, RequestId = "local-bill", SettlementKey = "local-content",
                        BillEdit = new ReplicaBillEdit { ThingId = table.ThingId, BaseRevision = table.Revision,
                            Data = ReplicaBills.Encode([changed],catalog) } });
                    Require(request.BillEdit?.Check(table, request.RequestId) == ReplicaBillEdit.Result.Apply &&
                        ReplicaBills.Decode(request.BillEdit.Data,catalog,editing:true).Single().SameSettings(changed),
                        "Bill edit lost ingredient selection");
                    editBytes = request.BillEdit!.Data.Length;
                }
                Row(recipe,"recipe.bill","ROUNDTRIP",$"type={bill.GetType().Name} flags={result.Flags} ingredients={result.Filter.Allowed.Length} editBytes={editBytes} bytes={data.Length}");
            }
            Rand.PushState(75420);
            try
            {
                foreach (var def in pack.AllDefs.ToArray())
                {
                    string step = "def.lookup";
                    contentError = message => diagnostics.WriteLine(string.Join('\t', Text(pack.PackageId), Text(pack.FolderName),
                        Text(def.defName), Text(step), Text(message)));
                    try
                    {
                        Def? known = def switch
                        {
                            ThingDef => DefDatabase<ThingDef>.GetNamedSilentFail(def.defName),
                            RecipeDef => DefDatabase<RecipeDef>.GetNamedSilentFail(def.defName),
                            TerrainDef => DefDatabase<TerrainDef>.GetNamedSilentFail(def.defName),
                            ResearchProjectDef => DefDatabase<ResearchProjectDef>.GetNamedSilentFail(def.defName),
                            _ => GenDefDatabase.GetDefSilentFail(def.GetType(),def.defName)
                        };
                        if (!ReferenceEquals(known,def))
                        {
                            Row(def,step,known == null ? "UNRESOLVED" : "SHADOWED",known?.modContentPack?.PackageId ?? "");
                            continue;
                        }
                        resolved++;
                        switch (def)
                        {
                            case ThingDef td when td.category == ThingCategory.Item && td.EverHaulable:
                                step = "item.make";
                                if (td.thingClass == null || td.thingClass.IsAbstract ||
                                    typeof(IThingHolder).IsAssignableFrom(td.thingClass) ||
                                    typeof(Book).IsAssignableFrom(td.thingClass) || typeof(Corpse).IsAssignableFrom(td.thingClass) ||
                                    typeof(MinifiedThing).IsAssignableFrom(td.thingClass) || typeof(Pawn).IsAssignableFrom(td.thingClass) ||
                                    typeof(Skyfaller).IsAssignableFrom(td.thingClass) || typeof(UnfinishedThing).IsAssignableFrom(td.thingClass) ||
                                    td.IsBlueprint || td.IsFrame)
                                { Row(td,step,"SKIP","unsafe or container class"); break; }
                                var stuff = td.MadeFromStuff ? GenStuff.DefaultStuffFor(td) : null;
                                var made = ThingMaker.MakeThing(td,stuff);
                                InitializeSample(made);
                                Require(!made.Spawned && made.def == td && made.Stuff == stuff,"Unexpected item created");
                                var kind = made is Apparel ? "apparel" : td.IsWeapon ? "weapon" : td.IsStuff ? "material" :
                                    td.IsMedicine ? "medicine" : td.ingestible != null ? "ingestible" : "item";
                                made.stackCount = Math.Min(3,Math.Max(1,td.stackLimit));
                                if (made.TryGetComp<CompQuality>() is { } quality)
                                    quality.SetQuality(QualityCategory.Good,ArtGenerationContext.Outsider);
                                if (td.useHitPoints && made.MaxHitPoints > 2) made.HitPoints = made.MaxHitPoints - 1;
                                Row(td,kind+".make","CREATED",made.GetType().FullName ?? "");
                                items.Add((made,kind));
                                step = kind+".ground";
                                GroundItem(made,kind);
                                break;
                            case ThingDef td when td.category == ThingCategory.Building && td.blueprintDef != null && td.designationCategory != null:
                                step = "build.validate";
                                var material = td.MadeFromStuff ? GenStuff.DefaultStuffFor(td) : null;
                                Building(td,material);
                                step = "build.make";
                                if (td.thingClass?.Assembly == typeof(Verse.Building).Assembly && !td.thingClass.IsAbstract &&
                                    typeof(Verse.Building).IsAssignableFrom(td.thingClass) && !typeof(IThingHolder).IsAssignableFrom(td.thingClass))
                                {
                                    var entity = ThingMaker.MakeThing(td,material);
                                    Require(!entity.Spawned && entity.def == td && entity.Stuff == material, "Unexpected building created");
                                    Row(td,step,"CREATED",entity.GetType().Name);
                                }
                                else Row(td,step,"SKIP","custom structure or container");
                                break;
                            case TerrainDef terrain when terrain.blueprintDef != null && terrain.designationCategory != null:
                                step = "terrain.validate";
                                Building(terrain,null);
                                break;
                            case RecipeDef recipe:
                                step = "recipe.bill";
                                Recipe(recipe);
                                break;
                            case ResearchProjectDef project:
                                step = "research";
                                var state = new ReplicaResearch();
                                var manager = Find.ResearchManager;
                                var research = new ReplicaResearchProject(project.defName,manager.GetProgress(project),
                                    manager.GetTechprints(project),project.IsFinished ? ReplicaResearchFlags.Finished : ReplicaResearchFlags.None);
                                state.Projects.Add(research);
                                var result = ReadStatus(new ReplicaColonyStatus { Research = state }).Research!.Projects.Single();
                                Require(result == research && DefDatabase<ResearchProjectDef>.GetNamedSilentFail(result.DefName) == project,
                                    "Research state mismatch");
                                Row(project,step,"ROUNDTRIP",$"progress={result.Progress} techprints={result.Techprints}");
                                break;
                            case MemeDef meme when meme.defName is "OAGene_TerritorialHegemony" or "Rabbitish_Ideolaw"
                                    or "OA_RK_meme_Elite" or "OA_RK_meme_Friendly":
                                step = "ideology.deity";
                                Require(meme.generalRules?.Rules.Any(r => r.keyword == "memeConcept") == true &&
                                    meme.generalRules.UntranslatedRules.Any(r => r.keyword == "memeConcept"),
                                    "Deity concept missing");
                                Row(meme,step,"RESOLVED","memeConcept available in both rule sets");
                                break;
                            default:
                                Row(def,step,"RESOLVED","no entity or gameplay test");
                                break;
                        }
                    }
                    catch (Exception ex) { Error(def,step,ex); }
                    finally { contentError = null; }
                    if (items.Count >= 16) FlushTransfers();
                }
                FlushTransfers();
            }
            catch (Exception ex) { Error(null,"package.scan",ex); }
            finally { Rand.PopState(); }

            void FlushTransfers()
            {
                Transfer(0,items.Count);
                // Replay the exact failing VPE lot and both subdivisions, even if the
                // normal full transfer succeeds or has extra generated psytrainers.
                if (items.Count >= 9 && items[0].value.def.defName == "VPE_Eltex" &&
                    items.Take(9).Select(x => x.value.def.defName).SequenceEqual(new[]
                    {
                        "VPE_Eltex", "VPE_Apparel_EltexMask", "VPE_Apparel_EltexCape",
                        "VPE_Apparel_PlateArmorPrestige", "VPE_Psyring", "VPE_MeleeWeapon_EltexDagger",
                        "VPE_MeleeWeapon_EltexMace", "VPE_MeleeWeapon_EltexSword", "VPE_HeatPearls"
                    }))
                {
                    Transfer(0, 9, verifyLot: true);
                    Transfer(4, 5, verifyLot: true);
                    Transfer(4, 2, verifyLot: true);
                }
                items.Clear();
            }
            if (tested > 0) active++;
            Row(null,"package.summary",failed != 0 ? "REVIEW" : tested > 0 ? "EXERCISED" : "NO_ROUNDTRIP",
                $"resolved={resolved} roundtrips={tested} skipped={skipped} errors={failed}");
            output.Flush();
        }
        Log($"WORKSHOP_CONTENT packs={packs} exercised={active} roundtrips={wire} errors={failures} ms={watch.ElapsedMilliseconds}");
    }
}
