using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>Peer selections are ephemeral. Never change the viewer's selection or its white material.</summary>
internal static class CoopSelections
{
    private sealed record Peer(string Name, Color Color, CoopSelectionPacket Packet, double Expires)
    {
        private Material? _bracket;
        public Material Bracket => _bracket ??= MaterialPool.MatFrom(
            "UI/Overlays/SelectionBracket", ShaderDatabase.MetaOverlay, Color);
    }
    private readonly record struct Label(Peer Peer, object Target, int Row);
    private readonly record struct Anchor(Vector3 Bottom, int Count);
    private static readonly Dictionary<string, Peer> Peers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, int> Hues = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> Expired = new();
    private static readonly List<SelectionTarget> CurrentTargets = new();
    private static readonly List<SelectionTarget> LastTargets = new();
    private static readonly List<Label> Labels = new();
    private static readonly Dictionary<object, Anchor> Anchors = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<object> Seen = new(ReferenceEqualityComparer.Instance);
    private static readonly Vector3[] Corners = new Vector3[4];
    private static readonly List<IntVec3> FieldCells = new();
    private static Material? _localBracket;
    private static int _labelFrame = -1;
    private static Map? _map;
    private static string _key = string.Empty;
    private static double _nextCheck, _refresh;

    public static void Clear()
    {
        Peers.Clear();
        Hues.Clear();
        Labels.Clear();
        Anchors.Clear();
        Seen.Clear();
        _labelFrame = -1;
        CurrentTargets.Clear();
        LastTargets.Clear();
        _map = null;
        _key = string.Empty;
        _nextCheck = _refresh = 0;
    }

    private static string KeyFor(Map map) => ReplicaClientManager.IsReplicaMap(map)
        ? map == ReplicaClientManager.ActiveMap ? ReplicaClientManager.ActiveSettlementKey : string.Empty
        : ReplicaHostSampler.FriendlyStreamKey(map) ?? string.Empty;

    // Publish changes to the local selection.
    public static void Tick()
    {
        double now = Time.realtimeSinceStartupAsDouble;
        if (now < _nextCheck) return;
        _nextCheck = now + 0.075;
        var map = Current.ProgramState == ProgramState.Playing && Current.Game != null ? Find.CurrentMap : null;
        string key = map is { Disposed: false } ? KeyFor(map) : string.Empty;
        if (map != _map || !StringComparer.OrdinalIgnoreCase.Equals(key, _key))
        {
            if (LastTargets.Count != 0) Send(_key, null);
            Clear();
            _map = map;
            _key = key;
        }
        if (map == null || string.IsNullOrEmpty(key)) return;
        if (Peers.Count != 0)
        {
            Expired.Clear();
            foreach (var (id, peer) in Peers)
                if (peer.Expires <= now) Expired.Add(id);
            foreach (var id in Expired) Peers.Remove(id);
        }

        CurrentTargets.Clear();
        if (!WorldRendererUtility.WorldRendered || WorldRendererUtility.WorldBackgroundNow)
        {
            foreach (object selected in Find.Selector.SelectedObjectsListForReading)
            {
                var kind = SelectionKind.Thing;
                int id = 0;
                IntVec3 cell;
                switch (selected)
                {
                    case Thing thing when thing.Spawned && thing.Map == map:
                        if (ReplicaClientManager.IsReplicaMap(map))
                        {
                            if (!ReplicaClientManager.TryGetRemoteId(thing, out id)) continue;
                        }
                        else id = thing.thingIDNumber;
                        if (id <= 0) continue;
                        cell = thing.Position;
                        break;
                    case Zone zone when zone.Map == map && zone.CellCount > 0:
                        kind = SelectionKind.Zone;
                        cell = zone.cells[0];
                        break;
                    case Plan plan when plan.Map == map && plan.CellCount > 0:
                        kind = SelectionKind.Plan;
                        using (var iterator = plan.GetEnumerator())
                        {
                            if (!iterator.MoveNext()) continue;
                            cell = iterator.Current;
                        }
                        break;
                    default: continue;
                }
                if (!cell.InBounds(map)) continue;
                CurrentTargets.Add(new(kind, id, (ushort)cell.x, (ushort)cell.z));
                if (CurrentTargets.Count == CoopSelectionPacket.MaxTargets) break;
            }
            if (CurrentTargets.Count < CoopSelectionPacket.MaxTargets &&
                ReplicaCargoSync.SelectedLoose(map) is { } cargo)
                CurrentTargets.Add(new(SelectionKind.Thing, cargo.Id, cargo.X, cargo.Z));
        }

        if (SameSelection() && (CurrentTargets.Count == 0 || now < _refresh)) return;
        if (!Send(key, CurrentTargets)) return;
        _refresh = now + 1.5;
        LastTargets.Clear();
        LastTargets.AddRange(CurrentTargets);
    }

    // A moving pawn needs no extra traffic. The receiver already has its own interpolated position.
    private static bool SameSelection()
    {
        if (CurrentTargets.Count != LastTargets.Count) return false;
        for (int i = 0; i < CurrentTargets.Count; i++)
        {
            var target = CurrentTargets[i];
            if (target.Kind == SelectionKind.Thing)
            {
                if (target.ThingId != LastTargets[i].ThingId) return false;
            }
            else if (target != LastTargets[i]) return false;
        }
        return true;
    }

    private static bool Send(string key, List<SelectionTarget>? targets)
    {
        if (string.IsNullOrEmpty(key)) return false;
        var packet = new CoopSelectionPacket { SettlementKey = key };
        if (targets != null) packet.Targets.AddRange(targets);
        return RimSphereRuntime.Transport.Send(packet);
    }

    public static void Receive(CoopSelectionPacket packet)
    {
        ReplicaHostSampler.OnSelection(packet);
        if (string.IsNullOrEmpty(packet.SenderId) ||
            StringComparer.OrdinalIgnoreCase.Equals(packet.SenderId, RimSphereRuntime.LocalPlayerId) ||
            !StringComparer.OrdinalIgnoreCase.Equals(packet.SettlementKey, _key) || _map == null) return;
        if (packet.Targets.Count == 0)
        {
            Peers.Remove(packet.SenderId);
            return;
        }
        string name = UI.ChatInbox.PlainText(packet.SenderName, 28);
        if (string.IsNullOrWhiteSpace(name)) name = RimText.Get("玩家");
        Color tint = Color.HSVToRGB(HueFor(packet.SenderId) / 360f, 0.67f, 1f);
        Peers[packet.SenderId] = new(name, tint, packet, Time.realtimeSinceStartupAsDouble + 4.5);
    }

    // Keep colors stable across deselection and heartbeats. If two IDs hash to nearly
    // the same hue, reserve a different part of the color wheel for the second player.
    internal static int HueFor(string id)
    {
        if (Hues.TryGetValue(id, out int value)) return value;
        int start = Math.Abs(GenText.StableStringHash(id) % 360);
        int best = start, separation = -1;
        for (int i = 0; i < 360 && separation < 48; i++)
        {
            int candidate = (start + i * 137) % 360;
            int nearest = 180;
            foreach (int other in Hues.Values)
            {
                int gap = Math.Abs(candidate - other);
                nearest = Math.Min(nearest, Math.Min(gap, 360 - gap));
            }
            if (nearest <= separation) continue;
            best = candidate;
            separation = nearest;
        }
        return Hues[id] = best;
    }

    public static void UpdatePlayers(List<PlayerInfoDto> players)
    {
        if (Hues.Count == 0) return;
        foreach (string id in Hues.Keys.ToArray())
            if (!players.Any(p => StringComparer.OrdinalIgnoreCase.Equals(p.PlayerId, id) && p.Online))
            {
                Peers.Remove(id);
                Hues.Remove(id);
            }
    }

    private static object? Resolve(Map map, SelectionTarget target, IntVec3 cell)
    {
        if (ReplicaClientManager.IsReplicaMap(map))
        {
            if (ReplicaClientManager.TryResolveRemoteThing(target.ThingId, out var local) &&
                local.Spawned && local.Map == map) return local;
            return ReplicaCargoSync.ResolveLoose(map, target.ThingId);
        }
        foreach (Thing t in map.thingGrid.ThingsListAt(cell))
            if (t.thingIDNumber == target.ThingId) return t;
        // Only a mobile target can have moved away from its last reported cell.
        var pawns = map.mapPawns.AllPawnsSpawned;
        for (int i = 0; i < pawns.Count; i++)
            if (pawns[i].thingIDNumber == target.ThingId) return pawns[i];
        return null;
    }

    // World meshes must be submitted during MapInterfaceUpdate, alongside vanilla
    // SelectionDrawer.DrawSelectionOverlays. IMGUI repaint is only for the names.
    public static void DrawBrackets()
    {
        if (!RimSphereMod.Settings.ShowPlayerSelections) return;
        Labels.Clear();
        Anchors.Clear();
        _labelFrame = -1;
        if (_map is not { Disposed: false } map || map != Find.CurrentMap ||
            !WorldRendererUtility.DrawingMap || Find.ScreenshotModeHandler.Active || Find.CameraDriver == null) return;

        var localCargo = ReplicaCargoSync.SelectedLoose(map);
        if (Peers.Count == 0 && localCargo == null) return;
        var camera = Find.CameraDriver;
        var visible = camera.CurrentViewRect.ExpandedBy(1);
        if (localCargo != null)
        {
            var cell = new IntVec3(localCargo.X, 0, localCargo.Z);
            if (visible.Contains(cell))
                DrawCorners(null, localCargo, cell.ToVector3Shifted(), Vector2.one, 1f, 1f, 0f);
        }
        float maxZoom = camera.config.sizeRange.max;
        float zoom = Mathf.InverseLerp(maxZoom * 0.85f, maxZoom, camera.ZoomRootSize);
        float gap = Mathf.Clamp(3.5f / Mathf.Max(1f, camera.CellSizePixels), 0.115f, 0.24f);
        foreach (var peer in Peers.Values)
        {
            Seen.Clear();
            foreach (var target in peer.Packet.Targets)
            {
                var cell = new IntVec3(target.X, 0, target.Z);
                if (!cell.InBounds(map)) continue;
                object? selected = target.Kind switch
                {
                    SelectionKind.Thing => Resolve(map, target, cell),
                    SelectionKind.Zone => map.zoneManager.ZoneAt(cell),
                    SelectionKind.Plan => map.planManager.PlanAt(cell),
                    _ => null
                };
                if (selected == null || !Seen.Add(selected)) continue;
                if (selected is Thing t)
                {
                    if (!t.Spawned || t.Map != map) continue;
                    cell = t.Position;
                    if (!cell.InBounds(map) || (!visible.Contains(cell) && !visible.Overlaps(t.OccupiedRect()))) continue;
                }
                else if (selected is ReplicaCargo.Row row)
                {
                    cell = new IntVec3(row.X, 0, row.Z);
                    if (!visible.Contains(cell)) continue;
                }
                if (cell.Fogged(map)) continue;
                var anchor = Anchors.GetValueOrDefault(selected);
                bool local = selected is ReplicaCargo.Row ? ReferenceEquals(selected, localCargo) : Find.Selector.IsSelected(selected);
                int ring = anchor.Count + (local ? 1 : 0);
                Vector3 bottom;
                if (selected is Thing thing)
                {
                    // DrawPosHeld includes the replica's interpolated pawn position. A
                    // remote pawn's reported cell is only a lookup hint, never its pivot.
                    if (thing.DrawPosHeld is not Vector3 center) continue;
                    var size = thing.RotatedSize.ToVector2();
                    if (thing.CustomRectForSelector is { } custom)
                    {
                        center = custom.CenterVector3;
                        size = new Vector2(custom.Width, custom.Height);
                    }
                    float spread = thing.MultipleItemsPerCellDrawn() ? 0.8f : 1f;
                    float scale = 1f;
                    if (thing is Pawn)
                    {
                        if (thing.def.Size == IntVec2.One) spread *= 1f + zoom * 0.5f;
                        else scale = 1f + zoom * 0.5f;
                    }
                    bottom = DrawCorners(peer, selected, center, size, spread, scale, ring * gap);
                }
                else if (selected is ReplicaCargo.Row)
                    bottom = DrawCorners(peer, selected, cell.ToVector3Shifted(), Vector2.one, 1f, 1f, ring * gap);
                else
                {
                    // Use the native field outline for zones and plans. Additional
                    // viewers get outer corners instead of painting over a white edge.
                    FieldCells.Clear();
                    if (selected is Zone zone) FieldCells.AddRange(zone.cells);
                    else if (selected is Plan plan)
                        foreach (var c in plan) FieldCells.Add(c);
                    if (FieldCells.Count == 0) continue;
                    var bounds = CellRect.FromCellList(FieldCells);
                    if (!visible.Overlaps(bounds)) continue;
                    if (ring == 0)
                    {
                        GenDraw.DrawFieldEdges(FieldCells, peer.Color, renderQueue: selected is Plan ? 3600 : 2900);
                        bottom = bounds.CenterVector3;
                        bottom.z = bounds.minZ;
                    }
                    else
                        bottom = DrawCorners(peer, selected, bounds.CenterVector3,
                            new Vector2(bounds.Width, bounds.Height), 1f, 1f, ring * gap);
                }
                Labels.Add(new(peer, selected, anchor.Count));
                Anchors[selected] = new(bottom, anchor.Count + 1);
            }
        }
        Seen.Clear();
        _labelFrame = Time.frameCount;
    }

    private static Vector3 DrawCorners(Peer? peer, object selected, Vector3 center, Vector2 size,
        float spread, float scale, float padding)
    {
        var meshScale = new Vector3(spread, 1f, spread) * scale;
        var bottom = CalculateCorners(selected, center, size, spread, meshScale.z, padding, SelectionDrawer.SelectTimes);
        var material = peer?.Bracket ?? (_localBracket ??= MaterialPool.MatFrom(
            "UI/Overlays/SelectionBracket", ShaderDatabase.MetaOverlay));
        for (int i = 0; i < 4; i++)
        {
            var transform = Matrix4x4.TRS(Corners[i], Quaternion.AngleAxis(-90f * i, Vector3.up), meshScale);
            Graphics.DrawMesh(MeshPool.plane10, transform, material, 0, camera: null);
        }
        return bottom;
    }

    private static Vector3 CalculateCorners(object selected, Vector3 center, Vector2 size, float spread,
        float meshDepth, float padding, Dictionary<object, float> selectTimes)
    {
        // Vanilla DrawSelectionBracketFor alone would leave a remote-only object at
        // its deselected jump distance. Use the same world helper with a settled
        // fallback, retaining attachment offsets and any local selection animation.
        SelectionDrawerUtility.CalculateSelectionBracketPositionsWorld(Corners, selected, center, size,
            selectTimes, Vector2.one, deselectedJumpFactor: 0f);
        for (int i = 0; i < 4; i++)
        {
            Vector3 corner = (Corners[i] - center) * spread + center;
            corner.x += i is 0 or 3 ? -padding : padding;
            corner.z += i < 2 ? -padding : padding;
            Corners[i] = corner;
        }
        var bottom = (Corners[0] + Corners[1]) * 0.5f;
        bottom.z -= meshDepth * 0.5f;
        return bottom;
    }

    public static void Draw()
    {
        if (!RimSphereMod.Settings.ShowPlayerSelections) return;
        if (Labels.Count == 0 || _labelFrame != Time.frameCount || Event.current.type != EventType.Repaint ||
            _map is not { Disposed: false } map || map != Find.CurrentMap ||
            Find.ScreenshotModeHandler.Active || !WorldRendererUtility.DrawingMap || Find.Camera == null) return;
        var font = Text.Font;
        var anchor = Text.Anchor;
        var color = GUI.color;
        var wrap = Text.WordWrap;
        try
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            Text.WordWrap = false;
            float line = Mathf.Max(Text.LineHeight, 15f);
            foreach (var (peer, target, row) in Labels)
            {
                if (!Peers.ContainsKey(peer.Packet.SenderId)) continue;
                // All names on the same target start below its outermost ring.
                Vector2 pos = Find.Camera.WorldToScreenPoint(Anchors[target].Bottom) / Prefs.UIScale;
                float top = Verse.UI.screenHeight - pos.y + 2f;
                if (target is Pawn pawn && pawn.Spawned)
                    top = Mathf.Max(top, GenMapUI.LabelDrawPosFor(pawn, -0.4f).y + line);
                float width = Mathf.Clamp(peer.Name.GetWidthCached() + 6f, 20f, 190f);
                var rect = new Rect(Mathf.Round(pos.x - width * 0.5f),
                    Mathf.Round(top + row * line), width, line + 2f);
                // A one-pixel glyph shadow keeps the bare name legible over snow.
                GUI.color = new Color(0f, 0f, 0f, 0.75f);
                Widgets.Label(new Rect(rect.x + 1f, rect.y + 1f, rect.width, rect.height), peer.Name);
                GUI.color = peer.Color;
                Widgets.Label(rect, peer.Name);
            }
        }
        finally
        {
            Text.Font = font;
            Text.Anchor = anchor;
            Text.WordWrap = wrap;
            GUI.color = color;
        }
    }
}

[HarmonyPatch(typeof(MapInterface), nameof(MapInterface.MapInterfaceUpdate))]
internal static class Patch_CoopSelectionBrackets
{
    public static void Postfix() => CoopSelections.DrawBrackets();
}

[HarmonyPatch(typeof(MapInterface), nameof(MapInterface.MapInterfaceOnGUI_BeforeMainTabs))]
internal static class Patch_CoopSelectionLabels
{
    public static void Postfix() => CoopSelections.Draw();
}
