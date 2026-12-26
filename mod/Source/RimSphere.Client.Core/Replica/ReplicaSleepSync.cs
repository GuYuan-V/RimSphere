using System.Reflection;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

internal static class ReplicaSleepSync
{
    private static readonly AccessTools.FieldRef<Pawn_Ownership, Building_Bed?> OwnedBed =
        AccessTools.FieldRefAccess<Pawn_Ownership, Building_Bed?>("intOwnedBed");
    private static readonly AccessTools.FieldRef<Building_Bed, bool> Medical =
        AccessTools.FieldRefAccess<Building_Bed, bool>("medicalInt");
    private static readonly AccessTools.FieldRef<Building_Bed, BedOwnerType> OwnerType =
        AccessTools.FieldRefAccess<Building_Bed, BedOwnerType>("forOwnerType");

    private readonly record struct Rest(ReplicaSleeper Info, Building_Bed? Bed);

    // Publish a complete set of lookups at once. Parallel pawn render workers
    // must not enumerate a dictionary while the main thread is rebuilding it.
    private sealed class View(Map map, ReplicaSleep state)
    {
        public readonly Map Map = map;
        public readonly ReplicaSleep State = state;
        public readonly Dictionary<Pawn, Rest> Resting = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<(Building_Bed Bed, int Slot), Pawn> Occupants = new();
        public readonly Dictionary<Building_Bed, ReplicaBed> Beds = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<Pawn, Building_Bed> Claims = new(ReferenceEqualityComparer.Instance);
    }

    private static volatile View? current;

    public static ReplicaSleep Capture(Map map)
    {
        var result = new ReplicaSleep();
        if (ReplicaClientManager.IsReplicaMap(map)) return result;
        foreach (Thing thing in map.listerThings.ThingsInGroup(ThingRequestGroup.Bed))
        {
            if (thing is not Building_Bed bed || !bed.Spawned) continue;
            try
            {
                var owners = new List<ReplicaBedOwner>();
                if (!bed.Medical && bed.CompAssignableToPawn is { } assignments)
                    foreach (Pawn p in assignments.AssignedPawnsForReading)
                    {
                        if (p == null || p.Destroyed) continue;
                        owners.Add(new ReplicaBedOwner(p.thingIDNumber, p.LabelShort ?? string.Empty));
                        if (owners.Count == ReplicaSleep.MaxOwners) break;
                    }
                result.Beds.Add(new ReplicaBed(bed.thingIDNumber, (byte)bed.ForOwnerType, bed.Medical, owners));
                if (result.Beds.Count == ReplicaSleep.MaxEntries) break;
            }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 无法读取床位：{ex}", 308201); }
        }
        foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
        {
            try
            {
                var posture = p.GetPosture();
                bool asleep = p.jobs?.curDriver?.asleep == true;
                if (!posture.Laying() && !asleep) continue;
                Building_Bed? bed = p.CurrentBed(out int? slot);
                var facing = posture.Laying() ? p.Drawer.renderer.LayingFacing() : p.Rotation;
                result.Sleepers.Add(new ReplicaSleeper(p.thingIDNumber, bed?.thingIDNumber ?? 0, slot ?? -1,
                    (byte)posture, facing.IsValid ? facing.AsByte : p.Rotation.AsByte, asleep, p.Awake()));
                if (result.Sleepers.Count == ReplicaSleep.MaxEntries) break;
            }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 无法读取卧姿：{ex}", 308202); }
        }
        return result;
    }

    private static T? Resolve<T>(Map map, int id) where T : Thing =>
        id > 0 && ReplicaClientManager.TryResolveRemoteThing(id, out var thing) &&
        thing is T match && match.Spawned && match.Map == map ? match : null;

    public static void Apply(Map map, ReplicaSleep? state)
    {
        if (state == null || map.Disposed || !ReplicaClientManager.IsReplicaMap(map) ||
            !ReferenceEquals(map.Parent, ReplicaClientManager.ActiveParent)) return;
        var next = new View(map, state);
        foreach (var row in state.Beds)
        {
            var bed = Resolve<Building_Bed>(map, row.BedId);
            if (bed == null) continue;
            next.Beds[bed] = row;
            if (row.Medical) continue;
            foreach (var owner in row.Owners)
                if (Resolve<Pawn>(map, owner.PawnId) is { } pawn)
                    next.Claims[pawn] = bed;
        }
        foreach (var row in state.Sleepers)
        {
            var pawn = Resolve<Pawn>(map, row.PawnId);
            if (pawn == null) continue;
            var bed = Resolve<Building_Bed>(map, row.BedId);
            if (bed != null && row.Slot >= 0 && row.Slot < bed.SleepingSlotsCount)
                next.Occupants[(bed, row.Slot)] = pawn;
            next.Resting[pawn] = new Rest(row, bed);
        }
        var old = current;
        current = next;
        UpdateAssignments(old, next);
    }

    // During the first snapshot the readout arrives before both pawns and beds.
    public static void OnBuilt(Map map)
    {
        if (current is { } view && view.Map == map) Apply(map, view.State);
    }

    public static void Clear()
    {
        ReplicaVisualEffects.Clear();
        var old = current;
        current = null;
        UpdateAssignments(old, null);
    }

    private static void UpdateAssignments(View? old, View? next)
    {
        // Bypass ClaimBed, Medical and ForOwnerType setters: they evict other
        // owners, alter thoughts and can change whole rooms in a running game.
        if (old != null)
        {
            foreach (var (pawn, bed) in old.Claims)
                if (pawn.ownership != null && OwnedBed(pawn.ownership) == bed &&
                    (next == null || next.Claims.GetValueOrDefault(pawn) != bed))
                    OwnedBed(pawn.ownership) = null;
            foreach (var bed in old.Beds.Keys)
                if (bed.Spawned && bed.Map == old.Map && next?.Beds.ContainsKey(bed) != true)
                    bed.CompAssignableToPawn?.AssignedPawnsForReading.Clear();
        }
        if (next == null) return;
        foreach (var (pawn, bed) in next.Claims)
            if (pawn.ownership != null) OwnedBed(pawn.ownership) = bed;
        foreach (var (bed, row) in next.Beds)
        {
            bool changed = bed.Medical != row.Medical || (byte)bed.ForOwnerType != row.OwnerType;
            Medical(bed) = row.Medical;
            OwnerType(bed) = (BedOwnerType)row.OwnerType;
            if (bed.CompAssignableToPawn?.AssignedPawnsForReading is { } owners)
            {
                owners.Clear();
                if (!row.Medical)
                    foreach (var owner in row.Owners)
                        if (Resolve<Pawn>(next.Map, owner.PawnId) is { } pawn &&
                            next.Claims.GetValueOrDefault(pawn) == bed && !owners.Contains(pawn))
                            owners.Add(pawn);
            }
            if (changed && next.Map.mapDrawer != null)
            {
                bed.Notify_ColorChanged();
                next.Map.mapDrawer.MapMeshDirty(bed.Position, MapMeshFlagDefOf.Things);
            }
        }
    }

    private static bool TryRest(Pawn pawn, out Rest rest)
    {
        rest = default;
        var view = current;
        return view != null && pawn != null && view.Resting.TryGetValue(pawn, out rest) &&
            pawn.Spawned && pawn.Map == view.Map;
    }

    internal static bool IsAsleep(Pawn pawn) => TryRest(pawn, out var rest) && rest.Info.Asleep;

    // Vanilla CurrentBed and GetCurOccupant require a real CurJob. The frozen
    // replica has no job driver. Supply only the answers used by rendering/UI.
    [HarmonyPatch(typeof(PawnUtility), nameof(PawnUtility.GetPosture))]
    private static class Posture
    {
        public static bool Prefix(Pawn __0, ref PawnPosture __result)
        {
            if (!TryRest(__0, out var rest)) return true;
            __result = (PawnPosture)rest.Info.Posture;
            return false;
        }
    }

    [HarmonyPatch]
    private static class CurrentBed
    {
        public static MethodBase TargetMethod() => AccessTools.Method(typeof(RestUtility),
            nameof(RestUtility.CurrentBed), new[] { typeof(Pawn), typeof(int?).MakeByRefType() });

        public static bool Prefix(Pawn __0, ref int? __1, ref Building_Bed? __result)
        {
            if (!TryRest(__0, out var rest)) return true;
            __result = rest.Bed is { Spawned: true } bed && bed.Map == __0.Map ? bed : null;
            __1 = __result != null && rest.Info.Slot >= 0 ? rest.Info.Slot : null;
            return false;
        }
    }

    [HarmonyPatch(typeof(Building_Bed), nameof(Building_Bed.GetCurOccupant))]
    private static class Occupant
    {
        public static bool Prefix(Building_Bed __instance, int __0, ref Pawn? __result)
        {
            var view = current;
            if (view == null || !view.Occupants.TryGetValue((__instance, __0), out var pawn)) return true;
            __result = pawn.Spawned && pawn.Map == view.Map && __instance.Map == view.Map ? pawn : null;
            return false;
        }
    }

    [HarmonyPatch(typeof(RestUtility), nameof(RestUtility.Awake))]
    private static class Awake
    {
        public static bool Prefix(Pawn __0, ref bool __result)
        {
            if (!TryRest(__0, out var rest)) return true;
            __result = rest.Info.Awake;
            return false;
        }
    }

    [HarmonyPatch(typeof(PawnRenderer), nameof(PawnRenderer.LayingFacing))]
    private static class LayingFacing
    {
        public static bool Prefix(Pawn ___pawn, ref Rot4 __result)
        {
            if (!TryRest(___pawn, out var rest)) return true;
            __result = new Rot4(rest.Info.Facing);
            return false;
        }
    }

    // If an owner is away in a caravan, there is no local Pawn to bind. Show
    // only their label instead of manufacturing a pawn or displaying 'Unowned'.
    [HarmonyPatch(typeof(Building_Bed), nameof(Building_Bed.DrawGUIOverlay))]
    private static class BedLabel
    {
        public static bool Prefix(Building_Bed __instance)
        {
            var view = current;
            if (view == null || !view.Beds.TryGetValue(__instance, out var bed) || bed.Medical ||
                __instance.CompAssignableToPawn is not { } comp || bed.Owners.Count <= comp.AssignedPawnsForReading.Count ||
                !comp.PlayerCanSeeAssignments || Find.CameraDriver.CurrentZoom != CameraZoomRange.Closest) return true;
            var labels = bed.Owners.Where(o => Resolve<Pawn>(view.Map, o.PawnId)?.CurrentBed() != __instance)
                .Select(o => o.Label);
            GenMapUI.DrawThingLabel(__instance, string.Join("、", labels), GenMapUI.DefaultThingLabelColor);
            return false;
        }
    }

    // Toils_LayDown normally creates SleepZ flecks in the tick loop. On a frozen
    // map those flecks never expire. Draw the native texture using the host clock.
    [HarmonyPatch(typeof(PawnUIOverlay), nameof(PawnUIOverlay.DrawPawnGUIOverlay))]
    private static class SleepIcon
    {
        private static Texture2D? icon;
        public static void Postfix(Pawn ___pawn)
        {
            if (!TryRest(___pawn, out var rest) || !rest.Info.Asleep ||
                Event.current?.type != EventType.Repaint || ___pawn.RaceProps.IsMechanoid ||
                ___pawn.Position.Fogged(___pawn.Map) || Find.ScreenshotModeHandler.Active ||
                Find.CameraDriver.CurrentZoom > CameraZoomRange.Middle) return;
            icon ??= ContentFinder<Texture2D>.Get("Things/Mote/SleepZ", false);
            if (icon == null) return;
            double ticks = ReplicaClientManager.ShouldIsolatePureCoopReplica
                ? ReplicaClientManager.VisualTicks : Find.TickManager.TicksGame;
            float age = (float)((ticks + rest.Info.PawnId % 100) % 100 / 60d);
            Vector2 origin = GenMapUI.LabelDrawPosFor(___pawn, 0.35f);
            float cell = Verse.UI.CurUICellSize();
            var (speed, scale) = ___pawn.DevelopmentalStage switch
            {
                DevelopmentalStage.Newborn or DevelopmentalStage.Baby => (0.25f, 0.5f),
                DevelopmentalStage.Child => (0.33f, 0.75f),
                _ => (0.42f, 1f)
            };
            float size = Math.Clamp(cell * 0.7f * scale, 8f, 56f);
            Color old = GUI.color;
            try
            {
                // SleepZ lasts 2.98 seconds and a new icon starts every 100
                // ticks. The previous one is often still fading out.
                for (; age < 2.98f; age += 100f / 60f)
                {
                    float alpha = Mathf.Clamp01(Math.Min(age / 0.08f, (2.98f - age) / 1.5f));
                    float drift = age * speed * 0.707107f * cell;
                    GUI.color = new Color(1f, 1f, 1f, alpha * old.a);
                    GUI.DrawTexture(new Rect(origin.x + cell * 0.35f + drift - size / 2,
                        origin.y - drift - size / 2, size, size), icon);
                }
            }
            finally { GUI.color = old; }
        }
    }
}
