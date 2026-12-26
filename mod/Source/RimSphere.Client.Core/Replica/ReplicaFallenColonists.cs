using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

// A real Corpse on the isolated guest map lets the game's own renderer, selector
// and colonist bar agree on the same pawn. Never run Kill or death notifications.
internal static class ReplicaFallenColonists
{
    private static readonly Dictionary<int, (Pawn Pawn, long Time)> RecentlyRemoved = new();
    private static readonly Dictionary<int, (Corpse Body, int PawnId)> Bodies = new();
    private static readonly Dictionary<Corpse, int> RemoteIds = new(ReferenceEqualityComparer.Instance);
    // A generated shell has no authoritative memories, family, skills, genes or
    // combat history. Never show those randomly generated tabs to the guest.
    private static readonly Dictionary<Corpse, bool> Rebuilt = new(ReferenceEqualityComparer.Instance);

    [HarmonyPatch(typeof(Thing), nameof(Thing.GetInspectTabs))]
    private static class InspectedBodyTabs
    {
        private static void Postfix(Thing __instance, ref IEnumerable<InspectTabBase> __result)
        {
            if (__instance is not Corpse corpse || !Rebuilt.TryGetValue(corpse, out bool hasContents)) return;
            __result = hasContents && __result != null
                ? __result.Where(tab => tab is ITab_Pawn_Health or ITab_Pawn_Gear)
                : Enumerable.Empty<InspectTabBase>();
        }
    }

    internal static bool HasNativeCorpse(int id) => Bodies.TryGetValue(id, out var entry) && entry.Body.Spawned;
    internal static bool ContainsPawn(int id) => Bodies.Values.Any(entry => entry.PawnId == id && entry.Body.Spawned);

    internal static bool Resolve(int id, out Thing thing)
    {
        thing = Bodies.TryGetValue(id, out var entry) ? entry.Body : null!;
        return thing?.Spawned == true;
    }

    internal static bool TryGetId(Corpse body, out int id) => RemoteIds.TryGetValue(body, out id);

    internal static void Clear()
    {
        RecentlyRemoved.Clear();
        Bodies.Clear();
        RemoteIds.Clear();
        Rebuilt.Clear();
    }

    // Pawn despawns also occur for transport and map exits. Keep the existing appearance
    // briefly, but only a confirmed corpse on the host may make a dead portrait appear.
    internal static bool Remember(Map map, Pawn pawn, int id)
    {
        if (!ReplicaClientManager.ShouldIsolatePureCoopReplica || !ReplicaClientManager.CurrentReplica(map) ||
            pawn.Map != map || pawn.Destroyed) return false;
        pawn.DeSpawn();
        if (pawn.Spawned) return false;
        KeepDetached(id, pawn);
        TravelPortraits.LeftMap(id);
        return true;
    }

    internal static void KeepDetached(int id, Pawn pawn)
    {
        if (RecentlyRemoved.Count >= 128)
            RecentlyRemoved.Remove(RecentlyRemoved.MinBy(p => p.Value.Time).Key);
        RecentlyRemoved[id] = (pawn, Environment.TickCount64);
    }

    // Despawns may arrive just before the passenger list or just after it.
    // A real corpse still owns its pawn and cannot be taken by this path.
    internal static Pawn? TakePassenger(int id, string race)
    {
        if (!RecentlyRemoved.TryGetValue(id, out var saved) || Environment.TickCount64 - saved.Time > 30000 ||
            saved.Pawn is not { Dead: false, Destroyed: false, Spawned: false, ParentHolder: null } pawn ||
            pawn.Faction != Faction.OfPlayer || pawn.def.defName != race) return null;
        RecentlyRemoved.Remove(id);
        return pawn;
    }

    internal static void Sync(Map map, IReadOnlyDictionary<int, ReplicaCargo.Row> rows, IntVec3? requestedCell = null)
    {
        if (!ReplicaClientManager.ShouldIsolatePureCoopReplica || !ReplicaClientManager.CurrentReplica(map)) return;
        long now = Environment.TickCount64;
        foreach (var id in RecentlyRemoved.Where(x => now - x.Value.Time > 30000).Select(x => x.Key).ToArray())
            RecentlyRemoved.Remove(id);

        foreach (var (id, entry) in Bodies.ToArray())
        {
            if (rows.TryGetValue(id, out var row) && row.Corpse is { } saved &&
                saved.PawnId == entry.PawnId && entry.Body.Map == map && entry.Body.def.defName == row.DefName &&
                !new IntVec3(row.X, 0, row.Z).Fogged(map) &&
                !ReplicaClientManager.TryResolveRemoteThing(entry.PawnId, out _)) continue;
            Bodies.Remove(id);
            RemoteIds.Remove(entry.Body);
            Rebuilt.Remove(entry.Body);
            // No Destroy: that would add the dead pawn to the visitor's world pawn list.
            if (entry.Body.Map == map) entry.Body.DeSpawn();
        }

        int requested = 0;
        foreach (var row in rows.Values)
        {
            if (row.Type != ReplicaCargo.Kind.Corpse || row.Corpse is not { } look ||
                row.Id == look.PawnId || ReplicaClientManager.TryResolveRemoteThing(look.PawnId, out _)) continue;
            // Map generation can leave hundreds of skeletons. Give these a real
            // body on first selection instead of generating them all at login.
            if (!look.Colonist && !Bodies.ContainsKey(row.Id) && !RecentlyRemoved.ContainsKey(look.PawnId) &&
                (requestedCell is not { } at || row.X != at.x || row.Z != at.z || requested++ >= 8)) continue;
            var cell = new IntVec3(row.X, 0, row.Z);
            if (!cell.InBounds(map) || cell.Fogged(map)) continue;
            try
            {
                if (!Bodies.TryGetValue(row.Id, out var entry))
                {
                    if (ReplicaClientManager.TryResolveRemoteThing(row.Id, out _)) continue;
                    var body = Create(map, cell, row, look);
                    if (body == null) continue;
                    entry = (body, look.PawnId);
                    Bodies.Add(row.Id, entry);
                    RemoteIds.Add(body, row.Id);
                    Find.ColonistBar?.MarkColonistsDirty();
                }
                if (entry.Body.Position != cell) entry.Body.Position = cell;
                ReplicaForbidState.Apply(entry.Body, row.Forbidden);
                if (row.HitPoints > 0 && entry.Body.def.useHitPoints && entry.Body.HitPoints != row.HitPoints)
                    entry.Body.HitPoints = row.HitPoints;
                if (row.Native is { DeathTick: >= 0 } time) entry.Body.timeOfDeath = time.DeathTick;
                SetStage(entry.Body, look, row.Native);
                if (row.Native?.Body is { } contents)
                    ReplicaPawnSync.ApplyCorpseContents(entry.Body.InnerPawn, contents);
                if (Rebuilt.ContainsKey(entry.Body)) Rebuilt[entry.Body] = row.Native?.Body != null;
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 遗体显示失败，保留备用外观。{ex.Message}", unchecked(408250 + row.Id));
            }
        }
    }

    private static Corpse? Create(Map map, IntVec3 cell, ReplicaCargo.Row row, ReplicaCargo.CorpseLook look)
    {
        var kind = DefDatabase<PawnKindDef>.GetNamedSilentFail(look.KindDef);
        var race = DefDatabase<ThingDef>.GetNamedSilentFail(row.IconDef);
        if (race?.race == null || (look.Colonist && !race.race.Humanlike) ||
            race.race.corpseDef?.defName != row.DefName ||
            !typeof(Corpse).IsAssignableFrom(race.race.corpseDef.thingClass)) return null;

        Pawn pawn;
        bool generated = false;
        if (RecentlyRemoved.Remove(look.PawnId, out var existing) && existing.Pawn.def == race &&
            !existing.Pawn.Destroyed && !existing.Pawn.Spawned && existing.Pawn.ParentHolder == null)
            pawn = existing.Pawn;
        else
        {
            // Joining after a death: never assign an enemy, animal or old
            // skeleton to the player's faction. No new relationships or gear.
            if (kind?.race != race || (!look.Colonist && row.Native?.Body == null)) return null;
            generated = true;
            pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, look.Colonist ? Faction.OfPlayer : null,
                PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false,
                fixedGender: look.Gender is 1 or 2 ? (Gender)look.Gender : null,
                allowFood: false, allowAddictions: false, forceNoGear: true));
            if (pawn.def != race || pawn.Spawned || pawn.Destroyed) return null;
            pawn.apparel?.DestroyAll();
            pawn.equipment?.DestroyAllEquipment();
            // Corpse.SpawnSetup notifies every current hediff. Discard generated
            // ones before spawning and attach only host conditions afterwards.
            pawn.health.hediffSet.hediffs.Clear();
            pawn.health.hediffSet.DirtyCache();
            if (pawn.story != null)
            {
                if (DefDatabase<HairDef>.GetNamedSilentFail(look.HairDef) is { } hair) pawn.story.hairDef = hair;
                if (DefDatabase<HeadTypeDef>.GetNamedSilentFail(look.HeadTypeDef) is { } head) pawn.story.headType = head;
                if (DefDatabase<BodyTypeDef>.GetNamedSilentFail(look.BodyTypeDef) is { } bodyType) pawn.story.bodyType = bodyType;
                if (look.HairColorRgba != 0) pawn.story.HairColor = ColorOf(look.HairColorRgba);
                if (look.SkinColorRgba != 0) pawn.story.skinColorOverride = ColorOf(look.SkinColorRgba);
            }
        }
        if (pawn.IsColonist != look.Colonist) return null;
        if (!string.IsNullOrWhiteSpace(look.Name)) pawn.Name = new NameSingle(look.Name);
        if (row.Native is { AgeTicks: >= 0 } age) pawn.ageTracker.AgeBiologicalTicks = age.AgeTicks;
        if (look.Colonist)
        {
            pawn.playerSettings ??= new Pawn_PlayerSettings(pawn);
            pawn.playerSettings.displayOrder = look.DisplayOrder;
        }
        if (!pawn.Dead) pawn.health.SetDead();
        var corpse = (Corpse)ThingMaker.MakeThing(race.race.corpseDef);
        corpse.InnerPawn = pawn;
        if (corpse.InnerPawn != pawn) return null;
        try
        {
            corpse.Position = cell;
            corpse.SpawnSetup(map, respawningAfterLoad: true);
            if (!corpse.Spawned || corpse.Map != map) return null;
            pawn.Rotation = new Rot4(look.Facing);
            pawn.Drawer?.renderer?.SetAllGraphicsDirty();
            PortraitsCache.SetDirty(pawn);
            if (generated) Rebuilt.Add(corpse, false);
            return corpse;
        }
        catch
        {
            if (corpse.Map == map) corpse.DeSpawn();
            throw;
        }
    }

    private static Color ColorOf(uint c) => new((c >> 24) / 255f, ((c >> 16) & 255) / 255f,
        ((c >> 8) & 255) / 255f, (c & 255) / 255f);

    private static void SetStage(Corpse body, ReplicaCargo.CorpseLook look, ReplicaCargo.NativeInfo? native)
    {
        if (body.TryGetComp<CompRottable>() is not { } rot) return;
        RotStage old = rot.Stage;
        if (native is { RotProgress: >= 0 }) rot.RotProgress = native.RotProgress;
        if (old == rot.Stage && (byte)old == look.RotStage) return;
        if ((byte)rot.Stage != look.RotStage)
            rot.RotProgress = (RotStage)look.RotStage switch
            {
                RotStage.Rotting => rot.PropsRot.TicksToRotStart,
                RotStage.Dessicated => rot.PropsRot.TicksToDessicated,
                _ => 0
            };
        body.InnerPawn.Drawer?.renderer?.SetAllGraphicsDirty();
        PortraitsCache.SetDirty(body.InnerPawn);
        Find.ColonistBar?.MarkColonistsDirty();
    }
}
