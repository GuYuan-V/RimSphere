using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Tracks which co-op player placed each blueprint or plan cell so multiple players
/// planning the same base can visually distinguish each other's designs.
/// </summary>
public static class PlanAttributionTracker
{
    private static readonly Dictionary<int, string> AuthorByThingId = new();
    private static readonly Dictionary<(int MapId, int CellIndex), string> AuthorByPlanCell = new();

    public static void RecordThingAuthor(int thingId, string authorName)
    {
        if (thingId <= 0 || string.IsNullOrEmpty(authorName)) return;
        AuthorByThingId[thingId] = authorName;
    }

    public static void RemoveThing(int thingId) => AuthorByThingId.Remove(thingId);

    public static string GetThingAuthor(int thingId) =>
        AuthorByThingId.TryGetValue(thingId, out string? name) ? name : string.Empty;

    public static void RecordPlanCell(Map map, IntVec3 cell, string authorName)
    {
        if (map == null || !cell.InBounds(map) || string.IsNullOrEmpty(authorName)) return;
        AuthorByPlanCell[(map.uniqueID, map.cellIndices.CellToIndex(cell))] = authorName;
    }

    public static void RemovePlanCell(Map map, IntVec3 cell)
    {
        if (map == null || !cell.InBounds(map)) return;
        AuthorByPlanCell.Remove((map.uniqueID, map.cellIndices.CellToIndex(cell)));
    }

    public static string GetPlanCellAuthor(Map map, IntVec3 cell)
    {
        if (map == null || !cell.InBounds(map)) return string.Empty;
        return AuthorByPlanCell.TryGetValue((map.uniqueID, map.cellIndices.CellToIndex(cell)), out string? name)
            ? name
            : string.Empty;
    }

    public static Color ColorForAuthor(string authorName)
    {
        int hash = GenText.StableStringHash(authorName ?? string.Empty);
        float hue = Math.Abs(hash % 360) / 360f;
        return Color.HSVToRGB(hue, 0.55f, 0.95f);
    }

    public static void Clear()
    {
        AuthorByThingId.Clear();
        AuthorByPlanCell.Clear();
    }
}
