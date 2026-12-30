using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Generic runtime visual-override sync for spawned items and books.
/// Captures any mod's resolved Thing.Graphic / DrawColor / StyleDef / OverrideGraphicIndex / Book.Title
/// on the Host and applies a cached shared Graphic + Priority.Last postfixes on the Replica.
/// </summary>
internal static class ReplicaItemVisualSync
{
    private readonly record struct GraphicKey(
        byte Kind, string TexPath, float DrawX, float DrawY, uint Color1, uint Color2);

    private sealed class VisualBinding(Graphic? graphic, Texture2D? uiIcon, ReplicaItemVisualRow row)
    {
        public readonly Graphic? Graphic = graphic;
        public readonly Texture2D? UiIcon = uiIcon;
        public readonly ReplicaItemVisualRow Row = row;
    }

    private static readonly Dictionary<Map, Dictionary<int, ulong>> HostSent = new();
    private static readonly Dictionary<Map, float> NextHostScan = new();
    private static readonly Dictionary<int, ReplicaItemVisualRow> RowsByRemoteId = new();
    private static readonly Dictionary<Thing, VisualBinding> ByLocalThing = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<GraphicKey, Graphic?> GraphicCache = new();
    private static Map? _activeMap;

    private static uint PackColor(Color32 c) =>
        ((uint)c.r << 24) | ((uint)c.g << 16) | ((uint)c.b << 8) | c.a;

    private static Color UnpackColor(uint rgba) => new(
        ((rgba >> 24) & 0xFF) / 255f,
        ((rgba >> 16) & 0xFF) / 255f,
        ((rgba >> 8) & 0xFF) / 255f,
        (rgba & 0xFF) / 255f);

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    private static ulong HashRow(ReplicaItemVisualRow r)
    {
        ulong h = 14695981039346656037UL;
        void Mix(ulong v) { h = (h ^ v) * 1099511628211UL; }
        void MixStr(string s) { for (int i = 0; i < s.Length; i++) Mix(s[i]); Mix(0xFF); }
        Mix((ulong)r.ThingId);
        MixStr(r.TexPath);
        Mix(r.GraphicKind);
        Mix((ulong)BitConverter.SingleToInt32Bits(r.DrawSizeX));
        Mix((ulong)BitConverter.SingleToInt32Bits(r.DrawSizeY));
        Mix(r.ColorRgba);
        Mix(r.ColorTwoRgba);
        MixStr(r.StyleDef);
        Mix((ulong)r.GraphicIndex);
        MixStr(r.CustomTitle);
        return h;
    }

    internal static void ResetHostMap(Map map)
    {
        HostSent.Remove(map);
        NextHostScan.Remove(map);
    }

    // Sample the item layers visible to current viewers.
    internal static ReplicaItemVisuals? Capture(Map map, bool initial)
    {
        if (map.Disposed || ReplicaClientManager.IsReplicaMap(map)) return null;
        float now = Time.realtimeSinceStartup;
        if (!initial && NextHostScan.TryGetValue(map, out float nextAt) && now < nextAt)
            return null;
        NextHostScan[map] = now + 1.5f;

        if (!HostSent.TryGetValue(map, out var sent))
            HostSent[map] = sent = new Dictionary<int, ulong>();
        if (initial) sent.Clear();

        var items = map.listerThings?.ThingsInGroup(ThingRequestGroup.HaulableEver);
        if (items == null || items.Count == 0) return null;

        int limit = initial ? ReplicaItemVisuals.MaxSnapshotRows : ReplicaItemVisuals.MaxDeltaRows;
        List<ReplicaItemVisualRow>? rows = null;
        HashSet<int>? alive = initial ? null : new HashSet<int>();

        for (int i = 0; i < items.Count; i++)
        {
            var t = items[i];
            if (t == null || !t.Spawned || t.Map != map || t.thingIDNumber <= 0 || !ReplicaItemSync.Eligible(t))
                continue;
            if (alive != null) alive.Add(t.thingIDNumber);

            ReplicaItemVisualRow? row;
            try { row = CaptureOne(t); }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 读取物品外观失败：{ex.Message}", 508911);
                continue;
            }
            if (row == null) continue;

            ulong hash = HashRow(row);
            if (!initial && sent.TryGetValue(t.thingIDNumber, out ulong prev) && prev == hash)
                continue;
            if (rows != null && rows.Count >= limit) continue;

            sent[t.thingIDNumber] = hash;
            rows ??= new List<ReplicaItemVisualRow>();
            rows.Add(row);
        }

        if (alive != null && sent.Count > alive.Count + 64)
        {
            List<int>? stale = null;
            foreach (int id in sent.Keys)
                if (!alive.Contains(id)) (stale ??= []).Add(id);
            if (stale != null)
                for (int i = 0; i < stale.Count; i++) sent.Remove(stale[i]);
        }

        if (rows == null || rows.Count == 0) return null;
        var result = new ReplicaItemVisuals();
        result.Rows.AddRange(rows);
        return result;
    }

    // Capture display data for a single stack.
    private static ReplicaItemVisualRow? CaptureOne(Thing t)
    {
        Graphic? g = t.Graphic;
        if (g is Graphic_Random gr) g = gr.SubGraphicFor(t);

        string defaultPath = t.def.graphicData?.texPath ?? string.Empty;
        string livePath = g?.path ?? string.Empty;
        bool diffTex = livePath.Length > 0 && !string.Equals(livePath, defaultPath, StringComparison.Ordinal);

        byte kind = ReplicaItemVisuals.GraphicNone;
        float sx = 0f, sy = 0f;
        if (diffTex && g != null)
        {
            kind = g is Graphic_Multi ? ReplicaItemVisuals.GraphicMulti
                : g is Graphic_StackCount ? ReplicaItemVisuals.GraphicStackCount
                : ReplicaItemVisuals.GraphicSingle;
            sx = float.IsFinite(g.drawSize.x) && g.drawSize.x > 0f && g.drawSize.x <= 16f ? g.drawSize.x : 0f;
            sy = float.IsFinite(g.drawSize.y) && g.drawSize.y > 0f && g.drawSize.y <= 16f ? g.drawSize.y : 0f;
        }

        uint c1 = 0, c2 = 0;
        if (t.TryGetComp<CompColorable>() is { Active: true } cc)
            c1 = PackColor(cc.Color);
        if (diffTex && g != null)
        {
            if (c1 == 0)
            {
                Color32 gc = g.Color;
                if (gc.r != 255 || gc.g != 255 || gc.b != 255 || gc.a != 255)
                    c1 = PackColor(gc);
            }
            Color32 gc2 = g.ColorTwo;
            if (gc2.r != 255 || gc2.g != 255 || gc2.b != 255 || gc2.a != 255)
                c2 = PackColor(gc2);
        }

        string styleDef = t.StyleDef?.defName ?? string.Empty;
        int gIdx = t.OverrideGraphicIndex ?? -1;
        string title = string.Empty;
        if (t is Book book && !string.IsNullOrWhiteSpace(book.Title))
        {
            string defaultLabel = t.def.LabelCap.ToString();
            if (!string.Equals(book.Title, defaultLabel, StringComparison.Ordinal))
                title = Clip(book.Title, ReplicaItemVisuals.MaxTitleLength);
        }

        if (kind == ReplicaItemVisuals.GraphicNone && c1 == 0 && c2 == 0 && styleDef.Length == 0 && gIdx < 0 && title.Length == 0)
            return null;

        return new ReplicaItemVisualRow(
            t.thingIDNumber,
            diffTex ? Clip(livePath, 256) : string.Empty,
            kind, sx, sy, c1, c2,
            Clip(styleDef, 256),
            gIdx,
            title);
    }

    internal static void Apply(Map map, ReplicaItemVisuals? data)
    {
        if (data == null || data.Rows.Count == 0 || map.Disposed || !ReplicaClientManager.IsReplicaMap(map))
            return;
        if (_activeMap != map)
        {
            Clear();
            _activeMap = map;
        }
        for (int i = 0; i < data.Rows.Count; i++)
        {
            var row = data.Rows[i];
            RowsByRemoteId[row.ThingId] = row;
            if (ReplicaClientManager.TryResolveRemoteThing(row.ThingId, out var thing) && thing.Spawned && thing.Map == map)
                ApplyToThing(map, thing, row);
        }
    }

    internal static void OnThingSpawned(Map? map, int remoteId, Thing thing)
    {
        if (map == null || map != _activeMap || !ReplicaClientManager.IsReplicaMap(map)) return;
        if (RowsByRemoteId.TryGetValue(remoteId, out var row))
            ApplyToThing(map, thing, row);
    }

    internal static void OnBuilt(Map map)
    {
        if (map != _activeMap || RowsByRemoteId.Count == 0) return;
        foreach (var kv in RowsByRemoteId)
        {
            if (ReplicaClientManager.TryResolveRemoteThing(kv.Key, out var thing) && thing.Spawned && thing.Map == map)
                ApplyToThing(map, thing, kv.Value);
        }
    }

    internal static void Clear()
    {
        RowsByRemoteId.Clear();
        ByLocalThing.Clear();
        GraphicCache.Clear();
        _activeMap = null;
    }

    private static void ApplyToThing(Map map, Thing thing, ReplicaItemVisualRow row)
    {
        try
        {
            bool changed = false;
            if (row.StyleDef.Length > 0 && DefDatabase<ThingStyleDef>.GetNamedSilentFail(row.StyleDef) is { } style &&
                thing.StyleDef != style)
            {
                thing.StyleDef = style;
                changed = true;
            }
            if (row.GraphicIndex >= 0 && thing.overrideGraphicIndex != row.GraphicIndex)
            {
                thing.overrideGraphicIndex = row.GraphicIndex;
                changed = true;
            }
            if (row.ColorRgba != 0 && thing.TryGetComp<CompColorable>() is { } cc)
            {
                var want = UnpackColor(row.ColorRgba);
                if (!cc.Active || cc.Color != want)
                {
                    cc.SetColor(want);
                    changed = true;
                }
            }
            if (row.CustomTitle.Length > 0 && thing is Book book)
                ReplicaItemSync.SetDisplayBookTitle(book, row.CustomTitle);

            Graphic? graphic = null;
            Texture2D? uiIcon = null;
            if (row.GraphicKind != ReplicaItemVisuals.GraphicNone && row.TexPath.Length > 0)
            {
                graphic = GetOrCreateGraphic(thing, row);
                if (graphic != null && graphic != BaseContent.BadGraphic)
                    uiIcon = graphic.MatSingle?.mainTexture as Texture2D;
            }

            if (ByLocalThing.TryGetValue(thing, out var prev))
            {
                if (!ReferenceEquals(prev.Graphic, graphic)) changed = true;
                ByLocalThing[thing] = new VisualBinding(graphic, uiIcon, row);
            }
            else if (graphic != null || uiIcon != null)
            {
                ByLocalThing[thing] = new VisualBinding(graphic, uiIcon, row);
                changed = true;
            }

            if (changed && thing.Spawned && thing.Map == map)
                thing.DirtyMapMesh(map);
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 应用物品外观失败 ({thing.def?.defName})：{ex.Message}", 508912);
        }
    }

    private static Graphic? GetOrCreateGraphic(Thing thing, ReplicaItemVisualRow row)
    {
        var key = new GraphicKey(row.GraphicKind, row.TexPath, row.DrawSizeX, row.DrawSizeY, row.ColorRgba, row.ColorTwoRgba);
        if (GraphicCache.TryGetValue(key, out var cached)) return cached;

        Type gType = row.GraphicKind switch
        {
            ReplicaItemVisuals.GraphicMulti => typeof(Graphic_Multi),
            ReplicaItemVisuals.GraphicStackCount => typeof(Graphic_StackCount),
            _ => typeof(Graphic_Single)
        };
        Shader shader = thing.def.graphicData?.shaderType?.Shader ?? ShaderDatabase.Cutout;
        Vector2 drawSize = row.DrawSizeX > 0f && row.DrawSizeY > 0f
            ? new Vector2(row.DrawSizeX, row.DrawSizeY)
            : (thing.def.graphicData?.drawSize ?? Vector2.one);
        Color c1 = row.ColorRgba != 0 ? UnpackColor(row.ColorRgba) : Color.white;
        Color c2 = row.ColorTwoRgba != 0 ? UnpackColor(row.ColorTwoRgba) : Color.white;

        Graphic? result = null;
        try
        {
            result = GraphicDatabase.Get(gType, row.TexPath, shader, drawSize, c1, c2);
            if (result == BaseContent.BadGraphic) result = null;
        }
        catch
        {
            result = null;
        }
        GraphicCache[key] = result;
        return result;
    }

    internal static bool TryGetGraphic(Thing thing, out Graphic? graphic)
    {
        graphic = null;
        if (ByLocalThing.Count == 0 || !ByLocalThing.TryGetValue(thing, out var b) || b.Graphic == null)
            return false;
        var map = thing.MapHeld;
        if (map == null || !ReplicaClientManager.IsReplicaMap(map)) return false;
        graphic = b.Graphic;
        return true;
    }

    internal static bool TryGetUiIcon(Thing thing, out Texture2D? icon)
    {
        icon = null;
        if (ByLocalThing.Count == 0 || !ByLocalThing.TryGetValue(thing, out var b) || b.UiIcon == null)
            return false;
        var map = thing.MapHeld;
        if (map == null || !ReplicaClientManager.IsReplicaMap(map)) return false;
        icon = b.UiIcon;
        return true;
    }

    [HarmonyPatch(typeof(Thing), nameof(Thing.Graphic), MethodType.Getter)]
    private static class ThingGraphicPostfix
    {
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Thing __instance, ref Graphic __result)
        {
            if (TryGetGraphic(__instance, out var g) && g != null)
                __result = g;
        }
    }

    [HarmonyPatch(typeof(Thing), nameof(Thing.UIIconOverride), MethodType.Getter)]
    private static class ThingUiIconPostfix
    {
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Thing __instance, ref Texture __result)
        {
            if (TryGetUiIcon(__instance, out var icon) && icon != null)
                __result = icon;
        }
    }

    [HarmonyPatch]
    private static class BookOpenGraphicPostfix
    {
        private static System.Reflection.MethodBase? TargetMethod() =>
            AccessTools.PropertyGetter(typeof(Book), "OpenGraphic");

        private static bool Prepare() => TargetMethod() != null;

        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Book __instance, ref Graphic __result)
        {
            if (TryGetGraphic(__instance, out var g) && g != null)
                __result = g;
        }
    }

    [HarmonyPatch]
    private static class BookVerticalGraphicPostfix
    {
        private static System.Reflection.MethodBase? TargetMethod() =>
            AccessTools.PropertyGetter(typeof(Book), nameof(Book.VerticalGraphic));

        private static bool Prepare() => TargetMethod() != null;

        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Book __instance, ref Graphic __result)
        {
            if (TryGetGraphic(__instance, out var g) && g != null)
                __result = g;
        }
    }
}
