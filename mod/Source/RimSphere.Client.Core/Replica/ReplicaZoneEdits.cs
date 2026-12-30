using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaZoneSync
{
    private sealed class LocalZone(object target, ReplicaZones.Row row)
    {
        public readonly object Target = target;
        public Zone Zone => (Zone)Target;
        public bool DirtyShelf;
        public int[] Members = [];
        public ReplicaZones.Row Row = row;      // most recent authoritative state
        public ReplicaZones.Row Baseline = row; // native UI state after last projection or send
        public string? Pending;
        public long SentAt;
        public bool Refresh;
    }

    private static long _nextPoll;

    private static bool Changed(LocalZone item) => item.Target switch
    {
        MirrorGrowing crop => crop.allowCut != item.Baseline.AllowCut || crop.allowSow != item.Baseline.AllowSow ||
                              crop.PlantDefToGrow.defName != item.Baseline.Plant,
        MirrorStockpile stock => stock.FilterChanged || Priority(stock) != item.Baseline.Priority,
        Building_Storage shelf => item.DirtyShelf || (byte)shelf.settings.Priority != item.Baseline.Priority,
        StorageGroup group => item.DirtyShelf || (byte)group.GetStoreSettings().Priority != item.Baseline.Priority,
        _ => false
    };

    // Filtering a category can generate thousands of callbacks in the same GUI event.
    // Coalesce them, and allow just one in-flight edit per native zone. New input remains
    // in the view and is compared with the last sent values once the host acknowledges.
    public static void Tick()
    {
        long now = Environment.TickCount64;
        if (now < _nextPoll || _map == null || !Active(_map) || !RimSphereRuntime.IsConnected) return;
        _nextPoll = now + 100;
        PollAssignments(_map, now);
        Poll(Local, now);
        Poll(Shelves, now);
        Poll(Groups, now);
    }

    // Compare the edited zone with its last received state.
    private static void Poll(Dictionary<int, LocalZone> entries, long now)
    {
        foreach (var item in entries.Values)
        {
            if (item.Target is Building_Storage building && (!IsShelf(building, _map!) ||
                !ReplicaClientManager.TryResolveRemoteThing(item.Row.Id, out var mapped) || !ReferenceEquals(mapped, building))) continue;
            if (item.Pending != null)
            {
                if (now - item.SentAt < 5000) continue;
                item.Pending = null;
                Restore(item);
                Messages.Message(RimText.Get("区域操作尚未收到房主确认，已恢复最近同步的设置。"), MessageTypeDefOf.RejectInput, false);
                continue;
            }
            if (!Changed(item) || item.Target is Zone { CellCount: 0 }) continue;
            if (item.Target is StorageGroup group && !BoundGroup(group, item)) continue;
            try
            {
                if (!ReplicaClientManager.CurrentPermissions.CanManageZonesAndStorage())
                {
                    Restore(item);
                    Messages.Message(RimText.Get("房主尚未授予区域管理权限。"), MessageTypeDefOf.RejectInput, false);
                    continue;
                }
                var prior = item.Baseline;
                var current = item.Target switch
                {
                    MirrorGrowing crop => prior with
                    {
                        Plant = crop.PlantDefToGrow.defName, AllowCut = crop.allowCut, AllowSow = crop.allowSow
                    },
                    MirrorStockpile stock => prior with
                    {
                        Priority = Priority(stock),
                        Filter = stock.FilterChanged ? CaptureFilter(stock.settings.filter) : prior.Filter
                    },
                    Building_Storage shelf => prior with
                    {
                        Priority = (byte)shelf.settings.Priority,
                        Filter = item.DirtyShelf ? CaptureFilter(shelf.settings.filter) : prior.Filter
                    },
                    StorageGroup linked => prior with
                    {
                        Priority = (byte)linked.GetStoreSettings().Priority,
                        Filter = item.DirtyShelf ? CaptureFilter(linked.GetStoreSettings().filter) : prior.Filter
                    },
                    _ => prior
                };
                var edit = ReplicaZoneEdit.Difference(prior, current);
                if (item.Target is MirrorStockpile s) s.FilterChanged = false;
                item.DirtyShelf = false;
                if (edit is { FilterChanged: true } && item.Target is IStoreSettingsParent destination)
                {
                    // Native category/clipboard actions can also touch hidden or non-storable
                    // descendants. Only send settings editable for this destination.
                    var parent = destination.GetParentStoreSettings().filter;
                    bool Allowed(string name) => DefDatabase<ThingDef>.GetNamedSilentFail(name) is { } def && parent.Allows(def);
                    bool Visible(string name) => DefDatabase<SpecialThingFilterDef>.GetNamedSilentFail(name)
                        is { configurable: true } def && parent.hiddenSpecialFilters?.Contains(def) != true;
                    edit = edit with
                    {
                        Allow = edit.Allow.Where(Allowed).ToArray(),
                        Disallow = edit.Disallow.Where(Allowed).ToArray(),
                        AllowSpecial = edit.AllowSpecial.Where(Visible).ToArray(),
                        DisallowSpecial = edit.DisallowSpecial.Where(Visible).ToArray()
                    };
                }
                if (edit == null || (!edit.Storage && !edit.Growing)) { item.Refresh = true; continue; }
                if (item.Target is Building_Storage b)
                    edit = edit with { Action = ZoneAction.ShelfSettings, Name = b.def.defName };
                if (item.Target is StorageGroup)
                    edit = edit with { Action = ZoneAction.GroupSettings, ExpectedMembers = item.Members };

                var cmd = new RemoteCommandPacket
                {
                    Kind = RemoteCommandKind.EditZone,
                    RequestId = Guid.NewGuid().ToString("N")[..12],
                    SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                    ZoneEdit = edit
                };
                if (!RimSphereRuntime.Transport.Send(cmd)) throw new IOException(RimText.Get("网络发送队列已满"));
                item.Baseline = current;
                item.SentAt = now;
                item.Pending = cmd.RequestId;
            }
            catch (Exception ex)
            {
                Restore(item);
                Messages.Message(string.Format(RimText.Get("区域修改发送失败，{0}"), ex.Message), MessageTypeDefOf.RejectInput, false);
            }
        }
    }

    public static void OnReply(RemoteReplyPacket reply)
    {
        if (_map == null || !Active(_map) || reply.SettlementKey != ReplicaClientManager.ActiveSettlementKey) return;
        if (ReplyAssignment(_map, reply)) return;
        foreach (var item in Local.Values.Concat(Shelves.Values).Concat(Groups.Values))
        {
            if (item.Pending == null || item.Pending != reply.RequestId) continue;
            item.Pending = null;
            if (!reply.Success) Restore(item);
            else item.Refresh = true; // accept the forced host update even for an idempotent request
            return;
        }
    }

    public static string? Execute(Map map, RemoteCommandPacket cmd)
    {
        if (map.Disposed || ReplicaClientManager.IsReplicaMap(map) || cmd.Kind != RemoteCommandKind.EditZone ||
            cmd.ZoneEdit is not { } edit || !edit.Valid()) return RimText.Get("区域操作无效。");
        if (edit.RequiresPawnControl) return AssignHost(map, cmd, edit);
        if (edit.GroupOperation) return ExecuteGroup(map, edit);
        if (edit.RequiresPlanning) return ExecuteShape(map, edit);
        if (edit.Action == ZoneAction.ShelfSettings)
        {
            var building = map.haulDestinationManager.AllHaulDestinationsListForReading
                .OfType<Building_Storage>().FirstOrDefault(b => b.thingIDNumber == edit.ZoneId);
            if (building == null || !IsShelf(building, map) || building.def.defName != edit.Name)
                return RimText.Get("货架不存在、已编组或不属于该殖民地。");
            return ExecuteStorage(building, edit);
        }
        var zone = map.zoneManager.AllZones.FirstOrDefault(z => z.ID == edit.ZoneId);
        if (zone == null || zone.CellCount == 0 || zone.Map != map) return RimText.Get("区域已不存在。");

        if (edit.Growing && zone is Zone_Growing crop)
        {
            if (edit.Plant != null)
            {
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(edit.Plant);
                // Same checks as the native 1.7 picker, evaluated on the host's actual map.
                if (def?.category != ThingCategory.Plant || def.plant == null ||
                    !PlantUtility.CanSowOnGrower(def, crop) || !Command_SetPlantToGrow.IsPlantAvailable(def, map))
                    return RimText.Get("该种植区当前不能种植所选作物。");
                crop.SetPlantDefToGrow(def);
            }
            if (edit.AllowSow is bool sow) crop.allowSow = sow;
            if (edit.AllowCut is bool cut) crop.allowCut = cut;
            return null;
        }
        if (!edit.Storage || zone is not Zone_Stockpile stock) return RimText.Get("区域类型与操作不匹配。");
        return ExecuteStorage(stock, edit);
    }

    private static string? ExecuteStorage(IStoreSettingsParent stock, ReplicaZoneEdit edit)
    {
        var settings = stock.GetStoreSettings();
        if (edit.FilterChanged)
        {
            var parent = stock.GetParentStoreSettings()?.filter;
            if ((edit.HitPoints != null && parent?.allowedHitPointsConfigurable == false) ||
                (edit.Quality != null && parent?.allowedQualitiesConfigurable == false))
                return RimText.Get("此储存设施不支持该筛选范围。");
            // Validate into an unowned copy. One invalid def rejects the entire edit,
            // and a category change only triggers one haulables notification on commit.
            var staged = new ThingFilter();
            staged.CopyAllowancesFrom(settings.filter);
            foreach (bool allow in new[] { false, true })
            {
                foreach (string name in allow ? edit.Allow : edit.Disallow)
                {
                    var def = DefDatabase<ThingDef>.GetNamedSilentFail(name);
                    if (def == null || (allow && parent?.Allows(def) != true))
                        return string.Format(RimText.Get("储存区不支持物品 {0}。"), name);
                    staged.SetAllow(def, allow);
                }
                foreach (string name in allow ? edit.AllowSpecial : edit.DisallowSpecial)
                {
                    var def = DefDatabase<SpecialThingFilterDef>.GetNamedSilentFail(name);
                    if (def == null || !def.configurable || parent?.hiddenSpecialFilters?.Contains(def) == true)
                        return string.Format(RimText.Get("储存区不支持筛选项 {0}。"), name);
                    staged.SetAllow(def, allow);
                }
            }
            if (edit.HitPoints is { } hp) staged.AllowedHitPointsPercents = new FloatRange(hp.Min, hp.Max);
            if (edit.Quality is { } q) staged.AllowedQualityLevels = new((QualityCategory)q.Min, (QualityCategory)q.Max);
            settings.filter.CopyAllowancesFrom(staged);
        }
        if (edit.Priority is byte priority && (byte)settings.Priority != priority)
            settings.Priority = (StoragePriority)priority;
        return null;
    }

    private static ReplicaStorageFilter CaptureFilter(ThingFilter filter)
    {
        var hp = filter.AllowedHitPointsPercents;
        var quality = filter.AllowedQualityLevels;
        string[] allowed = filter.AllowedThingDefs.Select(d => d.defName).Order(StringComparer.Ordinal).ToArray();
        string[] blocked = DefDatabase<SpecialThingFilterDef>.AllDefsListForReading
            .Where(d => d.configurable && !filter.Allows(d)).Select(d => d.defName).Order(StringComparer.Ordinal).ToArray();
        return new(allowed, blocked, new(hp.min, hp.max), new((byte)quality.min, (byte)quality.max));
    }

    private static bool Matches(ThingFilter filter, ReplicaStorageFilter? value)
    {
        var hp = filter.AllowedHitPointsPercents;
        var q = filter.AllowedQualityLevels;
        if (value == null || filter.AllowedDefCount != value.Allowed.Length ||
            hp.min != value.HitPoints.Min || hp.max != value.HitPoints.Max ||
            (byte)q.min != value.Quality.Min || (byte)q.max != value.Quality.Max) return false;
        foreach (string name in value.Allowed)
            if (!filter.Allows(DefDatabase<ThingDef>.GetNamedSilentFail(name))) return false;
        int blocked = 0;
        foreach (var def in DefDatabase<SpecialThingFilterDef>.AllDefsListForReading)
        {
            if (!def.configurable || filter.Allows(def)) continue;
            if (Array.BinarySearch(value.BlockedSpecial, def.defName, StringComparer.Ordinal) < 0) return false;
            blocked++;
        }
        return blocked == value.BlockedSpecial.Length;
    }

    private static void ProjectFilter(ThingFilter filter, ReplicaStorageFilter value)
    {
        var staged = new ThingFilter
        {
            AllowedHitPointsPercents = new(value.HitPoints.Min, value.HitPoints.Max),
            AllowedQualityLevels = new((QualityCategory)value.Quality.Min, (QualityCategory)value.Quality.Max)
        };
        foreach (string name in value.Allowed)
            if (DefDatabase<ThingDef>.GetNamedSilentFail(name) is { } def) staged.SetAllow(def, true);
        foreach (string name in value.BlockedSpecial)
            if (DefDatabase<SpecialThingFilterDef>.GetNamedSilentFail(name) is { configurable: true } def)
                staged.SetAllow(def, false);
        filter.CopyAllowancesFrom(staged);
    }
}
