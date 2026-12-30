using System.Collections;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    // The theme suppresses the vanilla draw, filters the cached animals and
    // virtualizes rows. Count only completed draws of the actual row objects.
    private static class ThemedAnimals
    {
        internal static bool Enabled { get; private set; }
        private static FieldInfo table = null!, source = null!, shown = null!, scroll = null!, viewport = null!, height = null!;
        private static FieldInfo[] columns = [];
        private static readonly List<object> drawn = [];
        private static readonly HashSet<object> seen = [];
        private static int generation = -1, frame = -1;
        private static long report;
        private static readonly Type? handlers = AccessTools.TypeByName("UIRethemed.Animals.AnimalHandlers");
        private static int handlerId;

        private static Pawn? Handler(Pawn dog) =>
            (Pawn?)AccessTools.DeclaredMethod(handlers, "Of").Invoke(null, [dog]);

        internal static void PrepareHandler(Map map)
        {
            if (handlers == null) return;
            var disabled = AccessTools.DeclaredMethod(handlers, "Disabled");
            var candidate = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => disabled.Invoke(null, [p]) is false)
                ?? throw new InvalidDataException("No eligible themed animal handler in this colony");
            handlerId = candidate.thingIDNumber;
            File.WriteAllText(OpsFile("animal-handler"), handlerId.ToString());
            Log($"ANIMAL_HANDLER_CANDIDATE id={handlerId}");
        }

        internal static bool HandlerMatches(Pawn dog, int step)
        {
            if (handlers == null) return true;
            var assigned = Handler(dog);
            return step != 1 ? assigned == null : assigned != null && AnimalId(assigned) == handlerId && handlerId > 0;
        }

        internal static void Change(Pawn dog, Pawn? master)
        {
            handlerId = int.Parse(File.ReadAllText(OpsFile("animal-handler")));
            var candidates = (List<Pawn>)AccessTools.DeclaredMethod(handlers, "Candidates").Invoke(null, null)!;
            if (candidates.Any(p => p.Map != dog.Map || AnimalId(p) <= 0))
                throw new InvalidDataException("Themed menu included a handler from another map");
            var target = master == null ? candidates.Single(p => AnimalId(p) == handlerId) : null;
            var row = Read(shown).Single(r => Field<Pawn>(r, "pawn") == dog);
            var selection = (IList)Activator.CreateInstance(shown.FieldType)!;
            selection.Add(row);
            var batch = AccessTools.TypeByName("UIRethemed.Animals.BatchChanges");
            var oldHandler = Handler(dog);
            var oldMaster = dog.playerSettings.Master;
            AccessTools.DeclaredMethod(batch, "SetHandler").Invoke(null, [selection, target]);
            AccessTools.DeclaredMethod(batch, "SetMaster").Invoke(null, [selection, master]);
            if (Handler(dog) != oldHandler || dog.playerSettings.Master != oldMaster)
                throw new InvalidDataException("Themed handler or master applied before host confirmation");
            Log($"ANIMAL_THEME_SENT handler={(target == null ? 0 : handlerId)} master={(master == null ? 0 : AnimalId(master))}");
        }

        internal static void Install(Harmony harmony)
        {
            if (!ModsConfig.IsActive("lazyfridaystudio.uirethemed.animals")) return;
            var renderer = AccessTools.TypeByName("UIRethemed.Animals.AnimalTable");
            var columnType = AccessTools.TypeByName("UIRethemed.Animals.AnimalColumns");
            table = AccessTools.Field(typeof(MainTabWindow_PawnTable), "table");
            source = AccessTools.Field(AccessTools.TypeByName("UIRethemed.Animals.AnimalsData"), "table");
            shown = AccessTools.Field(AccessTools.TypeByName("UIRethemed.Animals.AnimalsFilter"), "shown");
            columns = new[] { "shown", "orders", "training" }.Select(n => AccessTools.Field(columnType, n)).ToArray();
            scroll = AccessTools.Field(renderer, "scroll");
            viewport = AccessTools.Field(renderer, "viewport");
            height = AccessTools.Field(renderer, "contentHeight");
            HarmonyMethod Hook(string name) => new(typeof(ThemedAnimals), name);
            harmony.Patch(AccessTools.DeclaredMethod(AccessTools.TypeByName("UIRethemed.Core.TabSize"), "Follow"),
                Hook(nameof(BeforeResize)), Hook(nameof(AfterResize)));
            foreach (string method in new[] { "AnimalRow", "Card" })
                harmony.Patch(AccessTools.DeclaredMethod(renderer, method), postfix: Hook(nameof(AfterRow)));
            harmony.Patch(AccessTools.DeclaredMethod(renderer, "Draw"), Hook(nameof(BeforeDraw)), Hook(nameof(AfterDraw)));
            Enabled = true;
        }

        // TabSize.Follow calls Notify_ResolutionChanged when the tab's fit
        // changes. Only that call on the same open window can replace the
        // native table. Invalidate old proof, never rebuild a table ourselves.
        private static void BeforeResize(Window __0, out bool __state) =>
            __state = openAnimals != null && __0 == openAnimals && liveTable != null && table.GetValue(__0) == liveTable;

        private static void AfterResize(Window __0, bool __state)
        {
            if (!__state || __0 != openAnimals || table.GetValue(__0) is not PawnTable resized || resized == liveTable) return;
            liveTable = resized;
            lastAnimalPaints = animalPaints;
            seen.Clear();
            Log("ANIMAL_THEME_RESIZED waiting for fresh paint");
        }

        private static void BeforeDraw()
        {
            drawn.Clear();
            frame = -1;
        }

        private static void AfterRow(object __1, bool __runOriginal)
        {
            if (__runOriginal && openAnimals != null && Event.current?.type == EventType.Repaint) drawn.Add(__1);
        }

        private static void AfterDraw(bool __runOriginal)
        {
            if (__runOriginal && Event.current?.type == EventType.Repaint) frame = Time.frameCount;
        }

        private static T Field<T>(object row, string key) => (T)AccessTools.Field(row.GetType(), key).GetValue(row)!;
        private static IEnumerable<object> Read(FieldInfo f) => ((IEnumerable)f.GetValue(null)!).Cast<object>();
        private static bool Current(object row)
        {
            var p = Field<Pawn>(row, "pawn");
            var dm = p.MapHeld?.designationManager;
            return Field<string>(row, "name") == p.LabelShortCap.ToString() &&
                   Field<Pawn?>(row, "master") == p.playerSettings?.Master &&
                   Field<bool>(row, "trained") == (p.training?.HasLearned(TrainableDefOf.Obedience) == true) &&
                   Field<bool>(row, "bonded") == (p.relations?.GetDirectRelationsCount(PawnRelationDefOf.Bond, null) > 0) &&
                   Field<bool>(row, "slaughter") == (dm?.DesignationOn(p, DesignationDefOf.Slaughter) != null) &&
                   Field<bool>(row, "release") == (dm?.DesignationOn(p, DesignationDefOf.ReleaseAnimalToWild) != null);
        }

        internal static bool Rendered(Pawn[] cached)
        {
            if (frame != Time.frameCount || source.GetValue(null) != liveTable || drawn.Count == 0) return false;
            var rows = Read(shown).ToArray();
            var ids = rows.Select(r => Field<Pawn>(r, "pawn")).ToArray();
            bool matches = ids.SequenceEqual(cached) && rows.All(Current);
            var defs = columns.SelectMany(Read).Select(c => Field<PawnColumnDef>(c, "def").defName).ToHashSet();
            var native = liveTable!.Columns.Select(c => c.defName).ToHashSet();
            bool controls = new[] { "FollowDrafted", "FollowFieldwork", "AnimalDig", "AnimalForage",
                "Slaughter", "ReleaseAnimalToWild" }.All(key => native.Contains(key) == defs.Contains(key));
            if (generation != lastAnimalPaints || !matches || !controls) seen.Clear();
            generation = lastAnimalPaints;
            seen.IntersectWith(rows);
            if (matches && controls && drawn.Distinct().Count() == drawn.Count && drawn.All(rows.Contains))
            {
                seen.UnionWith(drawn);
                if (seen.Count == rows.Length)
                {
                    if (animalPaints == lastAnimalPaints)
                        Log($"ANIMAL_THEME_PAINT actual={seen.Count} cached={cached.Length} ids={string.Join(",", ids.Select(AnimalId))}");
                    return true;
                }
                // Scroll the actual viewport, without changing the model, filter
                // or sort order. Offscreen rows must be drawn on a later frame.
                var view = (Rect)viewport.GetValue(null)!;
                var pos = (Vector2)scroll.GetValue(null)!;
                var max = Math.Max(0f, (float)height.GetValue(null)! - view.height);
                pos.y = pos.y >= max - 1f ? 0f : Math.Min(max, pos.y + Math.Max(1f, view.height * .75f));
                scroll.SetValue(null, pos);
            }
            if (Now >= report)
            {
                report = Now + 1600;
                Log($"ANIMAL_THEME_WAIT drawn={drawn.Count} seen={seen.Count}/{rows.Length} cached={cached.Length} " +
                    $"matches={matches} controls={controls} columns={string.Join(",", defs)}");
            }
            return false;
        }
    }
}
