using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaPawnSync
{
    private sealed class AnimalState(int masterId, byte flags, (int Id, int Since)[] bonds)
    {
        public readonly int MasterId = masterId;
        public int HandlerId;
        public readonly (int Id, int Since)[] Bonds = bonds;
        public bool FollowDrafted = (flags & 1) != 0;
        public bool FollowFieldwork = (flags & 2) != 0;
        public AwayContacts? Away;

        public bool References(int id)
        {
            if (MasterId == id || HandlerId == id) return true;
            foreach (var bond in Bonds)
                if (bond.Id == id) return true;
            return false;
        }
    }

    // Optional end of the length-delimited animal profile. The master is an
    // assignment, independent of the (possibly multiple) bonded colonists.
    private static void WriteAnimalState(BinaryPackWriter w, Pawn p)
    {
        var settings = p.playerSettings;
        w.WriteByte(0xA1);
        w.WriteVarInt32(settings?.Master?.thingIDNumber ?? 0);
        // The vanilla Odyssey switches default to on. Encode only "off" so
        // profiles written before these bits existed keep the native default.
        w.WriteByte((byte)((settings?.followDrafted == true ? 1 : 0) | (settings?.followFieldwork == true ? 2 : 0) |
            (settings?.animalDig == false ? 4 : 0) | (settings?.animalForage == false ? 8 : 0)));
        var bonds = p.relations?.DirectRelations.Where(r => r.def == PawnRelationDefOf.Bond &&
            r.otherPawn is { Spawned: true } other && other.Map == p.Map && other.RaceProps.Humanlike)
            .Take(64).ToList() ?? [];
        w.WriteList(bonds, static (b, r) =>
        {
            b.WriteVarInt32(r.otherPawn.thingIDNumber);
            b.WriteVarInt32(r.startTicks);
        });
        WriteAwayContacts(w, p, settings?.Master);
        if (ThemedHandler.Read(p) is { Spawned: true, Dead: false } handler && handler.Map == p.Map)
        {
            w.WriteByte(0xA3);
            w.WriteVarInt32(handler.thingIDNumber);
        }
    }

    private static void ReadAnimalState(Binding binding, ref BinaryPackReader r)
    {
        if (r.ReadByte() != 0xA1) return;
        int masterId = r.ReadVarInt32();
        byte flags = r.ReadByte();
        var bonds = new (int Id, int Since)[Count(ref r, 64)];
        for (int i = 0; i < bonds.Length; i++)
            bonds[i] = (r.ReadVarInt32(), r.ReadVarInt32());
        var state = new AnimalState(masterId, flags, bonds);
        int tag = r.Remaining > 0 ? r.ReadByte() : -1;
        if (tag == 0xA2)
        {
            state.Away = ReadAwayContacts(ref r);
            tag = r.Remaining > 0 ? r.ReadByte() : -1;
        }
        if (tag == 0xA3) state.HandlerId = r.ReadVarInt32();
        if (binding.Animal?.Away?.MasterSort != state.Away?.MasterSort ||
            binding.Animal?.Away?.Icon != state.Away?.Icon)
            animalTableDirty = true;
        binding.Animal = state;
        binding.Pawn.playerSettings.followDrafted = state.FollowDrafted;
        binding.Pawn.playerSettings.followFieldwork = state.FollowFieldwork;
        if (ModsConfig.OdysseyActive)
        {
            binding.Pawn.playerSettings.animalDig = (flags & 4) == 0;
            binding.Pawn.playerSettings.animalForage = (flags & 8) == 0;
        }
    }

    private static class AnimalFields
    {
        internal static readonly AccessTools.FieldRef<Pawn_PlayerSettings, Pawn?> Master =
            AccessTools.FieldRefAccess<Pawn_PlayerSettings, Pawn?>("master");
        internal static readonly AccessTools.FieldRef<Pawn_RelationsTracker, HashSet<Pawn>> Incoming =
            AccessTools.FieldRefAccess<Pawn_RelationsTracker, HashSet<Pawn>>("pawnsWithDirectRelationsWithMe");
    }

    // Row order and spawn order are independent. Retry when either endpoint is
    // bound. Never look up a local home colonist by a coincident thing ID.
    private static Pawn? AnimalContact(Map map, int id) =>
        id > 0 && ReplicaClientManager.TryResolveRemoteThing(id, out var thing) &&
        thing is Pawn { Spawned: true, Dead: false } p && p.Map == map && p.RaceProps.Humanlike &&
        ReplicaClientManager.TryGetPuppetState(p, out var puppet) && puppet.RemoteThingId == id ? p : null;

    private static bool animalTableDirty;

    private static void ResolveAnimalLinks(Map map, int arrivingId = 0)
    {
        foreach (var b in Bindings.Values)
        {
            if (b.Animal is not { } state || (arrivingId != 0 && b.Id != arrivingId && !state.References(arrivingId)))
                continue;
            Pawn pet = b.Pawn;
            if (!pet.Spawned || pet.Map != map || pet.playerSettings == null) continue;
            // Bypass the job-interrupting setter and relation workers. Only
            // the host should change jobs, trigger thoughts or notify hediffs.
            // The old on-map pawn may linger for a few frames after departure.
            var master = state.Away?.HasAwayMaster == true ? null : AnimalContact(map, state.MasterId);
            if (AnimalFields.Master(pet.playerSettings) != master) animalTableDirty = true;
            AnimalFields.Master(pet.playerSettings) = master;
            ThemedHandler.Restore(pet, AnimalContact(map, state.HandlerId));
            RemoveOldBonds(pet, state);
            foreach (var bond in state.Bonds)
            {
                if (AnimalContact(map, bond.Id) is not { } other) continue;
                pet.relations ??= new Pawn_RelationsTracker(pet);
                other.relations ??= new Pawn_RelationsTracker(other);
                AddBondSide(pet, other, bond.Since);
                AddBondSide(other, pet, bond.Since);
            }
        }
        if (animalTableDirty)
        {
            animalTableDirty = false;
            if (Find.CurrentMap == map && Find.UIRoot is UIRoot_Play)
                MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged();
        }
    }

    private static void ClearAnimalLinks(Binding b)
    {
        b.Animal = null;
        ThemedHandler.Restore(b.Pawn, null);
        if (b.Pawn.playerSettings != null) AnimalFields.Master(b.Pawn.playerSettings) = null;
        RemoveOldBonds(b.Pawn, null);
    }

    private static void AddBondSide(Pawn source, Pawn target, int since)
    {
        var relations = source.relations.DirectRelations;
        int i = relations.FindIndex(r => r.def == PawnRelationDefOf.Bond && r.otherPawn == target);
        if (i < 0) relations.Add(new DirectPawnRelation(PawnRelationDefOf.Bond, target, since));
        else relations[i].startTicks = since;
        AnimalFields.Incoming(target.relations).Add(source);
    }

    private static void RemoveOldBonds(Pawn pet, AnimalState? state)
    {
        if (pet.relations?.DirectRelations is not { } relations) return;
        for (int i = relations.Count - 1; i >= 0; i--)
        {
            if (relations[i].def != PawnRelationDefOf.Bond) continue;
            Pawn other = relations[i].otherPawn;
            if (state != null && other != null && state.Bonds.Any(b => AnimalContact(pet.Map, b.Id) == other)) continue;
            relations.RemoveAt(i);
            if (other?.relations == null || (!Bindings.ContainsKey(other) && !Mirror(other))) continue;
            var reverse = other.relations.DirectRelations;
            reverse.RemoveAll(r => r.def == PawnRelationDefOf.Bond && r.otherPawn == pet);
            if (!reverse.Any(r => r.otherPawn == pet)) AnimalFields.Incoming(pet.relations).Remove(other);
            if (!relations.Any(r => r.otherPawn == other)) AnimalFields.Incoming(other.relations).Remove(pet);
        }
    }
}
