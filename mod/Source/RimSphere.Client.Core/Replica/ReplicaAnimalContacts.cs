using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaPawnSync
{
    // An assigned master can be in a caravan or on another map. Keep names
    // for UI only. They must never resolve to a pawn in the viewer's colony.
    private sealed class AwayContacts(string master, string sort, byte flags, string[] bonds)
    {
        public readonly string Master = master;
        public readonly string MasterSort = sort;
        public readonly string[] BondNames = bonds;
        public bool HasAwayMaster => Master.Length != 0;
        public bool MasterBonded => (flags & 1) != 0;
        public int Icon => BondNames.Length == 0 ? 0 : (flags & 2) != 0 ? 2 : 1;
    }

    private static void WriteAwayContacts(BinaryPackWriter w, Pawn pet, Pawn? master)
    {
        bool Away(Pawn p) => !p.Spawned || p.Map != pet.Map;
        bool awayMaster = master != null && Away(master);
        if (!awayMaster && pet.relations?.DirectRelations.Any(r => r.def == PawnRelationDefOf.Bond &&
                r.otherPawn is { IsColonist: true } other && Away(other)) != true) return;

        // Send all bonded names in host order for a mixed on/off-map tooltip.
        List<Pawn> bonds = pet.relations == null ? [] : TrainableUtility.GetAllColonistBondsFor(pet).Take(64).ToList();
        bool bonded = master?.relations?.DirectRelationExists(PawnRelationDefOf.Bond, pet) == true;
        w.WriteByte(0xA2);
        w.WriteString(awayMaster ? AnimalContactLabel(master!.LabelShort) : "");
        w.WriteString(awayMaster ? AnimalContactLabel(master!.Label) : "");
        w.WriteByte((byte)((bonded ? 1 : 0) | (master != null && bonds.Contains(master) ? 2 : 0)));
        w.WriteList(bonds, static (writer, pawn) => writer.WriteString(AnimalContactLabel(pawn.LabelShort)));
    }

    private static string AnimalContactLabel(string text) => text.Length <= 48 ? text : text[..48];

    private static AwayContacts ReadAwayContacts(ref BinaryPackReader r)
    {
        string master = AnimalContactLabel(r.ReadString());
        string sort = AnimalContactLabel(r.ReadString());
        byte flags = r.ReadByte();
        var bonds = new string[Count(ref r, 64)];
        for (int i = 0; i < bonds.Length; i++) bonds[i] = AnimalContactLabel(r.ReadString());
        return new AwayContacts(master, sort, flags, bonds);
    }

    private static AwayContacts? AwayFor(Pawn pet) =>
        pet.Map == Find.CurrentMap && Bindings.TryGetValue(pet, out var binding) && Mirror(pet)
            ? binding.Animal?.Away : null;

    [HarmonyPatch(typeof(TrainableUtility), nameof(TrainableUtility.MasterString))]
    private static class AnimalMasterLabel
    {
        private static void Postfix(Pawn __0, ref string __result)
        {
            if (AwayFor(__0) is { HasAwayMaster: true } info)
                __result = info.Master + (info.MasterBonded ? " " + "BondBrackets".Translate() : "");
        }
    }

    [HarmonyPatch(typeof(TrainableUtility), nameof(TrainableUtility.MasterSelectButton))]
    private static class AwayMasterButton
    {
        private static void Prefix(Pawn __1, ref bool __2)
        {
            // Native drag-paint copies the actual pawn pointer. An absent
            // master would paint "none" onto every pet under the pointer.
            if (AwayFor(__1)?.HasAwayMaster == true) __2 = false;
        }
    }

    [HarmonyPatch(typeof(PawnColumnWorker_Master), "GetValueToCompare1")]
    private static class AnimalMasterSortGroup
    {
        private static void Postfix(Pawn __0, ref int __result)
        {
            if (__result == 1 && AwayFor(__0)?.HasAwayMaster == true) __result = 2;
        }
    }

    [HarmonyPatch(typeof(PawnColumnWorker_Master), "GetValueToCompare2")]
    private static class AnimalMasterSortLabel
    {
        private static void Postfix(Pawn __0, ref string __result)
        {
            if (AwayFor(__0) is { HasAwayMaster: true } info) __result = info.MasterSort;
        }
    }

    [HarmonyPatch(typeof(PawnColumnWorker_Bond), "GetIconFor")]
    private static class AnimalBondIcon
    {
        private static void Postfix(Pawn __0, ref Texture2D? __result, Texture2D ___BondIcon, Texture2D ___BondBrokenIcon)
        {
            if (AwayFor(__0) is { } info)
                __result = info.Icon switch { 2 => ___BondIcon, 1 => ___BondBrokenIcon, _ => null };
        }
    }

    [HarmonyPatch(typeof(TrainableUtility), nameof(TrainableUtility.GetIconTooltipText))]
    private static class AnimalBondTooltip
    {
        private static void Postfix(Pawn __0, ref string __result)
        {
            if (AwayFor(__0) is not { } info) return;
            var master = info.HasAwayMaster ? info.Master : __0.playerSettings?.Master?.LabelShort;
            var lines = new List<string>(2);
            if (!string.IsNullOrEmpty(master)) lines.Add("Master".Translate() + ": " + master);
            if (info.BondNames.Length > 0)
                lines.Add("BondedTo".Translate() + ": " + info.BondNames.ToCommaList(useAnd: true));
            __result = string.Join("\n", lines);
        }
    }
}
