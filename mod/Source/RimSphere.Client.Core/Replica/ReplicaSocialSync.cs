using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

// Keep mood reasons and social information display-only. Never add memories or
// ancestry to a real pawn, and never recalculate the replica's mood from them.
internal static class ReplicaSocialSync
{
    private static readonly Dictionary<int, ReplicaFields.Person> People = new();
    private static string Short(string? s, int n) => string.IsNullOrEmpty(s) ? "" : s.Length > n ? s[..n] : s;

    public static void Capture(Pawn pawn, IReadOnlyList<Pawn> others, ReplicaFields data)
    {
        var row = new ReplicaFields.Person(pawn.thingIDNumber, [], []);
        try
        {
            if (pawn.needs?.mood?.thoughts is { } handler)
            {
                var groups = new List<Thought>();
                handler.GetDistinctMoodThoughtGroups(groups);
                foreach (var group in groups)
                {
                    if (row.Thoughts.Count >= 48) break;
                    try
                    {
                        float offset = handler.MoodOffsetOfGroup(group);
                        if (float.IsFinite(offset))
                            row.Thoughts.Add(new(Short(group.LabelCap, 100), offset, Short(group.Description, 180)));
                    }
                    catch (Exception ex) { Log.WarningOnce($"[RimSphere] 心情原因读取失败：{ex.Message}", 507775); }
                }
                row.Thoughts.Sort(static (a,b) => b.Offset.CompareTo(a.Offset));
            }
            if (pawn.relations != null)
                foreach (var other in others)
                {
                    if (row.Links.Count >= 48) break;
                    if (other == pawn || other.relations == null) continue;
                    row.Links.Add(new(other.thingIDNumber, Math.Clamp(pawn.relations.OpinionOf(other), -100, 100),
                        pawn.GetRelations(other).Take(12).Select(r => r.defName).ToArray()));
                }
            data.People.Add(row);
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 人际关系读取失败：{ex.Message}", 507776); }
    }

    internal static void Clear() => People.Clear();
    internal static void Apply(ReplicaFields data)
    {
        foreach (var row in data.People) People[row.Id] = row;
    }

    private static bool TryLink(Pawn pawn, Pawn other, out ReplicaFields.Link found)
    {
        found = default;
        if (People.Count == 0 || !ReplicaClientManager.TryGetRemoteId(pawn, out int id) ||
            !People.TryGetValue(id, out var info) || !ReplicaClientManager.TryGetRemoteId(other, out int second)) return false;
        foreach (var link in info.Links)
            if (link.OtherId == second) { found = link; return true; }
        return false;
    }

    [HarmonyPatch(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.OpinionOf))]
    private static class Opinion
    {
        public static bool Prefix(Pawn ___pawn, Pawn __0, ref int __result)
        {
            if (!TryLink(___pawn, __0, out var link)) return true;
            __result = link.Opinion;
            return false;
        }
    }

    [HarmonyPatch(typeof(PawnRelationUtility), nameof(PawnRelationUtility.GetRelations))]
    private static class Relations
    {
        public static bool Prefix(Pawn __0, Pawn __1, ref IEnumerable<PawnRelationDef> __result)
        {
            if (!TryLink(__0, __1, out var link)) return true;
            __result = link.Relations.Select(d => DefDatabase<PawnRelationDef>.GetNamedSilentFail(d)).OfType<PawnRelationDef>();
            return false;
        }
    }

    [HarmonyPatch(typeof(NeedsCardUtility), "DrawThoughtListing")]
    private static class MoodList
    {
        public static bool Prefix(Rect __0, Pawn __1, ref Vector2 __2)
        {
            if (People.Count == 0 || !ReplicaClientManager.TryGetRemoteId(__1, out int id) ||
                !People.TryGetValue(id, out var row)) return true;
            float width = Math.Max(1f, __0.width - 18f);
            const float line = 26f;
            var oldColor = GUI.color;
            var oldAnchor = Text.Anchor;
            bool wrap = Text.WordWrap;
            Widgets.BeginScrollView(__0, ref __2, new Rect(0, 0, width, row.Thoughts.Count * line));
            try
            {
                Text.WordWrap = false;
                for (int i = 0; i < row.Thoughts.Count; i++)
                {
                    var entry = row.Thoughts[i];
                    var area = new Rect(0, i * line, width, line);
                    if ((i & 1) != 0) Widgets.DrawLightHighlight(area);
                    Text.Anchor = TextAnchor.MiddleLeft;
                    GUI.color = oldColor;
                    Widgets.Label(new Rect(3f, area.y, width - 57f, line), entry.Label.Truncate(width - 58f));
                    Text.Anchor = TextAnchor.MiddleRight;
                    GUI.color = entry.Offset < 0 ? NeedsCardUtility.MoodColorNegative : NeedsCardUtility.MoodColor;
                    Widgets.Label(new Rect(width - 55f, area.y, 52f, line), entry.Offset.ToString("+0.#;-0.#;0"));
                    TooltipHandler.TipRegion(area, entry.Label + "\n" + entry.Detail);
                }
            }
            finally
            {
                Text.WordWrap = wrap;
                GUI.color = oldColor;
                Text.Anchor = oldAnchor;
                Widgets.EndScrollView();
            }
            return false;
        }
    }
}
