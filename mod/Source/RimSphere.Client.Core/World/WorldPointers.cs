using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.World;

[HarmonyPatch(typeof(WorldInterface), nameof(WorldInterface.WorldInterfaceOnGUI))]
internal static class WorldPointers
{
    private sealed record Cursor(string Name, Color Tint, PlanetTile Tile, long Until);
    private static readonly Dictionary<string, Cursor> Peers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<PlanetTile, int> Rows = new();
    private static PlanetTile _last = PlanetTile.Invalid;
    private static bool _supported, _subscribed;
    private static long _poll, _refresh;

    internal static void Clear()
    {
        _subscribed = _supported = false;
        _last = PlanetTile.Invalid;
        _poll = _refresh = 0;
        Peers.Clear();
    }

    internal static void Connect(bool supported)
    {
        Clear();
        _supported = supported;
    }

    internal static bool ChoosingSite => Find.WindowStack?.IsOpen<Page_SelectStartingSite>() == true;

    internal static bool Globe =>
        (Current.ProgramState == ProgramState.Playing || ChoosingSite) &&
        Current.Game?.World?.grid != null &&
        WorldRendererUtility.WorldSelected && !WorldRendererUtility.WorldBackgroundNow &&
        Find.WorldCamera?.gameObject.activeInHierarchy == true;

    // Publish the local pointer while the world map is active.
    internal static void Tick()
    {
        if (!_supported) return;
        bool enabled = RimSphereMod.Settings.ShareWorldPointers;
        long now = Environment.TickCount64;
        if (now < _poll) return;
        _poll = now + 105;
        if (!enabled) Peers.Clear();
        if (!_subscribed)
        {
            if (enabled) _subscribed = RimSphereRuntime.Transport.Send(new WorldPointerPacket());
            return;
        }
        var tile = enabled && Globe && Application.isFocused ? GenWorld.MouseTile(true) : PlanetTile.Invalid;
        if (tile == _last && (!tile.Valid || now < _refresh)) return;
        if (!RimSphereRuntime.Transport.Send(new WorldPointerPacket
            { TileId = tile.tileId, LayerId = tile.Valid ? tile.Layer.LayerID : 0 })) return;
        _last = tile;
        _refresh = now + 1000;
    }

    internal static void Receive(WorldPointerPacket packet)
    {
        if (!_supported || !RimSphereMod.Settings.ShareWorldPointers ||
            packet.SenderId == RimSphereRuntime.LocalPlayerId) return;
        var player = RimSphereRuntime.Players.FirstOrDefault(p => p.Online && p.PlayerId == packet.SenderId);
        if (player == null || !Globe || !SharedWorldSync.ValidTile(packet.TileId, packet.LayerId))
        {
            Peers.Remove(packet.SenderId);
            return;
        }
        var tint = Color.HSVToRGB(CoopSelections.HueFor(player.PlayerId) / 360f, 0.67f, 1f);
        Peers[player.PlayerId] = new(UI.ChatInbox.PlainText(player.DisplayName, 22), tint,
            new PlanetTile(packet.TileId, packet.LayerId), Environment.TickCount64 + 3400);
    }

    // Project remote pointers onto the world view.
    private static void Postfix()
    {
        if (Peers.Count == 0 || Event.current.type != EventType.Repaint || !Globe ||
            Find.ScreenshotModeHandler?.Active == true || !RimSphereMod.Settings.ShareWorldPointers) return;
        var font = Text.Font;
        var color = GUI.color;
        var anchor = Text.Anchor;
        Rows.Clear();
        try
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            var layer = Find.WorldSelector?.SelectedLayer;
            if (layer == null) return;
            long now = Environment.TickCount64;
            foreach (var cursor in Peers.Values)
            {
                if (now >= cursor.Until || cursor.Tile.Layer != layer) continue;
                if (!TryProject(layer.Origin + layer.GetTileCenter(cursor.Tile), out var tip)) continue;
                Rows.TryGetValue(cursor.Tile, out int index);
                Rows[cursor.Tile] = index + 1;
                var tail = tip + new Vector2(14f, 18f + index * 17f);
                Arrow(tip, tail, Color.black, 4f);
                Arrow(tip, tail, cursor.Tint, 2f);
                var box = new Rect(tail.x + 4f, tail.y - 9f, cursor.Name.GetWidthCached() + 5f, 20f);
                GUI.color = Color.black;
                Widgets.Label(new Rect(box.x + 1, box.y + 1, box.width, box.height), cursor.Name);
                GUI.color = cursor.Tint;
                Widgets.Label(box, cursor.Name);
                GUI.color = color;
            }
        }
        finally { GUI.color = color; Text.Font = font; Text.Anchor = anchor; }
    }

    internal static bool TryProject(Vector3 world, out Vector2 point)
    {
        point = default;
        var layer = Find.WorldSelector?.SelectedLayer;
        if (layer == null) return false;
        var radius = world - layer.Origin;
        if (Vector3.Dot(radius, Find.WorldCamera.transform.position - world) <= 0f) return false;
        point = GenWorldUI.WorldToUIPosition(world);
        return point.x >= 0 && point.y >= 0 && point.x <= Verse.UI.screenWidth && point.y <= Verse.UI.screenHeight;
    }

    private static void Arrow(Vector2 tip, Vector2 tail, Color color, float width)
    {
        Widgets.DrawLine(tip, tail, color, width);
        Widgets.DrawLine(tip, tip + new Vector2(1f, 10f), color, width);
        Widgets.DrawLine(tip, tip + new Vector2(10f, 3f), color, width);
    }
}
