using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using static RimSphere.Protocol.ReplicaCargo;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaCargoSync
{
    // Loose cargo has no live Thing on this map. Draw the installed game materials in
    // world space so lighting, zoom, fog and pawn overlap work just like normal items.
    private readonly record struct Layer(Material Material, Mesh Mesh, Matrix4x4 Matrix);
    private sealed record Visual(Row Source, Layer[] Layers);
    private static readonly Dictionary<int, Visual> Visuals = new();

    [HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
    private static class DrawLooseThings
    {
        private static void Postfix(Map __instance)
        {
            if (LooseCargo.Count == 0 || _map != __instance || _map != Find.CurrentMap ||
                !ReplicaClientManager.CurrentReplica(__instance) || !WorldRendererUtility.DrawingMap ||
                Find.CameraDriver == null) return;
            var view = Find.CameraDriver.CurrentViewRect;
            foreach (var (cell, group) in LooseCargo)
            {
                if (!view.Contains(cell) || cell.Fogged(__instance) || Occupied(__instance, cell, false)) continue;
                var row = group[0];
                if (!Visuals.TryGetValue(row.Id, out var visual) || visual.Source != row)
                    Visuals[row.Id] = visual = BuildVisual(cell, row);
                foreach (var layer in visual.Layers)
                    Graphics.DrawMesh(layer.Mesh, layer.Matrix, layer.Material, 0, camera: null);
            }
        }
    }

    private static Color UnpackColor(uint rgba, Color fallback) => rgba == 0 ? fallback :
        new Color32((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), (byte)rgba);

    private static Visual BuildVisual(IntVec3 cell, Row row)
    {
        var layers = new List<Layer>(3);
        var center = cell.ToVector3ShiftedWithAltitude(AltitudeLayer.Item);
        try
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail(row.IconDef);
            if (row.Type == Kind.Corpse)
            {
                var look = row.Corpse;
                Rot4 facing = look == null ? Rot4.South : new Rot4(look.Facing);
                float angle = look?.Angle ?? 90f;
                if (def?.race?.Humanlike == true)
                    Humanlike(layers, center, look, facing, angle);
                else if (AnimalGraphic(look, def) is { } animal)
                    Add(layers, animal, center, facing, animal.drawSize, angle);
            }
            else if (row.Type == Kind.Packed)
            {
                // Same proportions and offsets as MinifiedThing.Print. The footprint
                // sets the crate size; the inner graphic can be larger than its cell.
                var size = def?.size.ToVector2() ?? Vector2.one;
                float scale = Mathf.Min(1f, 1.1f / Mathf.Max(size.x, size.y));
                if (def?.graphicData?.Graphic is { } inner)
                    Add(layers, Tinted(inner, row.DrawColorRgba), center + def.minifiedDrawOffset,
                        Rot4.South, inner.drawSize * (scale * def.minifiedDrawScale));
                var crate = GraphicDatabase.Get<Graphic_Single>("Things/Item/Minified/CrateFront", ShaderDatabase.Cutout);
                Add(layers, crate, center + Altitudes.AltIncVect * .1f, Rot4.North, size * (scale * 1.16f));
            }
            else if (DefDatabase<ThingDef>.GetNamedSilentFail(row.DefName)?.graphicData?.Graphic is { } unfinished)
                Add(layers, Tinted(unfinished, row.DrawColorRgba), center, Rot4.South, unfinished.drawSize);

            if (layers.Count == 0 && def?.uiIcon is { } icon && icon != BaseContent.BadTex)
                layers.Add(new(MaterialPool.MatFrom(icon, ShaderDatabase.Cutout, def.uiIconColor),
                    MeshPool.plane10, Matrix4x4.TRS(center, Quaternion.identity, Vector3.one)));
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 无法使用物品的原图，改用通用外观：{ex.Message}", 508106);
        }
        if (layers.Count == 0)
        {
            if (row.Type == Kind.Corpse)
                Add(layers, BodyPart(HeadTypeDefOf.Skull.graphicPath, Color.white), center, Rot4.South, Vector2.one * 1.5f);
            else
                Add(layers, GraphicDatabase.Get<Graphic_Single>("Things/Item/Minified/BurlapBag", ShaderDatabase.Cutout),
                    center, Rot4.South, Vector2.one);
        }
        return new(row, layers.ToArray());
    }

    private static Graphic Tinted(Graphic original, uint rgba)
    {
        Color color = UnpackColor(rgba, original.Color);
        return color == original.Color || original is not (Graphic_Single or Graphic_Multi)
            ? original : original.GetColoredVersion(original.Shader, color, original.ColorTwo);
    }

    private static void Add(List<Layer> layers, Graphic graphic, Vector3 center, Rot4 facing, Vector2 size, float angle = 0f)
    {
        if (graphic == BaseContent.BadGraphic || graphic.MatAt(facing) is not { } mat || mat == BaseContent.BadMat) return;
        bool flip = (facing == Rot4.West && graphic.WestFlipped) || (facing == Rot4.East && graphic.EastFlipped);
        var transform = Matrix4x4.TRS(center, Quaternion.AngleAxis(angle, Vector3.up), new Vector3(size.x, 1, size.y));
        layers.Add(new(mat, flip ? MeshPool.plane10Flip : MeshPool.plane10, transform));
    }

    private static Graphic? AnimalGraphic(CorpseLook? c, ThingDef? race)
    {
        if (race == null) return null;
        var kind = c == null ? null : DefDatabase<PawnKindDef>.GetNamedSilentFail(c.KindDef);
        if (kind?.race != race) kind = DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(k => k.race == race);
        if (kind?.lifeStages is not { Count: > 0 } stages) return null;
        var stage = stages[Math.Min(c?.LifeStage ?? int.MaxValue, stages.Count - 1)];
        bool female = c?.Gender == (byte)Gender.Female;
        var data = (female ? stage.femaleCorpseGraphicData : null) ?? stage.corpseGraphicData ??
                   (female ? stage.femaleGraphicData : null) ?? stage.bodyGraphicData;
        if (c?.RotStage == (byte)RotStage.Dessicated)
            data = (female ? stage.femaleDessicatedBodyGraphicData : null) ?? stage.dessicatedBodyGraphicData ?? data;
        if (c?.RotStage != (byte)RotStage.Rotting) return data?.Graphic;
        var graphic = ((female ? stage.femaleRottingGraphicData : null) ?? stage.rottingGraphicData ?? data)?.Graphic;
        return graphic?.GetColoredVersion(graphic.Shader, PawnRenderUtility.GetRottenColor(graphic.Color),
            PawnRenderUtility.GetRottenColor(graphic.ColorTwo));
    }

    private static Graphic BodyPart(string path, Color color) =>
        GraphicDatabase.Get<Graphic_Multi>(path, ShaderDatabase.Cutout, Vector2.one, color);

    private static void Humanlike(List<Layer> layers, Vector3 center, CorpseLook? c, Rot4 facing, float angle)
    {
        bool bones = c == null || c.RotStage == (byte)RotStage.Dessicated;
        var body = (c == null ? null : DefDatabase<BodyTypeDef>.GetNamedSilentFail(c.BodyTypeDef)) ?? BodyTypeDefOf.Male;
        var skin = bones ? Color.white : UnpackColor(c!.SkinColorRgba, Color.white);
        if (c?.RotStage == (byte)RotStage.Rotting) skin = PawnRenderUtility.GetRottenColor(skin);
        string bodyPath = bones ? body.bodyDessicatedGraphicPath : body.bodyNakedGraphicPath;
        if (string.IsNullOrEmpty(bodyPath)) bodyPath = BodyTypeDefOf.Male.bodyDessicatedGraphicPath;
        var size = Vector2.one * 1.5f;
        Add(layers, BodyPart(bodyPath, skin), center, facing, size, angle);
        if (c?.HasHead == false) return;
        var head = bones ? HeadTypeDefOf.Skull : DefDatabase<HeadTypeDef>.GetNamedSilentFail(c!.HeadTypeDef);
        if (head == null || string.IsNullOrEmpty(head.graphicPath)) return;
        var offset = body.headOffset;
        float x = facing == Rot4.East ? offset.x : facing == Rot4.West ? -offset.x : 0f;
        var at = center + new Vector3(x, 0, offset.y).RotatedBy(angle) + Altitudes.AltIncVect * .1f;
        Add(layers, BodyPart(head.graphicPath, skin), at, facing, size, angle);
        if (!bones && DefDatabase<HairDef>.GetNamedSilentFail(c!.HairDef) is { noGraphic: false } hair &&
            !string.IsNullOrEmpty(hair.texPath))
            Add(layers, BodyPart(hair.texPath, UnpackColor(c.HairColorRgba, Color.white)),
                at + Altitudes.AltIncVect * .1f, facing, size, angle);
    }
}
