using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

// ColonyAnimals includes pawns inside transporters and other holders. Until a
// real pawn arrives there is no safe target for the native table's bulk orders.
// Keep the display rows separate from MapPawns, world pawns and the ID registry.
[HarmonyPatch(typeof(MainTabWindow_Animals), nameof(MainTabWindow_Animals.DoWindowContents))]
internal static class ReplicaHeldAnimals
{
    private static readonly ConditionalWeakTable<Map, ReplicaAnimalEntry[]> Held = new();

    internal static void Apply(Map map, IReadOnlyList<ReplicaAnimalEntry> records)
    {
        Held.Remove(map);
        if (map.Disposed || !ReplicaClientManager.IsReplicaMap(map)) return;
        var rows = records.Where(row => row.Held).ToArray();
        if (rows.Length > 0) Held.Add(map, rows);
    }

    internal static ReplicaAnimalEntry[] Visible(Map? map)
    {
        if (map == null || map != Find.CurrentMap || !ReplicaClientManager.CurrentReplica(map) ||
            !Held.TryGetValue(map, out var rows)) return [];
        // The spawn event can precede the next full roster by a frame or more.
        bool Landed(ReplicaAnimalEntry row) =>
            ReplicaClientManager.TryResolveRemoteThing(row.Id, out var local) &&
            local is Pawn { Spawned: true } && local.Map == map;
        return Array.Exists(rows, Landed) ? rows.Where(row => !Landed(row)).ToArray() : rows;
    }

    private static string Species(ReplicaAnimalEntry row) =>
        DefDatabase<PawnKindDef>.GetNamedSilentFail(row.Kind)?.label ?? row.Kind;

    private static string Name(ReplicaAnimalEntry row) =>
        string.IsNullOrWhiteSpace(row.Name) ? Species(row) :
            row.Name.Replace('<', '＜').Replace('>', '＞').Replace('\n', ' ').Replace('\r', ' ');

    private static void Postfix(Rect __0)
    {
        var map = Find.CurrentMap;
        var rows = Visible(map);
        if (rows.Length == 0) return;
        // Vanilla reserves 53px below the table, with auto-slaughter at x=0..260.
        var button = new Rect(__0.x + 268f, __0.yMax - 42f, Mathf.Min(__0.width - 268f, 530f), 32f);
        if (button.width < 60f) return;
        string names = string.Join("、", rows.Take(4).Select(Name));
        string summary = string.Format(RimText.Get("容器内 {0} 只 · {1}"), rows.Length, names) + (rows.Length > 4 ? "…" : "");
        if (Widgets.ButtonText(button, summary.Truncate(button.width - 14f)))
            Find.WindowStack.Add(new Details(map));
        TooltipHandler.TipRegion(button, RimText.Get("查看容器和运输舱中的动物。出舱后可在上方列表中管理。"));
    }

    private sealed class Details : Window
    {
        private readonly System.WeakReference<Map> source;
        private Vector2 scroll;
        public override Vector2 InitialSize => new(560f, 370f);

        internal Details(Map map)
        {
            source = new(map);
            doCloseX = true;
            closeOnClickedOutside = true;
            absorbInputAroundWindow = true;
        }

        public override void DoWindowContents(Rect rect)
        {
            if (!source.TryGetTarget(out var map) || Visible(map) is not { Length: > 0 } rows)
            {
                Close(false);
                return;
            }
            Widgets.Label(new Rect(0, 0, rect.width - 40f, 30f), string.Format(RimText.Get("容器中的动物（{0}） · 只读"), rows.Length));
            var outer = new Rect(0, 36f, rect.width, rect.height - 36f);
            var inner = new Rect(0, 0, outer.width - 18f, rows.Length * 32f);
            Widgets.BeginScrollView(outer, ref scroll, inner);
            for (int i = Math.Max(0, (int)(scroll.y / 32f)); i < rows.Length && i * 32f < scroll.y + outer.height; i++)
            {
                var row = rows[i];
                var line = new Rect(0, i * 32f, inner.width, 32f);
                if (i % 2 == 0) Widgets.DrawLightHighlight(line);
                string gender = (Gender)row.Gender switch { Gender.Female => RimText.Get("雌"), Gender.Male => RimText.Get("雄"), _ => "—" };
                string label = string.Format(RimText.Get("{0}   ·   {1}   ·   {2}   ·   {3} 岁"), Name(row), Species(row), gender, row.AgeTicks / GenDate.TicksPerYear);
                Widgets.Label(new Rect(7, line.y + 4f, line.width - 14f, 26f), label.Truncate(line.width - 14f));
                TooltipHandler.TipRegion(line, label);
            }
            Widgets.EndScrollView();
        }
    }
}
