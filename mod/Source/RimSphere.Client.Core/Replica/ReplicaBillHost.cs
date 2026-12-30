using System.Runtime.CompilerServices;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using static RimSphere.Protocol.ReplicaBills;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaBillSync
{
    private sealed class Cursor { public int Next; }
    private static readonly ConditionalWeakTable<Map, Cursor> Cursors = new();
    private static readonly ConditionalWeakTable<Building_WorkTable, Table> Published = new();
    private static long _revision;

    private static IEnumerable<Building_WorkTable> Worktables(Map map) =>
        map.listerThings.ThingsInGroup(ThingRequestGroup.PotentialBillGiver).OfType<Building_WorkTable>()
            .Where(t => t.Spawned && t.Map == map && t.Faction == Faction.OfPlayer && t.BillStack != null);

    private static Table Publish(Building_WorkTable bench, string accepted = "")
    {
        byte[] data = ReadTable(bench, null);
        if (accepted.Length == 0 && Published.TryGetValue(bench, out var old) && data.AsSpan().SequenceEqual(old.Data))
            return old;
        var current = new Table(bench.thingIDNumber, Interlocked.Increment(ref _revision), accepted, data);
        Published.AddOrUpdate(bench, current);
        return current;
    }

    public static ReplicaBills Capture(Map map, bool initial)
    {
        var result = new ReplicaBills();
        if (ReplicaClientManager.IsReplicaMap(map)) return result;
        var cursor = Cursors.GetValue(map, static _ => new Cursor());
        int first = initial ? 0 : cursor.Next;
        int next = 0, remaining = MaxPageBytes - 8;
        foreach (var bench in Worktables(map).Where(t => t.thingIDNumber >= first).OrderBy(t => t.thingIDNumber))
        {
            try
            {
                var table = Publish(bench);
                if (result.Tables.Count == MaxTables || table.SizeBound > remaining)
                {
                    next = bench.thingIDNumber;
                    break;
                }
                remaining -= table.SizeBound;
                result.Tables.Add(table);
            }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 无法读取工作台 {bench.def.defName}：{ex.Message}", 508102); }
        }
        if (!initial) cursor.Next = next;
        return result;
    }

    private sealed record Prepared(Row Row, Pawn? Worker, ISlotGroup? Output, ISlotGroup? Include, ThingFilter Filter);

    private static ISlotGroup? Slot(Map map, int id, bool guest)
    {
        if (id == 0) return null;
        if (id < 0)
        {
            int zoneId = -id - 1;
            return guest ? ReplicaZoneSync.BillStockpile(zoneId) :
                map.zoneManager.AllZones.OfType<Zone_Stockpile>().FirstOrDefault(z => z.ID == zoneId)?.slotGroup;
        }
        if (guest)
            return ReplicaClientManager.TryResolveRemoteThing(id, out var local) &&
                local is Building_Storage storage && storage.Map == map ? storage.slotGroup : null;
        return map.listerBuildings.AllBuildingsColonistOfClass<Building_Storage>()
            .FirstOrDefault(t => t.thingIDNumber == id)?.slotGroup;
    }

    // Validate everything before editing the actual bill stack. Never import client-owned objects.
    private static Prepared Prepare(Map map, Row row, RecipeDef recipe, bool guest, ThingFilter? original = null)
    {
        Pawn? pawn = null;
        if (row.Worker > 0)
        {
            if (guest && ReplicaClientManager.TryResolveRemoteThing(row.Worker, out var local)) pawn = local as Pawn;
            if (!guest) pawn = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer)
                .FirstOrDefault(p => p.thingIDNumber == row.Worker);
            if (pawn == null || pawn.Map != map || pawn.Faction != Faction.OfPlayer ||
                (!guest && !pawn.IsColonist && !pawn.IsColonyMech))
                throw new InvalidDataException(RimText.Get("指定的工作者不在本殖民地。"));
        }
        var output = Slot(map, row.OutputId, guest);
        var include = Slot(map, row.IncludeId, guest);
        if (row.OutputId != 0 && output == null || row.IncludeId != 0 && include == null)
            throw new InvalidDataException(RimText.Get("指定的存储位置不可用。"));
        // A recipe can have non-configurable exclusions and custom filter options outside
        // the UI. Start from its real allowances and change only the controls we mirror.
        var filter = new ThingFilter();
        filter.CopyAllowancesFrom(original ?? recipe.defaultIngredientFilter);
        filter.AllowedHitPointsPercents = new(row.Filter.HitPoints.Min, row.Filter.HitPoints.Max);
        filter.AllowedQualityLevels = new((QualityCategory)row.Filter.Quality.Min, (QualityCategory)row.Filter.Quality.Max);
        foreach (var allowed in filter.AllowedThingDefs.ToArray())
            if (Array.BinarySearch(row.Filter.Allowed, allowed.defName, StringComparer.Ordinal) < 0)
                filter.SetAllow(allowed, false);
        foreach (string name in row.Filter.Allowed)
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail(name);
            if (def == null || (!guest && recipe.fixedIngredientFilter != null &&
                !recipe.fixedIngredientFilter.Allows(def) && !recipe.defaultIngredientFilter.Allows(def) &&
                original?.Allows(def) != true))
                throw new InvalidDataException(RimText.Get("清单所选材料不符合配方限制。"));
            if (!filter.Allows(def)) filter.SetAllow(def, true);
        }
        foreach (var special in DefDatabase<SpecialThingFilterDef>.AllDefsListForReading)
            if (special.configurable && !filter.Allows(special) &&
                Array.BinarySearch(row.Filter.BlockedSpecial, special.defName, StringComparer.Ordinal) < 0)
                filter.SetAllow(special, true);
        foreach (string name in row.Filter.BlockedSpecial)
        {
            if (DefDatabase<SpecialThingFilterDef>.GetNamedSilentFail(name) is not { configurable: true } def)
                throw new InvalidDataException(RimText.Get("材料筛选选项不可用。"));
            filter.SetAllow(def, false);
        }
        return new(row, pawn, output, include, filter);
    }

    private static void SetFields(Bill_Production bill, Prepared ready)
    {
        var row = ready.Row;
        bill.suspended = row.Has(Options.Suspended);
        bill.pauseWhenSatisfied = row.Has(Options.PauseWhenSatisfied);
        bill.includeEquipped = row.Has(Options.IncludeEquipped);
        bill.includeTainted = row.Has(Options.IncludeTainted);
        bill.limitToAllowedStuff = row.Has(Options.LimitToAllowedStuff);
        bill.paused = row.Has(Options.Paused);
        bill.repeatMode = row.Mode switch
        {
            Repeat.Forever => BillRepeatModeDefOf.Forever,
            Repeat.Target => BillRepeatModeDefOf.TargetCount,
            _ => BillRepeatModeDefOf.RepeatCount
        };
        bill.repeatCount = row.Times;
        bill.targetCount = row.Target;
        bill.unpauseWhenYouHave = row.Unpause;
        bill.ingredientSearchRadius = row.Radius;
        bill.allowedSkillRange = new(row.MinSkill, row.MaxSkill);
        bill.hpRange = new(row.HitPoints.Min, row.HitPoints.Max);
        bill.qualityRange = new((QualityCategory)row.Quality.Min, (QualityCategory)row.Quality.Max);
        var mode = row.Output switch
        {
            Store.Floor => BillStoreModeDefOf.DropOnFloor,
            Store.Specific => BillStoreModeDefOf.SpecificStockpile,
            _ => BillStoreModeDefOf.BestStockpile
        };
        if (bill.GetStoreMode() != mode || !ReferenceEquals(bill.GetSlotGroup(), ready.Output))
            bill.SetStoreMode(mode, ready.Output);
        if (!ReferenceEquals(bill.GetIncludeSlotGroup(), ready.Include)) bill.SetIncludeGroup(ready.Include);
        switch (row.Worker)
        {
            case -3: bill.SetAnyNonMechRestriction(); break;
            case -2: bill.SetAnyMechRestriction(); break;
            case -1: bill.SetAnySlaveRestriction(); break;
            case 0: bill.SetAnyPawnRestriction(); break;
            default: bill.SetPawnRestriction(ready.Worker); break;
        }
        CustomName(bill) = row.Name.Length == 0 ? null! : row.Name;
        if (!ReplicaZoneSync.MatchesBillFilter(bill.ingredientFilter, row.Filter))
            bill.ingredientFilter.CopyAllowancesFrom(ready.Filter);
    }

    // Resolve the recipe and workbench before changing a bill.
    public static string? Execute(Map map, RemoteCommandPacket cmd)
    {
        if (map.Disposed || ReplicaClientManager.IsReplicaMap(map) || cmd.Kind != RemoteCommandKind.EditBill ||
            cmd.BillEdit is not { Valid: true } edit || cmd.RequestId.Length is < 1 or > 64 ||
            string.IsNullOrEmpty(cmd.SenderPlayerId) ||
            !string.Equals(ReplicaHostSampler.FriendlyStreamKey(map), cmd.SettlementKey, StringComparison.OrdinalIgnoreCase))
            return RimText.Get("工作台指令无效。");
        var table = Worktables(map).FirstOrDefault(t => t.thingIDNumber == edit.ThingId);
        if (table == null) return RimText.Get("工作台已移走。");
        Cursors.GetValue(map, static _ => new Cursor()).Next = table.thingIDNumber;
        Table current;
        try { current = Publish(table); }
        catch (InvalidDataException) { return RimText.Get("此工作台含有不支持的清单，请由房主操作。"); }
        switch (edit.Check(current, cmd.RequestId))
        {
            case ReplicaBillEdit.Result.Duplicate: return null;
            case ReplicaBillEdit.Result.Outdated: return RimText.Get("清单已被房主或其他玩家修改，请重试。");
        }

        var stack = table.BillStack;
        var existing = stack.Bills.Cast<Bill_Production>().ToDictionary(b => LoadId(b) + 1);
        var order = new List<(Bill_Production Bill, Prepared? Ready)>();
        try
        {
            var catalog = BillCatalog();
            var before = Decode(current.Data, catalog);
            var after = Decode(edit.Data, catalog, editing: true);
            if (!PreservesHostRows(before, after)) return HostOnlyMessage;
            var rowsById = before.ToDictionary(r => r.Id);
            foreach (var row in after)
            {
                Bill_Production bill;
                if (row.Id > 0)
                {
                    if (!existing.TryGetValue(row.Id, out var old) || old.recipe.defName != row.Recipe)
                        return RimText.Get("清单条目已变化，请重试。");
                    bill = old;
                    // Reorders and edits to another row must not call mod setters or replace a
                    // custom ingredient filter on a retained, unchanged production order.
                    if (rowsById[row.Id].SameSettings(row))
                    {
                        order.Add((bill, null));
                        continue;
                    }
                }
                else
                {
                    var recipe = DefDatabase<RecipeDef>.GetNamedSilentFail(row.Recipe);
                    if (recipe == null || !table.def.AllRecipes.Contains(recipe) || !recipe.AvailableNow ||
                        !recipe.AvailableOnNow(table) || recipe.MakeNewBill() is not Bill_Production created)
                        return RimText.Get("该工作台目前无法制作此配方。");
                    bill = created;
                }
                if (HasHostOnlyState(bill)) return HostOnlyMessage;
                if (row.Name != (CustomName(bill) ?? string.Empty) &&
                    (row.Name.Any(char.IsControl) || row.Name.IndexOfAny(['<', '>']) >= 0))
                    return RimText.Get("清单名称不支持控制字符和富文本。");
                if (row.Mode == Repeat.Target && !bill.recipe.WorkerCounter.CanCountProducts(bill))
                    return RimText.Get("该配方不支持目标数量。");
                order.Add((bill, Prepare(map, row, bill.recipe, false, bill.ingredientFilter)));
            }
            // New permanent host IDs can take more bytes than the guest's temporary
            // handles. Check the actual outbound table before changing the live stack.
            if (after.Any(row => row.Id < 0))
            {
                for (int i = 0; i < after.Length; i++)
                    if (after[i].Id < 0) after[i] = after[i] with { Id = checked(LoadId(order[i].Bill) + 1) };
                _ = Encode(after, catalog);
            }
        }
        catch (InvalidDataException ex) { return string.Format(RimText.Get("生产清单未更改：{0}"), ex.Message); }

        // Preserve live bill references, including unfinished products and existing worker jobs.
        var retained = order.Select(x => x.Bill).ToHashSet();
        foreach (var old in stack.Bills.ToArray()) if (!retained.Contains(old)) stack.Delete(old);
        for (int i = 0; i < order.Count; i++)
        {
            var (bill, ready) = order[i];
            if (ready is { Row.Id: < 0 }) stack.AddBill(bill);
            int at = stack.IndexOf(bill);
            if (at != i) stack.Reorder(bill, i - at);
            if (ready != null) SetFields(bill, ready);
        }
        Publish(table, cmd.RequestId);
        return null;
    }
}
