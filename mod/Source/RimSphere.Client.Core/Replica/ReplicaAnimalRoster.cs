using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

public static partial class ReplicaClientManager
{
    // A purchase or a tame can change membership without firing SpawnSetup.
    // Use the same source as MainTabWindow_Animals, regardless of camera position.
    internal static void AppendAnimalRoster(Map map, List<MapDeltaEvent> events)
    {
        try
        {
            var rows = new List<ReplicaAnimalEntry>();
            foreach (var p in map.mapPawns.ColonyAnimals)
            {
                if (p.Dead || p.thingIDNumber <= 0 || p.kindDef == null) continue;
                var cell = p.PositionHeld;
                var name = (p.Name as NameSingle)?.Name ?? p.Name?.ToStringShort ?? "";
                rows.Add(new(p.thingIDNumber, p.kindDef.defName, (byte)p.gender, cell.x, cell.z,
                    !p.Spawned, name.Length > 256 ? name[..256] : name,
                    Math.Max(0L, p.ageTracker?.AgeBiologicalTicks ?? 0L), p.Name is NameSingle { Numerical: true }));
            }
            ReplicaAnimalEntry.Append(events, rows);
        }
        catch (Exception e) { Log.WarningOnce($"[RimSphere] 动物名册采集失败，保留上一份：{e.Message}", 513972); }
    }

    private static void ApplyAnimalRoster(Map map, List<MapDeltaEvent> events)
    {
        if (!CurrentReplica(map)) return;
        try
        {
            var roster = ReplicaAnimalEntry.Decode(events);
            bool tableChanged = false;
            var current = new HashSet<int>();
            foreach (var row in roster)
            {
                if (!row.Held && !new IntVec3(row.X, 0, row.Z).InBounds(map)) return;
                current.Add(row.Id);
            }
            // No partial updates. A healthy animal released into the wild may no
            // longer have any health/profile row at all. Do not erase the pawn.
            foreach (var pet in map.mapPawns.SpawnedColonyAnimals.ToArray())
            {
                if (!TryGetPuppetState(pet, out var puppet) || current.Contains(puppet.RemoteThingId)) continue;
                ReplicaPawnSync.ForgetAnimal(pet, puppet.RemoteThingId);
                ReplicaHostility.ApplyPawnFaction(map, pet, null);
            }
            foreach (var row in roster)
            {
                try { ApplyAnimalRow(map, row, ref tableChanged); }
                catch (Exception ex)
                {
                    Log.WarningOnce($"[RimSphere] 镜像动物 {row.Id} 登记异常，将单独重试：{ex}", 513974 ^ row.Id);
                }
            }
            ReplicaHeldAnimals.Apply(map, roster);
            if (tableChanged && Find.CurrentMap == map && Find.UIRoot is UIRoot_Play)
                MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged();
        }
        catch (Exception e) { Log.WarningOnce($"[RimSphere] 动物名册核对失败，将重试：{e}", 513973); }
    }

    // Restore ownership and training against the current roster.
    private static void ApplyAnimalRow(Map map, ReplicaAnimalEntry row, ref bool tableChanged)
    {
        if (row.Held)
        {
            PendingPawns.Remove(row.Id);
            if (PuppetsByRemoteId.TryGetValue(row.Id, out var old) && old.LocalPawn.IsAnimal && old.LocalPawn.Map == map)
                ApplyDeltaEvent(map, new() { Kind = MapDeltaEventKind.PawnDespawned, ThingId = row.Id });
            return;
        }
        if (PendingPawns.ContainsKey(row.Id)) return;
        var kind = DefDatabase<PawnKindDef>.GetNamedSilentFail(row.Kind);
        if (kind?.race?.race?.Animal != true) return;
        if (PuppetsByRemoteId.TryGetValue(row.Id, out var existing))
        {
            var pet = existing.LocalPawn;
            if (pet.def != kind.race || pet.Dead) return;
            if (pet.Spawned)
            {
                if (pet.Map != map) return;
                if (pet.Faction != Faction.OfPlayer)
                    ReplicaHostility.ApplyPawnFaction(map, pet, Faction.OfPlayer);
                // The full gear/health page is capped at 512 rows. The
                // animal tab still needs stable identity and sorting.
                if ((byte)pet.gender != row.Gender)
                {
                    pet.gender = (Gender)row.Gender;
                    tableChanged = true;
                }
                if (pet.Name is not NameTriple &&
                    (((pet.Name as NameSingle)?.Name ?? "") != row.Name ||
                     pet.Name is NameSingle named && named.Numerical != row.Numerical))
                {
                    pet.Name = row.Name.Length == 0 ? null : new NameSingle(row.Name, row.Numerical);
                    existing.DisplayName = pet.LabelShortCap;
                    tableChanged = true;
                }
                if (pet.ageTracker is { } age && age.AgeBiologicalTicks != row.AgeTicks)
                {
                    var stage = age.CurLifeStageIndex;
                    int years = age.AgeBiologicalYears;
                    age.AgeBiologicalTicks = row.AgeTicks;
                    tableChanged |= stage != age.CurLifeStageIndex || years != age.AgeBiologicalYears;
                }
                tableChanged |= ReplicaPawnRegistration.EnsureAnimalRegistered(map, pet);
                return;
            }
            if (!pet.Destroyed && pet.ParentHolder != null) return;
            PuppetsByRemoteId.Remove(row.Id);
            PuppetsByLocalPawn.Remove(pet);
            LocalToRemoteId.Remove(pet);
            RemoteIdToLocal.Remove(row.Id);
        }
        if (RemoteIdToLocal.ContainsKey(row.Id)) return;
        // Reuse the normal budgeted creation path. Its Bind callback
        // applies the latest profile, including current bonds and training.
        var arrival = new Arrival(new MapDeltaEvent
        {
            Kind = MapDeltaEventKind.PawnSpawned, ThingId = row.Id, DefName = row.Kind,
            StuffDefName = kind.race.defName, IntValue = row.Gender, Label = row.Name,
            CellX = (ushort)row.X, CellZ = (ushort)row.Z,
            Flags = ReplicaHostilityFlags.PackSpawn(1, false)
        });
        PendingPawns.Add(row.Id, arrival);
        Arrivals.Enqueue(arrival);
    }
}
