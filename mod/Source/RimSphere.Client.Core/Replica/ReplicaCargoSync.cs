using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Client.UI;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using static RimSphere.Protocol.ReplicaCargo;

namespace RimSphere.Client.Replica;

/// <summary>Rebuild supported items on the replica. Keep a fallback for unknown or incomplete contents.</summary>
internal static partial class ReplicaCargoSync
{
    private sealed class Cursor { public int First = 1; }
    private static readonly ConditionalWeakTable<Map, Cursor> Cursors = new();
    private static readonly Dictionary<int, Row> Rows = new();
    // Containers already exist as buildings. Only unspawnable loose cargo needs a map marker.
    private static readonly Dictionary<IntVec3, List<Row>> LooseCargo = new();
    private static long _revision, _seen;
    private static Map? _map;
    private static CargoWindow? _window;

    public static ReplicaCargo Capture(Map map, bool initial)
    {
        var cursor = Cursors.GetValue(map, static _ => new Cursor());
        int first = initial ? 1 : cursor.First;
        var candidates = new List<Thing>();
        foreach (var item in map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver))
            if (item.thingIDNumber >= first && item is Corpse or MinifiedThing or UnfinishedThing)
                candidates.Add(item);
        foreach (var b in map.listerBuildings.allBuildingsColonist)
        {
            if (b.thingIDNumber < first) continue;
            if (b is IThingHolder || b.AllComps.Any(c => c is IThingHolder)) candidates.Add(b);
        }
        candidates.Sort(static (x, y) => x.thingIDNumber.CompareTo(y.thingIDNumber));
        // Deaths can produce many detailed bodies in a single battle. Rotate
        // complete ID intervals so repeated inspections don't fill the stream.
        int budget = !initial && map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).Count >= 12
            ? 5 * 1024 : MaxBytes;
        var page = Page(Interlocked.Increment(ref _revision), first, VisibleRows(map, candidates), budget);
        if (!initial) cursor.First = page.Next;
        return page;
    }

    private static IEnumerable<Row> VisibleRows(Map map, List<Thing> candidates)
    {
        foreach (var thing in candidates)
        {
            if (!thing.Spawned || thing.Map != map || thing.Position.Fogged(map)) continue;
            Row? row;
            try { row = Describe(thing); }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 读取特殊物品失败：{ex.Message}", 508104);
                continue;
            }
            if (row != null) yield return row;
        }
    }

    // Build the contents shown for the selected carrier.
    private static Row? Describe(Thing t)
    {
        Thing subject = t;
        Kind kind;
        var details = new StringBuilder();
        string icon = t.def.defName;
        CorpseLook? appearance = null;
        NativeInfo? native = null;
        CorpseStory? story = null;
        uint color = 0;
        switch (t)
        {
            case MinifiedThing packed when packed.InnerThing != null:
                kind = Kind.Packed;
                subject = packed.InnerThing;
                icon = subject.def.defName;
                color = PackColor(subject.DrawColor);
                native = new(subject.Stuff?.defName ?? "", subject.TryGetQuality(out var quality) ? (byte)quality : byte.MaxValue, DeathTick: UnsetDeathTick);
                if (subject.Stuff != null) details.AppendLine(RimText.Get("材料  ") + subject.Stuff.LabelCap);
                break;
            case UnfinishedThing unfinished:
                kind = Kind.Unfinished;
                color = PackColor(unfinished.DrawColor);
                if (unfinished.Recipe != null)
                {
                    icon = unfinished.Recipe.ProducedThingDef?.defName ?? icon;
                    details.AppendLine(RimText.Get("配方  ") + unfinished.Recipe.LabelCap);
                }
                if (unfinished.Creator != null) details.AppendLine(RimText.Get("制作者  ") + unfinished.Creator.LabelShort);
                if (unfinished.Initialized && float.IsFinite(unfinished.workLeft))
                    details.AppendLine(string.Format(RimText.Get("剩余工作量  {0}"), (Math.Max(0, unfinished.workLeft)).ToString("0.#")));
                if (unfinished.ingredients != null) Contents(details, unfinished.ingredients);
                break;
            case Corpse corpse when corpse.InnerPawn != null:
                kind = Kind.Corpse;
                icon = corpse.InnerPawn.def.defName;
                try
                {
                    appearance = CaptureCorpse(corpse);
                    float progress = corpse.TryGetComp<CompRottable>()?.RotProgress ?? -1f;
                    native = new(DeathTick: corpse.timeOfDeath,
                        RotProgress: float.IsFinite(progress) ? Math.Max(-1f, progress) : -1f,
                        AgeTicks: Math.Clamp(corpse.InnerPawn.ageTracker.AgeBiologicalTicks, 0, 6000000000000),
                        Body: ReplicaPawnSync.CaptureCorpseContents(corpse.InnerPawn));
                    story = CaptureCorpseStory(corpse);
                }
                catch (Exception ex)
                {
                    Log.WarningOnce($"[RimSphere] 使用默认遗体外观：{ex.Message}", 508105);
                }
                details.AppendLine(RimText.Get("种类  ") + corpse.InnerPawn.def.LabelCap);
                if (corpse.timeOfDeath != UnsetDeathTick) details.AppendLine(string.Format(RimText.Get("死亡后经过  {0} 小时"), (Math.Max(0, corpse.Age) / 2500f).ToString("0.#")));
                if (corpse.TryGetComp<CompRottable>() is { } rot)
                    details.AppendLine(rot.Stage switch { RotStage.Fresh => RimText.Get("新鲜"), RotStage.Rotting => RimText.Get("腐烂"), _ => RimText.Get("干枯") });
                break;
            case Building building when building.Faction == Faction.OfPlayer:
                kind = Kind.Container;
                var contents = new List<Thing>();
                if (building is IThingHolder holder && holder.GetDirectlyHeldThings() is { } held)
                    contents.AddRange(held);
                foreach (var comp in building.AllComps)
                    if (comp is IThingHolder child && child.GetDirectlyHeldThings() is { } things)
                        contents.AddRange(things);
                if (contents.Count == 0) return null;
                Contents(details, contents.DistinctBy(item => item.thingIDNumber));
                break;
            default: return null;
        }
        var cell = t.Position;
        string detail = ChatInbox.PlainText(details.ToString().TrimEnd().Replace("\n", " · "), 2047);
        if (native != null)
        {
            try
            {
                // Mirror the exact pair of reports used by InspectPaneFiller.
                detail = InspectText((t.GetInspectString() + "\n" + t.GetInspectStringLowPriority()).StripTags());
            }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 物品说明读取失败：{ex.Message}", 508107); }
        }
        return new Row(t.thingIDNumber, kind, (ushort)cell.x, (ushort)cell.z, t.def.defName, icon,
            ChatInbox.PlainText(subject.LabelCap, 179), detail,
            ReplicaForbidState.Read(t), Math.Max(1, t.stackCount),
            subject.def.useHitPoints ? subject.HitPoints : -1, subject.def.useHitPoints ? subject.MaxHitPoints : -1,
            appearance, color, native, story);
    }

    private static CorpseStory? CaptureCorpseStory(Corpse corpse)
    {
        var p = corpse.InnerPawn;
        string childhood = p.story?.Childhood?.defName ?? string.Empty;
        string adulthood = p.story?.Adulthood?.defName ?? string.Empty;
        string title = ChatInbox.PlainText(p.story?.title ?? string.Empty, 179);
        List<string>? desList = null;
        if (corpse.Map?.designationManager != null)
        {
            foreach (var des in corpse.Map.designationManager.AllDesignationsOn(corpse))
            {
                string dn = des?.def?.defName ?? string.Empty;
                if (dn.Length is 0 or > 128) continue;
                desList ??= new List<string>(4);
                if (!desList.Contains(dn)) desList.Add(dn);
                if (desList.Count >= 16) break;
            }
        }
        if (childhood.Length == 0 && adulthood.Length == 0 && title.Length == 0 && desList == null)
            return null;
        return new CorpseStory(childhood, adulthood, title, desList?.ToArray());
    }

    private static string InspectText(string text)
    {
        var result = new StringBuilder();
        foreach (string line in text.Split('\n'))
        {
            var clean = ChatInbox.PlainText(line, 2047 - result.Length - (result.Length > 0 ? 1 : 0));
            if (clean.Length == 0) continue;
            if (result.Length > 0) result.Append('\n');
            result.Append(clean);
            if (result.Length >= 2047) break;
        }
        return result.ToString();
    }

    private static uint PackColor(Color32 color) =>
        ((uint)color.r << 24) | ((uint)color.g << 16) | ((uint)color.b << 8) | color.a;

    private static CorpseLook CaptureCorpse(Corpse corpse)
    {
        var p = corpse.InnerPawn;
        float angle = 90f;
        Rot4 facing = p.Rotation;
        try
        {
            var renderer = p.Drawer.renderer;
            angle = renderer.BodyAngle(PawnRenderFlags.None);
            facing = renderer.LayingFacing();
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 无法读取遗体朝向：{ex.Message}", 508109);
        }
        return new(p.thingIDNumber, p.IsColonist, p.kindDef?.defName ?? string.Empty,
            ChatInbox.PlainText(p.LabelShortCap, 179), (byte)p.gender, p.playerSettings?.displayOrder ?? 0,
            p.story?.bodyType?.defName ?? "", p.story?.headType?.defName ?? "", p.story?.hairDef?.defName ?? "",
            p.story == null ? 0 : PackColor(p.story.HairColor), p.story == null ? 0 : PackColor(p.story.SkinColor),
            (byte)corpse.GetRotStage(), (byte)Math.Clamp(p.ageTracker.CurLifeStageIndex, 0, 255),
            p.health.hediffSet.HasHead, facing.IsValid ? facing.AsByte : Rot4.South.AsByte,
            float.IsFinite(angle) ? angle % 360f : 90f);
    }

    private static void Contents(StringBuilder text, IEnumerable<Thing> things)
    {
        int count = 0;
        foreach (var item in things)
        {
            if (item == null || item.Destroyed) continue;
            count++;
            if (count <= 24) text.AppendLine(ChatInbox.PlainText(item.LabelCap, 74));
        }
        if (count > 24) text.AppendLine(string.Format(RimText.Get("另有 {0} 堆"), count - 24));
    }

    public static void Apply(Map map, ReplicaCargo? state)
    {
        if (state == null || map.Disposed || !ReplicaClientManager.IsReplicaMap(map) ||
            !ReferenceEquals(map.Parent, ReplicaClientManager.ActiveParent)) return;
        if (_map != map) { Clear(); _map = map; }
        if (state.Revision <= _seen || state.Rows.Any(r => r.X >= map.Size.x || r.Z >= map.Size.z)) return;
        _seen = state.Revision;
        var present = new HashSet<int>();
        foreach (var row in state.Rows)
        {
            present.Add(row.Id);
            Rows[row.Id] = row with
            {
                Label = ChatInbox.PlainText(row.Label, 179),
                Detail = row.Native == null ? ChatInbox.PlainText(row.Detail, 2047) : InspectText(row.Detail)
            };
        }
        foreach (int id in Rows.Keys.Where(i => i >= state.First && i <= state.Last && !present.Contains(i)).ToArray())
            Rows.Remove(id);
        RefreshCargo(map);
    }

    private static void RefreshCargo(Map map)
    {
        ReplicaFallenColonists.Sync(map, Rows);
        SyncPacked(map);
        foreach (var id in Visuals.Keys.Where(id => !Rows.ContainsKey(id)).ToArray())
            Visuals.Remove(id);
        LooseCargo.Clear();
        foreach (var row in Rows.Values)
        {
            if (row.Type == Kind.Container || ReplicaFallenColonists.HasNativeCorpse(row.Id) || Packed.ContainsKey(row.Id)) continue;
            var cell = new IntVec3(row.X, 0, row.Z);
            if (!LooseCargo.TryGetValue(cell, out var group)) LooseCargo[cell] = group = [];
            group.Add(row);
        }
    }

    public static void OnBuilt(Map map)
    {
        if (map != _map) return;
        RefreshCargo(map);
        Tick();
    }

    public static void Tick()
    {
        if (_window == null) return;
        if (Find.WindowStack?.IsOpen(_window) != true) { _window = null; return; }
        if (!CanView(_window.Cell)) CloseWindow();
    }

    private static void CloseWindow()
    {
        if (_window != null && Find.WindowStack?.IsOpen(_window) == true) _window.Close(doCloseSound: false);
        _window = null;
    }

    public static void Clear()
    {
        CloseWindow();
        ReplicaFallenColonists.Clear();
        Packed.Clear();
        Visuals.Clear();
        _map = null;
        _seen = 0;
        Rows.Clear();
        LooseCargo.Clear();
    }

    private static string Label(Kind kind) => kind switch
    {
        Kind.Packed => RimText.Get("已打包"), Kind.Unfinished => RimText.Get("未完成"), Kind.Corpse => RimText.Get("尸体"), _ => RimText.Get("容器")
    };

    private static bool CanView(IntVec3 cell) =>
        _map != null && ReplicaClientManager.CurrentReplica(_map) && _map == Find.CurrentMap &&
        LooseCargo.ContainsKey(cell) && !cell.Fogged(_map) && !Occupied(_map, cell, false);

    // Commands always refer to the outer ground item, never its inner pawn,
    // packed building or an item contained in a storage building.
    internal static bool CanForbidLoose(Map map, int id)
    {
        if (map != _map || !Rows.TryGetValue(id, out var row) || row.Type == Kind.Container ||
            ReplicaFallenColonists.HasNativeCorpse(id) || Packed.ContainsKey(id) ||
            new IntVec3(row.X, 0, row.Z).Fogged(map)) return false;
        var def = DefDatabase<ThingDef>.GetNamedSilentFail(row.DefName);
        return def is { category: ThingCategory.Item, EverHaulable: true } && def.HasComp(typeof(CompForbiddable));
    }

    internal static void QueueCellForbid(Map map, IntVec3 cell, bool forbidden)
    {
        if (_map != map || !LooseCargo.TryGetValue(cell, out var contents)) return;
        foreach (var row in contents)
            if (row.Forbidden != forbidden && CanForbidLoose(map, row.Id))
                ReplicaItemSync.QueueForbid(map, ReplicaClientManager.ActiveSettlementKey, row.Id, forbidden);
    }

    internal static void QueueAllowAll(Map map, bool includeRotten)
    {
        if (_map != map) return;
        foreach (var row in Rows.Values)
        {
            if (!row.Forbidden || !CanForbidLoose(map, row.Id)) continue;
            if (!includeRotten && row.Type == Kind.Corpse && row.Corpse?.RotStage != (byte)RotStage.Fresh) continue;
            ReplicaItemSync.QueueForbid(map, ReplicaClientManager.ActiveSettlementKey, row.Id, false);
        }
    }

    private static bool Occupied(Map map, IntVec3 cell, bool includePawns)
    {
        // A passing pawn should take the map click but not dismiss a window already open.
        foreach (var thing in map.thingGrid.ThingsListAtFast(cell))
            if (thing.def.category is ThingCategory.Item or ThingCategory.Building ||
                (includePawns && thing is Pawn)) return true;
        return false;
    }

    // Keep the original pane, health bar, tabs and layout. Some mod reports need
    // host-only state; never query an unspawned replica building for that report.
    [HarmonyPatch(typeof(InspectPaneFiller), nameof(InspectPaneFiller.DrawInspectStringFor))]
    private static class InspectNativeCargo
    {
        private static bool Prefix(ISelectable __0, Rect __1)
        {
            if (__0 is not (Corpse or MinifiedThing) || __0 is not Thing item || _map == null ||
                item.Map != _map || _map != Find.CurrentMap || !ReplicaClientManager.CurrentReplica(_map) ||
                item.Position.Fogged(_map) || !ReplicaClientManager.TryGetRemoteId(item, out int id) ||
                !Rows.TryGetValue(id, out var row) || row.Native == null || row.DefName != item.def.defName ||
                row.X != item.Position.x || row.Z != item.Position.z ||
                !ReplicaClientManager.TryResolveRemoteThing(id, out var current) || item != current) return true;
            InspectPaneFiller.DrawInspectString(row.Detail, __1);
            return false;
        }
    }

    // This also works for modded holders with custom GetInspectString.
    [HarmonyPatch(typeof(InspectPaneFiller), nameof(InspectPaneFiller.DrawInspectString))]
    private static class InspectCargo
    {
        private static void Prefix(ref string __0)
        {
            if (Rows.Count == 0 || _map == null || !ReplicaClientManager.CurrentReplica(_map) ||
                _map != Find.CurrentMap || Find.Selector?.SingleSelectedThing is not { } selected ||
                selected.def.category is not (ThingCategory.Building or ThingCategory.Item) ||
                selected.Map != _map || selected.Position.Fogged(_map) ||
                !ReplicaClientManager.TryGetRemoteId(selected, out var id) ||
                !ReplicaClientManager.TryResolveRemoteThing(id, out var current) || !ReferenceEquals(current, selected))
                return;

            StringBuilder? extra = null;
            // Never use a shared cell or defName alone to infer container ownership.
            if (selected is Building && Rows.TryGetValue(id, out var row) && row.Type == Kind.Container &&
                row.DefName == selected.def.defName && row.X == selected.Position.x && row.Z == selected.Position.z &&
                row.Detail.Length > 0 && __0?.Contains(RimText.Get("内含  ") + row.Detail, StringComparison.Ordinal) != true)
                extra = new StringBuilder(RimText.Get("内含  ")).Append(row.Detail);

            if (LooseCargo.Count != 0)
            {
                foreach (var cell in selected.OccupiedRect())
                {
                    if (!LooseCargo.TryGetValue(cell, out var group) || cell.Fogged(_map)) continue;
                    foreach (var item in group)
                    {
                        if (extra != null) extra.Append('\n');
                        else extra = new StringBuilder();
                        extra.Append(RimText.Get("同格  ")).Append(Label(item.Type)).Append("  ").Append(item.Label);
                        if (item.Forbidden) extra.Append(RimText.Get("  [禁止]"));
                        if (item.Detail.Length != 0) extra.Append("  ").Append(item.Detail);
                        if (extra.Length >= 4096) break;
                    }
                    if (extra?.Length >= 4096) break;
                }
            }
            if (extra != null) __0 = string.IsNullOrEmpty(__0) ? extra.ToString() : __0.TrimEnd() + "\n" + extra;
        }
    }

    private static bool Query(IntVec3 cell)
    {
        if (!CanView(cell) || !RimSphereRuntime.IsConnected) return false;
        var pawns = Find.Selector.SelectedPawns;
        if (pawns.Count == 0) return false;
        // The host reconstructs and revalidates its native menu. Nothing is executed by this overlay.
        RemoteControlClient.SendFloatMenuQuery(pawns, cell.ToVector3Shifted());
        return true;
    }

    [HarmonyPatch(typeof(MapInterface), nameof(MapInterface.MapInterfaceOnGUI_BeforeMainTabs))]
    private static class DrawCargo
    {
        private static void Postfix()
        {
            if (LooseCargo.Count == 0 || _map == null || !ReplicaClientManager.CurrentReplica(_map) ||
                _map != Find.CurrentMap || !WorldRendererUtility.DrawingMap ||
                Find.ScreenshotModeHandler.Active || Find.CameraDriver == null) return;
            var ev = Event.current;
            if (ev.type != EventType.Repaint) return;
            var view = Find.CameraDriver.CurrentViewRect;
            float scale = Verse.UI.CurUICellSize();
            if (scale < 10f) return;
            var oldColor = GUI.color;
            var oldFont = Text.Font;
            var oldAnchor = Text.Anchor;
            try
            {
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleCenter;
                foreach (var (cell, group) in LooseCargo)
                {
                    if (!view.Contains(cell) || cell.Fogged(_map) || Occupied(_map, cell, true)) continue;
                    var row = group[0];
                    var icon = CargoRect(cell);
                    float size = icon.width;
                    bool hover = Mouse.IsOver(icon) && !Find.WindowStack.MouseObscuredNow;
                    GUI.color = Color.white;
                    if (row.Forbidden)
                        GUI.DrawTexture(new Rect(icon.xMax - size * .45f, icon.y, size * .45f, size * .45f), TexCommand.ForbidOff);
                    if (group.Count > 1 && size >= 26f)
                        Widgets.Label(new Rect(icon.xMax - 24f, icon.yMax - 16f, 24f, 16f), $"×{group.Count}");
                    if (hover)
                        TooltipHandler.TipRegion(icon, string.Format(RimText.Get("{0}  {1}\n左键查看，选中小人后右键操作"), Label(row.Type), row.Label));
                }
            }
            finally { GUI.color = oldColor; Text.Font = oldFont; Text.Anchor = oldAnchor; }
        }
    }

    internal static Rect CargoRect(IntVec3 cell)
    {
        var pos = GenMapUI.LabelDrawPosFor(cell);
        float size = Verse.UI.CurUICellSize();
        return new Rect(pos.x - size / 2f, pos.y - size / 2f, size, size);
    }

    private sealed class CargoWindow : Window
    {
        public readonly IntVec3 Cell;
        public readonly int SelectedId;
        private Vector2 _scroll;
        public override Vector2 InitialSize => new(390f, 328f);

        public CargoWindow(IntVec3 cell, int selectedId)
        {
            Cell = cell;
            SelectedId = selectedId;
            doCloseX = true;
            draggable = true;
            closeOnClickedOutside = true;
            forcePause = false;
            absorbInputAroundWindow = false;
        }

        protected override void SetInitialSizeAndPosition()
        {
            base.SetInitialSizeAndPosition();
            windowRect.x = 12f;
            windowRect.y = Mathf.Max(0f, Verse.UI.screenHeight - windowRect.height - 56f);
        }

        public override void DoWindowContents(Rect rect)
        {
            if (_map is not { } map || !CanView(Cell) || !LooseCargo.TryGetValue(Cell, out var contents)) return;
            Widgets.Label(new Rect(0, 0, rect.width - 36, 26), string.Format(RimText.Get("物品  ({0}, {1})"), Cell.x, Cell.z));
            var area = new Rect(0, 30f, rect.width, rect.height - 67f);
            float width = area.width - 19f;
            string key = ReplicaClientManager.ActiveSettlementKey;
            bool canEdit = ReplicaItemSync.CanEdit(map, key);
            float top = 0;
            var lines = new List<(Row Row, string Text, Rect Bounds, bool Edit)>(contents.Count);
            foreach (var row in contents)
            {
                bool edit = canEdit && CanForbidLoose(map, row.Id);
                float labelWidth = edit ? width - 76f : width;
                string text = $"【{Label(row.Type)}】 {row.Label}" + (row.Forbidden ? RimText.Get("  [禁止]") : "") +
                    (row.MaxHitPoints > 0 ? string.Format(RimText.Get("\n耐久  {0}/{1}"), row.HitPoints, row.MaxHitPoints) : "") +
                    (row.Detail.Length > 0 ? "\n" + row.Detail : "");
                float height = Math.Max(30f, Text.CalcHeight(text, labelWidth) + 6f);
                lines.Add((row, text, new Rect(0, top, labelWidth, height), edit));
                top += height + 8f;
            }
            var view = new Rect(0, 0, width, Math.Max(area.height, top));
            Widgets.BeginScrollView(area, ref _scroll, view);
            foreach (var line in lines)
            {
                Widgets.Label(line.Bounds, line.Text);
                if (line.Edit && Widgets.ButtonText(new Rect(width - 70f, line.Bounds.y, 70f, 30f),
                    line.Row.Forbidden ? RimText.Get("允许") : RimText.Get("禁止")))
                    ReplicaItemSync.QueueForbid(map, key, line.Row.Id, !line.Row.Forbidden);
            }
            Widgets.EndScrollView();
            var bottom = new Rect(0, rect.yMax - 31f, rect.width, 30f);
            if (Find.Selector.SelectedPawns.Count == 0) Widgets.Label(bottom, RimText.Get("选中小人后，右键物品可查看可用操作。"));
            if (Widgets.ButtonText(bottom, RimText.Get("查看选中小人的可用操作")) && Query(Cell)) Close();
        }
    }

    // CorpseTab.PawnColumnWorker_Permission writes CompForbiddable.Forbidden directly,
    // bypassing Designator_Forbid and gizmo hooks. Forward clicks to the Host on replicas.
    [HarmonyPatch]
    private static class CorpseTabPermissionHook
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("CorpseTab.PawnColumnWorker_Permission")
                ?.GetMethod("SetValue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, [typeof(Pawn), typeof(bool), typeof(PawnTable)], null);

        private static bool Prepare() => TargetMethod() != null;

        private static bool Prefix(Pawn __0, bool __1)
        {
            var corpse = __0?.Corpse;
            if (corpse?.Map is not { } map || !ReplicaClientManager.IsReplicaMap(map)) return true;
            ReplicaItemSync.QueueForbid(map, ReplicaClientManager.ActiveSettlementKey, corpse, !__1);
            return false;
        }
    }
}
