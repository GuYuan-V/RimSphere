using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using Verse;

namespace RimSphere.Client.Replica;

// [NL] Facial Animation normally initializes its controller during CompTick.
// Frozen pawns never receive that tick, leaving the master node's controller
// null. Keep the mod's nodes, textures, face types and settings, and drive
// only its frame mixer and mapper from the viewer clock when drawing a face.
[HarmonyPatch]
internal static class ReplicaFaceVisuals
{
    private static readonly Type? Master = AppDomain.CurrentDomain.GetAssemblies()
        .FirstOrDefault(a => a.GetName().Name == "FacialAnimation")?
        .GetType("FacialAnimation.NLFacialAnimationMasterNode");

    private static MethodBase? TargetMethod() => Master?.GetMethod("UpdateAnimation", Type.EmptyTypes);
    private static bool Prepare() => Master?.IsAssignableTo(typeof(PawnRenderNode)) == true &&
        TargetMethod() is MethodInfo { IsStatic: false } m && m.ReturnType == typeof(void);

    private interface IPlayer
    {
        void Draw(PawnRenderNode node, ReplicaClientManager.PuppetVisualState puppet);
    }

    private static IPlayer? player;
    private static bool unavailable;

    private static bool Prefix(PawnRenderNode __instance)
    {
        if (!ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            __instance.tree?.pawn is not { } pawn || !ReplicaClientManager.TryGetPuppetState(pawn, out var puppet))
            return true;
        if (unavailable) return true;
        if ((puppet.Flags & 4) != 0 || pawn.Dead || !pawn.Spawned || pawn.Map != Find.CurrentMap ||
            !ReplicaClientManager.CurrentReplica(pawn.Map) || !UnityData.IsInMainThread ||
            Find.CameraDriver == null || Find.CameraDriver.CurrentZoom > CameraZoomRange.Middle) return false;
        try
        {
            if (player == null)
            {
                Type Resolve(string name) => Master!.Assembly.GetType("FacialAnimation." + name, true)!;
                var type = typeof(Player<,,,,>).MakeGenericType(Resolve("FaceAnimationDef"),
                    Resolve("FaceAnimationDef+AnimationFrame"), Resolve("AnimationFrameAccumulator"),
                    Resolve("AnimationFrameMapper"), Resolve("FacialAnimationModSettings"));
                player = (IPlayer)Activator.CreateInstance(type)!;
            }
            player.Draw(__instance, puppet);
            return false;
        }
        catch (Exception ex)
        {
            unavailable = true;
            Log.WarningOnce($"[RimSphere] 当前表情模组接口不可用，保留原始绘制：{ex.GetBaseException().Message}", 509681);
            return true;
        }
    }

    private readonly record struct Pose(string Job, bool Moving, float Mood);

    private static Pose ReadPose(ReplicaClientManager.PuppetVisualState puppet)
    {
        var pawn = puppet.LocalPawn;
        bool moving = (puppet.Flags & 8) != 0;
        var activity = ReplicaReadouts.TryGet(pawn, out var status) ? status.Activity : ReplicaActivity.None;
        var job = ReplicaSleepSync.IsAsleep(pawn) || activity == ReplicaActivity.Sleeping ? "LayDown" :
            (puppet.Flags & 2) != 0 ? "Wait_Downed" :
            activity == ReplicaActivity.Fleeing ? "FleeAndCower" :
            moving ? "Goto" :
            activity == ReplicaActivity.Attacking || (puppet.Flags & 1) != 0 ? "Wait_Combat" : "";
        return new Pose(job, moving && job is not ("LayDown" or "Wait_Downed"),
            pawn.needs?.mood?.CurLevelPercentage ?? .5f);
    }

    // Bind optional types once. Definitions and decoded frame references are
    // shared by race. No reflection, texture creation or global pawn scan in
    // the steady-state draw loop.
    private sealed class Player<TDef, TFrame, TMixer, TMapper, TSettings> : IPlayer
        where TDef : Def where TFrame : class where TMixer : class, new()
        where TMapper : class where TSettings : class
    {
        private sealed record Clip(int Priority, List<string> Jobs, float MinMood, float MaxMood,
            bool Stationary, int MinDelay, int MaxDelay, List<TFrame> Frames)
        {
            internal readonly bool Constant = Jobs.Contains("ConstantJob");
        }

        private readonly Dictionary<string, Clip[]> clips = new(StringComparer.Ordinal);
        private readonly ConditionalWeakTable<PawnRenderNode, Face> faces = new();
        private readonly TSettings settings = (TSettings)Master!.Assembly.GetType("FacialAnimation.FacialAnimationMod")!
            .GetField("Settings")!.GetValue(null)!;
        private readonly AccessTools.FieldRef<TSettings, bool> enabled =
            AccessTools.FieldRefAccess<TSettings, bool>("EnableAnimationsForAllPawns");
        private readonly AccessTools.FieldRef<TSettings, bool> others =
            AccessTools.FieldRefAccess<TSettings, bool>("EnableAnimationsForNonOfTheAbove");
        private readonly AccessTools.FieldRef<TFrame, Def> lid = AccessTools.FieldRefAccess<TFrame, Def>("lidShapeDef");
        private readonly Action<TMixer, TFrame> add = AccessTools.Method(typeof(TMixer), "Add", [typeof(TFrame)])
            .CreateDelegate<Action<TMixer, TFrame>>();
        private readonly Func<TMixer, TFrame> mix = typeof(TMixer).GetMethod("AccumResultFrameAndClear")!
            .CreateDelegate<Func<TMixer, TFrame>>();
        private readonly Action<TMapper, TFrame, bool> apply = typeof(TMapper).GetMethod("ApplyFrame")!
            .CreateDelegate<Action<TMapper, TFrame, bool>>();

        public Player()
        {
            var frames = typeof(TDef).GetMethod("GetSequentialAnimationFrames")!.CreateDelegate<Func<TDef, List<TFrame>>>();
            var duration = typeof(TDef).GetMethod("GetTotalDuration")!.CreateDelegate<Func<TDef, int>>();
            foreach (var race in DefDatabase<TDef>.AllDefsListForReading.GroupBy(d => Field<string>(d, "raceName") ?? ""))
            {
                var list = new List<Clip>();
                foreach (var def in race)
                {
                    // No inferred thoughts, injuries or pain from summary hit points.
                    if (Field<List<string>>(def, "targetThoughtDefs").Count != 0 ||
                        Field<float>(def, "targetPainMin") > 0 || Field<float>(def, "targetPainMax") < 1) continue;
                    var jobs = Field<List<string>>(def, "targetJobs");
                    if (!jobs.Any(j => j is "ConstantJob" or "LayDown" or "Wait_Downed" or "FleeAndCower" or
                        "Goto" or "Wait_Combat")) continue;
                    if (duration(def) <= 0) continue;
                    int min = Math.Max(0, Field<int>(def, "roopIntervalMin"));
                    list.Add(new Clip(Field<int>(def, "priority"), jobs, Field<float>(def, "targetMoodMin"),
                        Field<float>(def, "targetMoodMax"), Field<bool>(def, "applyWhenStandingOnly"),
                        min, Math.Max(min, Field<int>(def, "roopIntervalMax")), frames(def)));
                }
                clips[race.Key] = list.OrderBy(c => c.Priority).ToArray();
            }
            static T Field<T>(TDef def, string name) => (T)typeof(TDef).GetField(name)!.GetValue(def)!;
        }

        private sealed class Face(Pawn pawn, int id, Clip[] clips)
        {
            internal readonly TMixer Mixer = new();
            internal readonly TMapper Mapper = (TMapper)Activator.CreateInstance(typeof(TMapper), pawn)!;
            internal readonly Random Random = new(id);
            internal readonly long[] Starts = new long[clips.Length];
            internal readonly TFrame?[] Frames = new TFrame?[clips.Length];
            internal long LastTick = -1;
            internal Pose LastPose;
            internal TFrame? Current;
            internal int Remaining;
        }

        public void Draw(PawnRenderNode node, ReplicaClientManager.PuppetVisualState puppet)
        {
            var pawn = puppet.LocalPawn;
            if (!enabled(settings) || (!others(settings) && !pawn.IsColonist) ||
                (!clips.TryGetValue(pawn.def.defName, out var channels) && !clips.TryGetValue("", out channels)) ||
                channels.Length == 0) return;
            if (!faces.TryGetValue(node, out var face))
            {
                face = new Face(pawn, puppet.RemoteThingId, channels);
                faces.Add(node, face);
            }
            long tick = (long)ReplicaClientManager.VisualTicks;
            var pose = ReadPose(puppet);
            if (tick == face.LastTick && pose == face.LastPose) return;
            bool reset = face.LastTick < 0 || tick < face.LastTick;
            bool changed = reset;
            for (int i = 0; i < channels.Length; i++)
            {
                var c = channels[i];
                TFrame? frame = null;
                if ((c.Constant || c.Jobs.Contains(pose.Job)) && !(pose.Moving && c.Stationary) &&
                    pose.Mood >= c.MinMood && pose.Mood <= c.MaxMood)
                {
                    ref long start = ref face.Starts[i];
                    if (reset || (!c.Constant && pose.Job != face.LastPose.Job) ||
                        (c.MaxDelay > 0 && tick - start >= c.Frames.Count))
                        start = tick + face.Random.Next(c.MinDelay, c.MaxDelay);
                    if (tick >= start) frame = c.Frames[(int)((tick - start) % c.Frames.Count)];
                }
                if (ReferenceEquals(face.Frames[i], frame)) continue;
                face.Frames[i] = frame;
                changed = true;
            }
            // FA interpolates 40% of the remaining offset per application.
            // After 16 passes less than 0.03% remains, so let idle faces rest.
            if (changed || pose != face.LastPose) face.Remaining = 16;
            face.LastTick = tick;
            face.LastPose = pose;
            if (changed)
            {
                foreach (var frame in face.Frames)
                    if (frame != null) add(face.Mixer, frame);
                face.Current = mix(face.Mixer);
            }
            // The original mapper lerps offsets on each update. Never synthesize
            // a missing eyelid shape or replace the pawn's own face graphics.
            if (face.Remaining > 0 && face.Current != null && lid(face.Current) != null)
            {
                face.Remaining--;
                apply(face.Mapper, face.Current, pose.Mood >= .2f && (puppet.Flags & 2) == 0 &&
                    pose.Job != "LayDown");
            }
        }
    }
}
