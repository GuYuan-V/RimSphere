using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;
using static RimSphere.Protocol.ReplicaBills;

namespace RimSphere.Client.Replica;

/// <summary>Project host work orders into the native worktable. Never run a production job on the viewer.</summary>
internal static partial class ReplicaBillSync
{
    private static string HostOnlyMessage => RimText.Get("这项生产清单含有模组专用设置或特殊引用，请由房主修改。");
    private static readonly AccessTools.FieldRef<Bill, int> LoadId = AccessTools.FieldRefAccess<Bill, int>("loadID");
    private static readonly AccessTools.FieldRef<Bill_Production, string> CustomName =
        AccessTools.FieldRefAccess<Bill_Production, string>("playerCustomName");
    private static readonly AccessTools.FieldRef<Dialog_BillConfig, Bill_Production> DialogBill =
        AccessTools.FieldRefAccess<Dialog_BillConfig, Bill_Production>("bill");
    private static readonly ConditionalWeakTable<ThingFilter, ReplicaStorageFilter> Filters = new();
    private sealed record EncodedStack(Row[] Rows, byte[] Data, IngredientCatalog Catalog);
    private static readonly ConditionalWeakTable<Building_WorkTable, EncodedStack> Encoded = new();
    private static IngredientCatalog? _catalog;
    private static object? _catalogSource;
    private static int _catalogCount;
    private static readonly Dictionary<int, Table> Latest = new();
    private static readonly Dictionary<int, View> Views = new();
    private static Map? _map;
    private static bool _built;
    private static long _nextPoll;

    private sealed class View(Building_WorkTable table)
    {
        public readonly Building_WorkTable Table = table;
        public readonly Dictionary<Bill, int> Ids = new(ReferenceEqualityComparer.Instance);
        public readonly HashSet<int> HostOnly = [];
        public long Revision;
        public int TempId;
        public byte[] Baseline = [];
        public Pending? Sent;
        public bool Incomplete;
        public long LastOpen;
    }

    private sealed record Pending(string Token, long At, Bill[] Order);

    // Called on the game thread, after all mod and implied definitions have loaded.
    private static IngredientCatalog BillCatalog()
    {
        var defs = DefDatabase<ThingDef>.AllDefsListForReading;
        if (_catalog == null || !ReferenceEquals(_catalogSource, defs) || _catalogCount != defs.Count)
        {
            _catalog = new IngredientCatalog(defs.Select(d => d.defName)
                .Where(s => s is { Length: > 0 and <= 256 } && !s.Any(char.IsControl)));
            _catalogSource = defs;
            _catalogCount = defs.Count;
        }
        return _catalog;
    }

    // Use only local, already loaded types. No name or constructor is supplied by a peer.
    // Fortified's environmental order delegates its checks to the host bench and recipe.
    // If a later version adds instance state, it falls back to the same protection as any
    // other custom bill. Normal mod recipes using the game's production types remain editable.
    private static bool HasHostOnlyState(Bill_Production bill)
    {
        if (bill.precept != null || bill.xenogerm != null || !bill.globalStyle || bill.style != null ||
            bill.graphicIndexOverride != null || bill.ingredientFilter?.GetType() != typeof(ThingFilter)) return true;
        var type = bill.GetType();
        if (type.Assembly == typeof(Bill_Production).Assembly) return false;
        return type.FullName != "Fortified.Bill_Production_Environmental" ||
               type.Assembly.GetName().Name != "Fortified" || type.BaseType != typeof(Bill_Production) ||
               type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                   System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly).Length != 0;
    }

    private static ReplicaStorageFilter ReadFilter(ThingFilter filter)
    {
        if (Filters.TryGetValue(filter, out var found) && ReplicaZoneSync.MatchesBillFilter(filter, found))
            return found;
        var next = ReplicaZoneSync.ReadBillFilter(filter);
        Filters.AddOrUpdate(filter, next);
        return next;
    }

    private static int IdOf(Thing thing, bool guest) => guest
        ? ReplicaClientManager.TryGetRemoteId(thing, out int id) ? id : throw new InvalidDataException(RimText.Get("未找到远程对象。"))
        : thing.thingIDNumber;

    private static int GroupId(ISlotGroup? group, bool guest) => group switch
    {
        null => 0,
        SlotGroup { parent: Zone_Stockpile z } => -(guest ? ReplicaZoneSync.BillZoneId(z) : z.ID) - 1,
        SlotGroup { parent: Building_Storage building } => IdOf(building, guest),
        _ => throw new InvalidDataException(RimText.Get("该仓储组暂不支持同步。"))
    };

    private static Row ReadRow(Bill_Production bill, View? view)
    {
        bool guest = view != null;
        int id;
        if (view == null) id = checked(LoadId(bill) + 1);
        else if (!view.Ids.TryGetValue(bill, out id)) view.Ids[bill] = id = --view.TempId;
        bool hostOnly = HasHostOnlyState(bill);
        if (guest && hostOnly) throw new InvalidDataException(HostOnlyMessage);
        if (view != null) hostOnly = view.HostOnly.Contains(id);
        int worker = bill.PawnRestriction != null ? IdOf(bill.PawnRestriction, guest) :
            bill.SlavesOnly ? -1 : bill.MechsOnly ? -2 : bill.NonMechsOnly ? -3 : 0;
        Options flags = (bill.suspended ? Options.Suspended : 0) |
            (bill.pauseWhenSatisfied ? Options.PauseWhenSatisfied : 0) |
            (bill.includeEquipped ? Options.IncludeEquipped : 0) | (bill.includeTainted ? Options.IncludeTainted : 0) |
            (bill.limitToAllowedStuff ? Options.LimitToAllowedStuff : 0) | (bill.paused ? Options.Paused : 0) |
            (hostOnly ? Options.HostOnly : 0);
        var mode = bill.repeatMode == BillRepeatModeDefOf.Forever ? Repeat.Forever :
            bill.repeatMode == BillRepeatModeDefOf.TargetCount ? Repeat.Target :
            bill.repeatMode == BillRepeatModeDefOf.RepeatCount ? Repeat.Count :
            throw new InvalidDataException(RimText.Get("不支持该配方的重复模式。"));
        var output = bill.GetStoreMode() == BillStoreModeDefOf.SpecificStockpile ? Store.Specific :
            bill.GetStoreMode() == BillStoreModeDefOf.DropOnFloor ? Store.Floor :
            bill.GetStoreMode() == BillStoreModeDefOf.BestStockpile ? Store.Best :
            throw new InvalidDataException(RimText.Get("不支持该配方的存放模式。"));
        return new Row(id, bill.recipe.defName, flags, mode, bill.repeatCount, bill.targetCount,
            bill.unpauseWhenYouHave, bill.ingredientSearchRadius, worker, (byte)bill.allowedSkillRange.min,
            (byte)bill.allowedSkillRange.max, output, GroupId(bill.GetSlotGroup(), guest),
            GroupId(bill.GetIncludeSlotGroup(), guest), new(bill.hpRange.min, bill.hpRange.max),
            new((byte)bill.qualityRange.min, (byte)bill.qualityRange.max), CustomName(bill) ?? string.Empty,
            ReadFilter(bill.ingredientFilter));
    }

    private static byte[] ReadTable(Building_WorkTable table, View? view)
    {
        var stack = table.BillStack;
        var rows = new Row[stack.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            if (stack[i] is not Bill_Production bill) throw new InvalidDataException(RimText.Get("不支持特殊生产清单。"));
            rows[i] = ReadRow(bill, view);
        }
        // ReadFilter reuses immutable arrays only after checking the live ThingFilter.
        // Avoid re-encoding thousands of names on every poll of an unchanged table.
        var catalog = BillCatalog();
        if (Encoded.TryGetValue(table, out var last) && last.Catalog == catalog &&
            rows.AsSpan().SequenceEqual(last.Rows)) return last.Data;
        var bytes = Encode(rows, catalog);
        Encoded.AddOrUpdate(table, new(rows, bytes, catalog));
        return bytes;
    }

    public static void Clear()
    {
        _map = null;
        _built = false;
        _nextPoll = 0;
        Latest.Clear();
        Views.Clear();
    }

    public static void Apply(Map map, ReplicaBills? state)
    {
        if (state == null || !ReplicaClientManager.IsReplicaMap(map) || map.Disposed ||
            !ReferenceEquals(map.Parent, ReplicaClientManager.ActiveParent)) return;
        if (_map != map) { Clear(); _map = map; }
        foreach (var table in state.Tables)
            if (!Latest.TryGetValue(table.ThingId, out var old) || table.Revision > old.Revision)
                Latest[table.ThingId] = table;
        if (_built) BindTables(map);
    }

    public static void OnBuilt(Map map)
    {
        if (!ReplicaClientManager.IsReplicaMap(map) || map.Disposed) return;
        _map = map;
        _built = true;
        BindTables(map);
    }

    private static void BindTables(Map map)
    {
        foreach (var (id, state) in Latest.ToArray())
        {
            if (!ReplicaClientManager.TryResolveRemoteThing(id, out var local) ||
                local is not Building_WorkTable bench || !bench.Spawned || bench.Map != map)
            {
                if (Views.Remove(id)) Latest.Remove(id);
                continue;
            }
            if (!Views.TryGetValue(id, out var view) || view.Table != bench) Views[id] = view = new(bench);
            if (state.Revision <= view.Revision && !view.Incomplete) continue;
            try { Bind(view, state); }
            catch (Exception ex)
            {
                view.Incomplete = true;
                Log.WarningOnce($"[RimSphere] 无法同步工作台清单：{ex.Message}", 508101);
            }
        }
    }

    // Associate a local bill with its host row.
    private static void Bind(View view, Table state)
    {
        var rows = Decode(state.Data, BillCatalog());
        bool keepInput = false;
        if (view.Sent is { } sent)
        {
            view.Sent = null;
            if (sent.Token == state.AcceptedRequest && rows.Length == sent.Order.Length)
            {
                // An add can be followed by further edits before the host assigns its permanent ID.
                keepInput = !ReadTable(view.Table, view).AsSpan().SequenceEqual(view.Baseline);
                for (int i = 0; i < rows.Length; i++)
                    if (sent.Order[i].recipe.defName == rows[i].Recipe) view.Ids[sent.Order[i]] = rows[i].Id;
            }
            else Messages.Message(RimText.Get("房主的清单已变化，已重新同步。"), MessageTypeDefOf.RejectInput, false);
        }
        if (keepInput)
        {
            view.Revision = state.Revision;
            view.Baseline = state.Data;
            return;
        }

        var stack = view.Table.BillStack;
        var order = new List<Bill_Production>();
        var identities = new Dictionary<Bill, int>(ReferenceEqualityComparer.Instance);
        var current = view.Ids.ToDictionary(kv => kv.Value, kv => kv.Key);
        foreach (var row in rows)
        {
            var recipe = DefDatabase<RecipeDef>.GetNamedSilentFail(row.Recipe) ??
                         throw new InvalidDataException(RimText.Get("本机缺少配方 ") + row.Recipe);
            // Do not allocate world IDs or invoke work/recipe execution when displaying a host bill.
            if (current.GetValueOrDefault(row.Id) is not Bill_Production bill || bill.recipe != recipe ||
                HasHostOnlyState(bill))
            {
                bill = recipe.UsesUnfinishedThing ? new Bill_ProductionWithUft() : new Bill_Production();
                bill.recipe = recipe;
                bill.ingredientFilter = new ThingFilter();
                LoadId(bill) = -row.Id;
            }
            bill.billStack = stack;
            bill.deleted = false;
            SetFields(bill, Prepare(view.Table.Map, row, recipe, true));
            order.Add(bill);
            identities[bill] = row.Id;
        }
        foreach (Bill old in stack.Bills) if (!identities.ContainsKey(old)) old.deleted = true;
        stack.Bills.Clear();
        stack.Bills.AddRange(order);
        view.Ids.Clear();
        foreach (var (bill, id) in identities) view.Ids.Add(bill, id);
        view.HostOnly.Clear();
        foreach (var row in rows) if (row.Has(Options.HostOnly)) view.HostOnly.Add(row.Id);
        view.Revision = state.Revision;
        view.Baseline = ReadTable(view.Table, view);
        view.Incomplete = !state.Data.AsSpan().SequenceEqual(view.Baseline);
    }

    public static void Tick()
    {
        long now = Environment.TickCount64;
        if (now < _nextPoll || !_built || _map == null || _map != ReplicaClientManager.ActiveMap ||
            _map.Disposed || !RimSphereRuntime.IsConnected) return;
        _nextPoll = now + 150;
        var dialog = Find.WindowStack?.WindowOfType<Dialog_BillConfig>();
        var openStack = dialog == null ? null : DialogBill(dialog)?.billStack;
        // Dubs can edit more than one selected bench and need not draw the native tab.
        // Observe its open window without taking a dependency on a third-party assembly.
        bool multiTable = Find.WindowStack?.Windows.Any(w =>
            w.GetType().FullName == "DubsMintMenus.MainTabWindow_MintBillMenu") == true;
        foreach (var (id, view) in Views)
        {
            if (!view.Table.Spawned || view.Table.Map != _map || view.Incomplete) continue;
            if (view.Sent is { } sent)
            {
                if (now - sent.At < 5000) continue;
                view.Sent = null;
                Restore(id, view, RimText.Get("未收到清单确认，已恢复房主设置。"));
                continue;
            }
            if (multiTable && Find.Selector.IsSelected(view.Table)) view.LastOpen = now;
            if (now - view.LastOpen > 1000 && view.Table.BillStack != openStack && view.Table.BillStack.Count == view.Ids.Count &&
                !Find.Selector.IsSelected(view.Table)) continue;
            try
            {
                var data = ReadTable(view.Table, view);
                if (data.AsSpan().SequenceEqual(view.Baseline)) continue;
                if (!CanEdit(view.Table)) { Restore(id, view, RimText.Get("没有更改生产清单的权限。")); continue; }
                if (view.HostOnly.Count != 0 && !PreservesHostRows(Decode(view.Baseline, BillCatalog()),
                    Decode(data, BillCatalog(), editing: true)))
                {
                    Restore(id, view, HostOnlyMessage);
                    continue;
                }
                string request = Guid.NewGuid().ToString("N")[..16];
                view.Sent = new(request, now, view.Table.BillStack.Bills.ToArray());
                view.Baseline = data;
                RimSphereRuntime.Transport.Send(new RemoteCommandPacket
                {
                    Kind = RemoteCommandKind.EditBill, RequestId = request,
                    SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                    BillEdit = new() { ThingId = id, BaseRevision = view.Revision, Data = data }
                });
            }
            catch (Exception ex) { Restore(id, view, string.Format(RimText.Get("清单不能同步：{0}"), ex.Message)); }
        }
    }

    private static void Restore(int id, View view, string message)
    {
        view.Sent = null;
        try { Bind(view, Latest[id]); }
        catch { view.Incomplete = true; }
        Messages.Message(message, MessageTypeDefOf.RejectInput, false);
    }

    internal static bool CanEdit(Building_WorkTable table) =>
        table.Map == _map && _map == ReplicaClientManager.ActiveMap && RimSphereRuntime.IsConnected &&
        _map?.Parent is LiveReplicaMapParent parent && parent.SettlementKey == ReplicaClientManager.ActiveSettlementKey &&
        ReplicaClientManager.CurrentPermissions.CanManageBillsAndForbid() &&
        ReplicaClientManager.TryGetRemoteId(table, out int id) && Views.TryGetValue(id, out var view) &&
        !view.Incomplete && view.Table == table && view.Revision > 0;

    private static bool IsHostOnlyProjection(Bill bill) =>
        _map != null && bill.billStack?.billGiver is Building_WorkTable bench && bench.Map == _map &&
        ReplicaClientManager.TryGetRemoteId(bench, out int id) && Views.TryGetValue(id, out var view) &&
        view.Ids.TryGetValue(bill, out int row) && view.HostOnly.Contains(row);

    // A copy of a partial projection would lose its host-only fields.
    [HarmonyPatch(typeof(Bill), "CanCopy", MethodType.Getter)]
    private static class ProtectClipboard
    {
        private static void Postfix(Bill __instance, ref bool __result)
        {
            if (__result && IsHostOnlyProjection(__instance)) __result = false;
        }
    }

    // Drawing Bill.BaseColor calls ShouldDoNow, which normally updates paused based on
    // an inventory count. Only the host can set that flag, even while a dialog is open.
    [HarmonyPatch(typeof(Bill_Production), nameof(Bill_Production.ShouldDoNow))]
    private static class ReadOnlyStatus
    {
        private static bool Prefix(Bill_Production __instance, ref bool __result)
        {
            if (_map == null || __instance.billStack?.billGiver is not Building_WorkTable table ||
                table.Map != _map || !ReplicaClientManager.IsReplicaMap(table.Map)) return true;
            __result = !__instance.suspended && (__instance.repeatMode == BillRepeatModeDefOf.Forever ||
                (__instance.repeatMode == BillRepeatModeDefOf.RepeatCount && __instance.repeatCount > 0) ||
                (__instance.repeatMode == BillRepeatModeDefOf.TargetCount && !__instance.paused &&
                 __instance.recipe.WorkerCounter.CountProducts(__instance) < __instance.targetCount));
            return false;
        }
    }

    // A viewer may read the host's orders even before they have permission to modify them.
    // Protect both the tab and its independent detail dialog, including during initial loading.
    [HarmonyPatch]
    private static class NativePanel
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(ITab_Bills), "FillTab");
            yield return AccessTools.DeclaredMethod(typeof(Dialog_BillConfig), nameof(Dialog_BillConfig.DoWindowContents));
        }

        // NiceBillTab replaces FillTab in a prefix. Apply permission gating before it runs.
        [HarmonyPriority(Priority.First)]
        private static void Prefix(object __instance, out bool __state)
        {
            __state = false;
            if (ReplicaClientManager.ActiveParent == null) return;
            var order = __instance is Dialog_BillConfig dialog ? DialogBill(dialog) : null;
            var table = order != null ? order.billStack?.billGiver as Building_WorkTable
                : Find.Selector.SingleSelectedThing as Building_WorkTable;
            if (table == null || !ReplicaClientManager.IsReplicaMap(table.Map)) return;
            if (!CanEdit(table) || order != null && IsHostOnlyProjection(order))
            {
                __state = GUI.enabled;
                GUI.enabled = false;
            }
            else if (ReplicaClientManager.TryGetRemoteId(table, out int id) && Views.TryGetValue(id, out var view))
                view.LastOpen = Environment.TickCount64;
        }

        private static void Finalizer(bool __state)
        {
            if (__state) GUI.enabled = true;
        }
    }
}

internal static partial class ReplicaZoneSync
{
    internal static int BillZoneId(Zone zone) => Local.First(pair => pair.Value.Zone == zone).Key;
    internal static SlotGroup? BillStockpile(int id) => (Local.GetValueOrDefault(id)?.Zone as Zone_Stockpile)?.slotGroup;
    internal static ReplicaStorageFilter ReadBillFilter(ThingFilter filter) => CaptureFilter(filter);
    internal static bool MatchesBillFilter(ThingFilter filter, ReplicaStorageFilter value) => Matches(filter, value);
}
