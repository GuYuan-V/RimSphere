using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

// DoSingleTick and MapPreTick normally publish shader time and plant sway.
// The co-op shell never runs them. Update just the drawing inputs, on the
// main thread, after the map mesh update has registered new plant materials.
internal static class ReplicaVisualEffects
{
    private sealed class Scene(Map map)
    {
        internal readonly Map Map = map;
        internal readonly float OriginalSeconds = Shader.GetGlobalFloat(ShaderPropertyIDs.GameSeconds);
        internal readonly float OriginalTime = Shader.GetGlobalFloat(ShaderPropertyIDs.GameTime);
        internal readonly Dictionary<Material, float> Originals = new(ReferenceEqualityComparer.Instance);
        internal readonly List<SkyLayer> Layers = new();
        internal readonly List<(Vector3 Position, float Size, int Id)> Flames = new();
        internal WeatherWorker? Weather;
        internal string ConditionsSig = string.Empty;
        internal double LastTick = -1;
        internal double NextSample;
        internal double Sway;
        internal float Speed;
        internal float Seconds;
        internal int MaterialCount;
        internal bool Enabled;
        internal bool WeatherFailed, WindFailed, ParticlesFailed;
    }

    private static Scene? scene;

    // WeatherManagerTick may schedule lightning or apply toxic damage. Read
    // only the panners that SkyManager already initialized for this weather.
    private sealed class SkyLayer(Material mat, int id, Vector2 direction, float speed, SkyOverlay? storm = null)
    {
        private readonly Vector2 original = mat.GetTextureOffset(id);
        private readonly Vector2 step = direction * (speed * mat.GetTextureScale(id).x);
        private Vector2 offset = mat.GetTextureOffset(id);
        private readonly Color originalTint = storm == null ? default : mat.color;
        private Color? tint;

        public void Advance(float ticks, float light)
        {
            if (mat == null) return;
            if (storm != null)
            {
                // Sand and blizzard overlays defer their tint until TickOverlay.
                Color color = storm is WeatherOverlay_SandHard sand ? Storm.Sand(sand) : Storm.Snow((WeatherOverlay_SnowBlizzard)storm);
                float redGreen = storm is WeatherOverlay_SandHard ? light * light : light;
                tint = mat.color = new Color(color.r * redGreen, color.g * redGreen, color.b * light, color.a);
            }
            if (ticks <= 0) return;
            offset -= step * ticks;
            mat.SetTextureOffset(id, offset);
        }

        public void Restore()
        {
            if (mat != null && mat.GetTextureOffset(id) == offset) mat.SetTextureOffset(id, original);
            if (mat != null && tint is { } applied && mat.color == applied) mat.color = originalTint;
        }
    }

    private static class Storm
    {
        internal static readonly AccessTools.FieldRef<WeatherOverlay_SandHard, Color> Sand =
            AccessTools.FieldRefAccess<WeatherOverlay_SandHard, Color>("color");
        internal static readonly AccessTools.FieldRef<WeatherOverlay_SnowBlizzard, Color> Snow =
            AccessTools.FieldRefAccess<WeatherOverlay_SnowBlizzard, Color>("color");
    }

    private static class Sky
    {
        private static readonly AccessTools.FieldRef<WeatherDef, WeatherWorker?> Worker =
            AccessTools.FieldRefAccess<WeatherDef, WeatherWorker?>("workerInt");

        private static T Read<T>(object obj, string field) =>
            (T)AccessTools.Field(obj.GetType(), field).GetValue(obj)!;

        internal static void Update(Scene view, float ticks)
        {
            var current = view.Map.weatherManager?.curWeather is { } def ? Worker(def) : null;
            var conds = view.Map.gameConditionManager?.ActiveConditions;
            string condSig = string.Empty;
            if (conds is { Count: > 0 })
            {
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < conds.Count; i++)
                    if (conds[i]?.def != null) sb.Append(conds[i].def.defName).Append('|');
                condSig = sb.ToString();
            }
            if (current != view.Weather || !string.Equals(condSig, view.ConditionsSig, StringComparison.Ordinal))
            {
                foreach (var layer in view.Layers) layer.Restore();
                view.Layers.Clear();
                view.Weather = current;
                view.ConditionsSig = condSig;

                void AddOverlays(List<SkyOverlay>? overlays)
                {
                    if (overlays == null) return;
                    foreach (var overlay in overlays)
                    {
                        if (overlay == null || overlay.GetType().Assembly != typeof(SkyOverlay).Assembly) continue;
                        if (overlay is WeatherOverlayDualPanner dual && dual.worldOverlayMat != null)
                        {
                            for (int i = 1; i <= 2; i++)
                            {
                                int id = Shader.PropertyToID(i == 1 ? "_MainTex" : "_MainTex2");
                                if (i == 2 && !dual.worldOverlayMat.HasProperty(id)) continue;
                                view.Layers.Add(new(dual.worldOverlayMat, id, Read<Vector2>(dual, $"worldPanDir{i}"),
                                    Read<float>(dual, $"worldOverlayPanSpeed{i}")));
                            }
                        }
                        else if (overlay is WeatherOverlay_SnowBlizzard or WeatherOverlay_TorrentialRain or WeatherOverlay_SandHard)
                        {
                            for (int i = 0; i < 4; i++)
                            {
                                var pan = Read<TexturePannerSpeedCurve>(overlay, $"panner{i}");
                                var mat = Read<Material>(pan, "material");
                                if (mat != null) view.Layers.Add(new(mat, Read<int>(pan, "propertyID"), pan.direction, pan.speed,
                                    i % 2 == 0 && overlay is not WeatherOverlay_TorrentialRain ? overlay : null));
                            }
                        }
                    }
                }

                AddOverlays(current?.overlays);
                if (conds != null)
                {
                    for (int i = 0; i < conds.Count; i++)
                    {
                        try { AddOverlays(conds[i]?.SkyOverlays(view.Map)); }
                        catch { }
                    }
                }
            }
            float light = 0.5f + 0.5f * (view.Map.skyManager?.CurSkyGlow ?? 1f);
            foreach (var layer in view.Layers) layer.Advance(ticks, light);
        }
    }

    // Only cache read access to the rendering list and the game's noise sampler.
    // WindManagerTick would also settle wind sources and invoke mod conditions.
    private static class Wind
    {
        internal static readonly List<Material> Plants =
            (List<Material>)AccessTools.Field(typeof(WindManager), "plantMaterials").GetValue(null)!;
        private static readonly Func<WindManager, int, float> BaseSpeed =
            AccessTools.MethodDelegate<Func<WindManager, int, float>>(AccessTools.Method(typeof(WindManager), "BaseWindSpeedAt"));

        internal static float Sample(Map map)
        {
            // v6 sends weather but not the host's wind noise or local wind sources.
            float speed = map.windManager != null && Find.World?.info != null
                ? BaseSpeed(map.windManager, Find.TickManager.TicksAbs) : 0.5f;
            if (map.weatherManager is { curWeather: not null, lastWeather: not null } weather)
            {
                float factor = weather.CurWindSpeedFactor;
                float minimum = weather.CurWindSpeedOffset;
                speed = minimum > 0f
                    ? Mathf.Lerp(minimum, 2f * factor, Mathf.InverseLerp(0.04f, 2f, speed))
                    : speed * factor;
            }
            return float.IsFinite(speed) ? Mathf.Clamp01(speed) : 0f;
        }
    }

    internal static void Clear()
    {
        var old = scene;
        scene = null;
        if (old == null) return;
        foreach (var layer in old.Layers) layer.Restore();
        // Plant materials are shared across maps. Do not overwrite values
        // already replaced by the game during a transition.
        if (Shader.GetGlobalFloat(ShaderPropertyIDs.GameSeconds) == old.Seconds)
            Shader.SetGlobalFloat(ShaderPropertyIDs.GameSeconds, old.OriginalSeconds);
        if (Shader.GetGlobalFloat(ShaderPropertyIDs.GameTime) == old.Seconds)
            Shader.SetGlobalFloat(ShaderPropertyIDs.GameTime, old.OriginalTime);
        foreach (var (material, previous) in old.Originals)
            if (material != null && material.GetFloat(ShaderPropertyIDs.SwayHead) == (float)old.Sway)
                material.SetFloat(ShaderPropertyIDs.SwayHead, previous);
    }

    [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh))]
    private static class MapEffects
    {
        public static void Prefix(Map ___map)
        {
            if (!ReplicaClientManager.IsReplicaMap(___map))
            {
                if (scene != null && ___map == Find.CurrentMap) Clear();
                return;
            }
            if (___map != Find.CurrentMap || ___map.Parent != ReplicaClientManager.ActiveParent || ___map.Disposed)
                return;

            if (scene != null && scene.Map != ___map) Clear();
            var view = scene ??= new Scene(___map);
            view.Flames.Clear();
            double tick = ReplicaClientManager.VisualTicks;
            float elapsed = tick > view.LastTick && view.LastTick >= 0 ? (float)ReplicaClientManager.VisualDeltaTicks : 0f;
            view.Seconds = (float)(tick / 60d);
            Shader.SetGlobalFloat(ShaderPropertyIDs.GameSeconds, view.Seconds);
            // GlobalRendererUtility refreshes _GameTime on every map update.
            Shader.SetGlobalFloat(ShaderPropertyIDs.GameTime, view.Seconds);
            if (!view.WeatherFailed)
            {
                try { Sky.Update(view, elapsed); }
                catch (Exception ex)
                {
                    view.WeatherFailed = true;
                    Log.WarningOnce($"[RimSphere] 当前镜像的天气动画无法更新：{ex.Message}", 509412);
                }
            }
            if (!view.WindFailed)
            {
                try { UpdatePlants(view, tick, elapsed); }
                catch (Exception ex)
                {
                    view.WindFailed = true;
                    Log.WarningOnce($"[RimSphere] 当前镜像的植物动画无法更新：{ex.Message}", 509413);
                }
            }
            view.LastTick = tick;
        }

        private static void UpdatePlants(Scene view, double tick, float elapsed)
        {
            bool enabled = Prefs.PlantWindSway;
            var plants = Wind.Plants;
            if ((tick == view.LastTick || !enabled) && enabled == view.Enabled &&
                plants.Count == view.MaterialCount) return;

            if (enabled)
            {
                if (!view.Enabled || tick >= view.NextSample)
                {
                    view.Speed = Wind.Sample(view.Map);
                    view.NextSample = tick + 60;
                }
                view.Sway += elapsed * view.Speed;
            }
            else view.Sway = 0;
            view.Enabled = enabled;
            int id = ShaderPropertyIDs.SwayHead;
            for (int i = 0; i < plants.Count; i++)
            {
                Material mat = plants[i];
                if (mat == null) continue;
                if (i >= view.MaterialCount) view.Originals.TryAdd(mat, mat.GetFloat(id));
                mat.SetFloat(id, (float)view.Sway);
            }
            view.MaterialCount = plants.Count;
        }
    }

    // Native Graphic_Flicker steps to a new radial offset every 15 ticks.
    // Supply the difference to its next offset so motion stays continuous,
    // leaving material selection, flame size and drawing entirely to the game.
    [HarmonyPatch(typeof(Graphic_Flicker), nameof(Graphic_Flicker.DrawWorker))]
    private static class Flame
    {
        private static bool InView(Thing? thing) =>
            scene != null && thing != null && ReplicaClientManager.IsReplicaMap(scene.Map) &&
            thing.MapHeld == scene.Map && scene.Map == Find.CurrentMap;

        // DisplayTick deliberately waits for the host. Only this graphic needs
        // the uninterrupted render phase, including its texture frame selection.
        private static int DrawTick(int actual, Thing? thing) =>
            InView(thing) ? (int)ReplicaClientManager.VisualTicks : actual;

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var getter = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TicksGame));
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (!instruction.Calls(getter)) continue;
                yield return new CodeInstruction(OpCodes.Ldarg_S, (byte)4); // thing, after loc, rot and thingDef
                yield return CodeInstruction.Call(typeof(Flame), nameof(DrawTick));
            }
        }

        public static void Prefix(ref Vector3 __0, Thing? __3)
        {
            if (__3 == null || !InView(__3)) return;
            float size = __3 is Fire fire ? fire.fireSize : __3.TryGetComp<CompFireOverlayBase>()?.FireSize ?? 1f;
            if (size > 0 && UnityData.IsInMainThread && !scene!.ParticlesFailed && scene.Flames.Count < 48 &&
                (__3 is Fire || __3.def?.defName == "Campfire"))
                scene.Flames.Add((__0, Math.Min(size, 1.75f), __3.thingIDNumber));
            double frame = (ReplicaClientManager.VisualTicks + Math.Abs((long)(__3.thingIDNumber ^ 0x80fd52))) / 15d;
            var pattern = GenRadial.RadialPattern;
            int i = (int)frame % pattern.Length;
            var offset = pattern[(i + 1) % pattern.Length] - pattern[i];
            __0 += offset.ToVector3() * ((float)(frame - (int)frame) * 0.05f * size / GenRadial.MaxRadialPatternRadius);
        }
    }

    // Submit visual instances to the native draw batch just before it flushes.
    // No CreateFleck, Rand, game entities, queued particles or simulation ticks.
    [HarmonyPatch(typeof(FleckManager), nameof(FleckManager.FleckManagerDraw))]
    private static class Embers
    {
        public static void Prefix(Map ___parent, DrawBatch ___drawBatch)
        {
            if (scene == null || ___parent != scene.Map || ___parent != Find.CurrentMap ||
                !ReplicaClientManager.IsReplicaMap(scene.Map) || scene.Flames.Count == 0) return;
            try
            {
                foreach (var (position, size, id) in scene.Flames)
                {
                    if (size > 0.5f)
                        Draw(___drawBatch, FleckDefOf.FireGlow, position, id ^ 0x51a7, size * 1.45f, 120, 0.15f);
                    Draw(___drawBatch, FleckDefOf.Smoke, position, id, size * 1.6f, 610, 0.5f);
                    Draw(___drawBatch, FleckDefOf.MicroSparks, position, id, size, 180, 1.2f);
                }
            }
            catch (Exception ex)
            {
                scene.ParticlesFailed = true;
                Log.WarningOnce($"[RimSphere] 当前镜像的烟雾和火星无法绘制：{ex.Message}", 509414);
            }
            scene.Flames.Clear();
        }

        private static void Draw(DrawBatch batch, FleckDef? def, Vector3 position, int id, float size, int period, float speed)
        {
            if (def?.graphicData is not { } data || data.graphicClass != typeof(Graphic_Fleck)) return;
            float age = (float)((ReplicaClientManager.VisualTicks + (uint)id * 37u) % period / 60d);
            if (age >= def.Lifetime || data.Graphic is not Graphic_Fleck graphic ||
                graphic.GetType() != typeof(Graphic_Fleck)) return;
            var fade = new FleckStatic { def = def, ageSecs = age, solidTimeOverride = -1f };
            position.y = def.altitudeLayer.AltitudeFor(def.altitudeLayerIncOffset);
            position.x += age * speed * 0.55f;
            position.z += age * speed * 0.83f;
            size += age * def.growthRate;
            graphic.DrawFleck(new FleckDrawData
            {
                alpha = fade.Alpha, color = Color.white, pos = position, rotation = age * (id % 39 - 19),
                scale = new Vector3(size, 1, size), ageSecs = age, id = id
            }, batch);
        }
    }
}
