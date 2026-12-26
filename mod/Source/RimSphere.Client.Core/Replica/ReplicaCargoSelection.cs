using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using static RimSphere.Protocol.ReplicaCargo;

namespace RimSphere.Client.Replica;

// Leave selection to the game whenever a complete item can be reconstructed.
// The compact inspector is only for incomplete or unsupported host data.
internal static partial class ReplicaCargoSync
{
    internal static Row? ResolveLoose(Map map, int id)
    {
        if (map != _map || !Rows.TryGetValue(id, out var row) || row.Type == Kind.Container)
            return null;
        var cell = new IntVec3(row.X, 0, row.Z);
        return LooseCargo.TryGetValue(cell, out var group) && group.Contains(row) && CanView(cell) ? row : null;
    }

    internal static Row? SelectedLoose(Map map)
    {
        if (_window == null || Find.WindowStack?.IsOpen(_window) != true) return null;
        var row = ResolveLoose(map, _window.SelectedId);
        return row != null && row.X == _window.Cell.x && row.Z == _window.Cell.z ? row : null;
    }

    // A corpse can share a cell with dropped gear or a building. Materialize
    // before testing occupancy, then let the native selector cycle the stack.
    internal static bool MaterializeAt(Map map, IntVec3 cell)
    {
        if (map != _map || map != Find.CurrentMap || !ReplicaClientManager.CurrentReplica(map) ||
            !LooseCargo.TryGetValue(cell, out var group) || cell.Fogged(map) ||
            !group.Any(r => r.Type == Kind.Corpse && r.Native?.Body != null)) return false;
        ReplicaFallenColonists.Sync(map, Rows, cell);
        if (!group.Any(r => ReplicaFallenColonists.HasNativeCorpse(r.Id))) return false;
        RefreshCargo(map);
        CloseWindow();
        return true;
    }

    private static Row? UnderCursor()
    {
        if (LooseCargo.Count == 0 || _map == null || _map != Find.CurrentMap ||
            !WorldRendererUtility.DrawingMap || Find.ScreenshotModeHandler.Active ||
            Find.CameraDriver == null || Find.WindowStack.MouseObscuredNow ||
            !Find.WindowStack.CurrentWindowGetsInput || Find.DesignatorManager.SelectedDesignator != null ||
            Find.Targeter.IsTargeting || Find.ColonistBar.ColonistOrCorpseAt(Verse.UI.MousePositionOnUIInverted) != null)
            return null;
        // Use the map cell directly. The tooltip's UI rectangle is rounded and
        // shifted up by a pixel, which would leave a dead strip at low zoom.
        var cell = Verse.UI.MouseCell();
        if (MaterializeAt(_map, cell) || !LooseCargo.TryGetValue(cell, out var group) || group.Count == 0 ||
            !CanView(cell) || Occupied(_map, cell, true)) return null;
        return group[0];
    }

    // The game's own click handler has already distinguished a click from a
    // drag. Leave right clicks to the existing FloatMenuMakerMap forwarding.
    [HarmonyPatch(typeof(Selector), "SelectUnderMouse")]
    private static class PickCargo
    {
        private static bool Prefix(Selector __instance)
        {
            if (UnderCursor() is not { } row) return true;
            if (!Selector.ShiftIsHeld) __instance.ClearSelection();
            CloseWindow();
            _window = new CargoWindow(new IntVec3(row.X, 0, row.Z), row.Id);
            Find.WindowStack.Add(_window);
            return false;
        }
    }
}
