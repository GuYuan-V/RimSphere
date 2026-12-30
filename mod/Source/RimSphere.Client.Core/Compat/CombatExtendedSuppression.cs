using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;
using Entry = RimSphere.Protocol.ReplicaSuppression.Entry;
using State = RimSphere.Protocol.ReplicaSuppression.State;

namespace RimSphere.Client.Compat;

// CompSuppressable.AddSuppression and CompTickInterval change jobs, mental
// states and reservations. Only the host runs them. Read the resulting state
// and draw it on the guest without creating ticking motes or replaying hits.
internal static class CombatExtendedSuppression
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class Adapter(Type type)
    {
        internal readonly FieldInfo? Amount = type.GetField("currentSuppression", Members);
        internal readonly FieldInfo? Active = type.GetField("isSuppressed", Members);
        internal readonly FieldInfo? Crouching = type.GetField("isCrouchWalking", Members);
        internal readonly FieldInfo? Ticks = type.GetField("ticksHunkered", Members);
        internal readonly PropertyInfo? Threshold = type.GetProperty("SuppressionThreshold", Members);
        internal readonly PropertyInfo? Hunkering = type.GetProperty("IsHunkering", Members);
        internal readonly PropertyInfo? CrouchWalk = type.GetProperty("IsCrouchWalking", Members);

        internal ThingComp? Find(Pawn pawn)
        {
            foreach (var comp in pawn.AllComps)
                if (type.IsInstanceOfType(comp) && comp.parent == pawn) return comp;
            return null;
        }
    }

    private static readonly Lazy<Adapter?> Api = new(() =>
    {
        try
        {
            var type = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "CombatExtended")?
                .GetType("CombatExtended.CompSuppressable", false);
            if (type == null || !typeof(ThingComp).IsAssignableFrom(type)) return null;
            var adapter = new Adapter(type);
            return adapter.Amount?.FieldType == typeof(float) && adapter.Active?.FieldType == typeof(bool) ? adapter : null;
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] CE 压制接口不可用：{ex.Message}", 509894); return null; }
    });

    private sealed class Stream
    {
        internal float Next;
        internal ReplicaSuppression? Last;
    }

    private static long _revision;
    private static readonly ConditionalWeakTable<Map, Stream> Streams = new();
    private static readonly Dictionary<int, Entry> Display = new();
    private static Map? _map;
    private static long _received;

    // A joining viewer's snapshot must not consume an edge for other viewers.
    internal static ReplicaSuppression? Capture(Map map, bool initial)
    {
        if (Api.Value is not { } api || map.Disposed || ReplicaClientManager.IsReplicaMap(map)) return null;
        var snapshot = Sample(map, api);
        if (!initial)
        {
            var stream = Streams.GetOrCreateValue(map);
            stream.Next = Time.realtimeSinceStartup + 0.2f;
            stream.Last = snapshot;
        }
        return snapshot;
    }

    internal static ReplicaSuppression? CaptureChanged(Map map, float now)
    {
        if (Api.Value is not { } api || map.Disposed || ReplicaClientManager.IsReplicaMap(map)) return null;
        var stream = Streams.GetOrCreateValue(map);
        if (now < stream.Next) return null;
        stream.Next = now + 0.2f;
        var snapshot = Sample(map, api);
        if (stream.Last != null && snapshot.Rows.SequenceEqual(stream.Last.Rows)) return null;
        stream.Last = snapshot;
        return snapshot;
    }

    private static ReplicaSuppression Sample(Map map, Adapter api)
    {
        var result = new ReplicaSuppression { Revision = Interlocked.Increment(ref _revision) };
        // A raid's pawns belong here too. Never include their inventories,
        // suppressor locations or hidden targets in this display stream.
        foreach (var p in map.mapPawns.AllPawnsSpawned)
        {
            try
            {
                if (!p.Spawned || p.Map != map || p.thingIDNumber <= 0 || p.Dead || p.Downed ||
                    api.Find(p) is not { } comp || api.Amount!.GetValue(comp) is not float amount ||
                    !float.IsFinite(amount) || amount < 0f) continue;
                bool active = api.Active!.GetValue(comp) is true;
                if ((!active && amount <= 0f) || !p.Position.InBounds(map) ||
                    map.fogGrid.IsFogged(p.Position) || p.IsHiddenFromPlayer()) continue;
                var flags = State.Building;
                if (active)
                {
                    flags |= State.Suppressed;
                    // CE's getter can clear a job if queried while !isSuppressed.
                    if (api.Hunkering?.GetValue(comp) is true) flags |= State.Hunkering;
                    if (api.CrouchWalk?.GetValue(comp) is true) flags |= State.Crouching;
                    if (p.CurJobDef?.defName == "RunForCover") flags |= State.SeekingCover;
                }
                float threshold = api.Threshold?.GetValue(comp) is float t && float.IsFinite(t) ? t : 0;
                result.Rows.Add(new(p.thingIDNumber,
                    (ushort)Math.Clamp(MathF.Round(amount * 10), amount > 0 ? 1 : 0, 10500),
                    (ushort)Math.Clamp(MathF.Round(threshold * 10), 0, ushort.MaxValue), flags));
                if (result.Rows.Count == ReplicaSuppression.MaxRows) break;
            }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] CE 压制读取失败：{ex.Message}", 509895); }
        }
        return result;
    }

    private static bool IsMirror(Map map) => ReplicaClientManager.ShouldIsolatePureCoopReplica &&
        !map.Disposed && map == ReplicaClientManager.ActiveMap && ReplicaClientManager.IsReplicaMap(map);

    internal static void Apply(Map map, ReplicaSuppression? data)
    {
        if (data == null || Api.Value == null || !IsMirror(map)) return;
        if (map != _map) { Clear(); _map = map; }
        if (data.Revision <= _received) return;
        _received = data.Revision;
        var old = Display.Keys.ToArray();
        Display.Clear();
        foreach (var row in data.Rows)
            if (row.Valid) Display[row.PawnId] = row;
        foreach (int id in old)
            if (!Display.ContainsKey(id)) Bind(map, id, default);
        foreach (var (id, row) in Display) Bind(map, id, row);
    }

    internal static void OnBuilt(Map map)
    {
        if (map != _map || !IsMirror(map)) return;
        // Scribe may have captured suppression just before the host recovered.
        // Clear that stale state even if the new frame arrived before its pawn.
        foreach (var pawn in map.mapPawns.AllPawnsSpawned)
            if (ReplicaClientManager.TryGetPuppetState(pawn, out var state) &&
                !Display.ContainsKey(state.RemoteThingId))
                Bind(map, state.RemoteThingId, default);
        foreach (var (id, row) in Display) Bind(map, id, row);
    }

    private static void Bind(Map map, int id, Entry row)
    {
        if (!ReplicaClientManager.TryResolveRemoteThing(id, out var thing) || thing is not Pawn p ||
            !p.Spawned || p.Map != map || !ReplicaClientManager.TryGetPuppetState(p, out var state) ||
            state.RemoteThingId != id || Api.Value is not { } api) return;
        try
        {
            if (api.Find(p) is not { } comp) return;
            api.Amount!.SetValue(comp, row.Amount10 / 10f);
            api.Active!.SetValue(comp, row.Suppressed);
            if (api.Crouching?.FieldType == typeof(bool))
                api.Crouching.SetValue(comp, (row.Flags & State.Crouching) != 0);
            // A nonzero hold marker retains CE's hunkered display even after
            // the numeric amount has fallen to zero. The host owns its duration.
            if (api.Ticks?.FieldType == typeof(int))
                api.Ticks.SetValue(comp, (row.Flags & State.Hunkering) != 0 ? 1 : 0);
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] CE 压制显示刷新失败：{ex.Message}", 509896); }
    }

    internal static void Clear()
    {
        if (_map != null && IsMirror(_map))
            foreach (int id in Display.Keys) Bind(_map, id, default);
        Display.Clear();
        _map = null;
        _received = 0;
    }

    [HarmonyPatch(typeof(PawnUIOverlay), nameof(PawnUIOverlay.DrawPawnGUIOverlay))]
    private static class Marker
    {
        private static bool Prepare() => Api.Value != null;

        private static void Postfix(Pawn ___pawn)
        {
            if (Display.Count == 0 || _map == null || !___pawn.Spawned || ___pawn.Map != _map ||
                !ReplicaClientManager.TryGetPuppetState(___pawn, out var puppet) ||
                !Display.TryGetValue(puppet.RemoteThingId, out var row) || (puppet.Flags & 6) != 0 ||
                !IsMirror(_map) || _map != Find.CurrentMap || Find.ScreenshotModeHandler.Active ||
                Find.CameraDriver.CurrentZoom > CameraZoomRange.Middle || ___pawn.Position.Fogged(_map) ||
                ___pawn.IsHiddenFromPlayer()) return;

            string label = (row.Flags & State.Hunkering) != 0 ? RimText.Get("趴伏") :
                (row.Flags & State.SeekingCover) != 0 ? RimText.Get("找掩体") :
                (row.Flags & State.Crouching) != 0 ? RimText.Get("蹲行") : row.Suppressed ? RimText.Get("被压制") : RimText.Get("承压");
            var pos = GenMapUI.LabelDrawPosFor(___pawn, 0.68f);
            pos.y -= 15f;
            var color = GUI.color;
            var font = Text.Font;
            var anchor = Text.Anchor;
            try
            {
                GenMapUI.DrawThingLabel(pos, label, row.Suppressed ?
                    new Color(1, 0.58f, 0.34f) : new Color(1, 0.86f, 0.48f));
                var rect = new Rect(pos.x - 22f, pos.y, 44f, 17f);
                if (Mouse.IsOver(rect))
                    TooltipHandler.TipRegion(rect, string.Format(RimText.Get("火力压制  {0}\n压制阈值  {1}"), (row.Amount10 / 10f).ToString("0.#"), (row.Threshold10 / 10f).ToString("0.#")));
            }
            finally { GUI.color = color; Text.Font = font; Text.Anchor = anchor; }
        }
    }
}
