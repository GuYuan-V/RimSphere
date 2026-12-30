using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using ActionKind = RimSphere.Protocol.ReplicaPawnAction;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaPawnSync
{
    private sealed class GuestState
    {
        public PrisonerInteractionModeDef? Primary;
        public SlaveInteractionModeDef? SlaveMode;
        public Ideo? Conversion;
        public readonly Dictionary<PrisonerInteractionModeDef, bool> Options = new();
    }

    private static string Role(Pawn p) => p.IsPrisonerOfColony ? "prisoner" : p.IsSlaveOfColony ? "slave" : "member";

    // A captive can receive care and warden orders. This never admits them to
    // the resolver used for movement, equipment, combat or work assignments.
    internal static Pawn? PrisonerForEdit(Map map, RemoteCommandPacket cmd)
    {
        if (cmd.Kind != RemoteCommandKind.EditPawn || !cmd.MayControlHostPawns ||
            cmd.PawnIds.Count != 1 || RemoteControlHost.IsPawnLockedToHost(cmd.PawnIds[0]) ||
            cmd.PawnEdit?.Action is not (ActionKind.SetCare or ActionKind.AddOperation or
                ActionKind.CancelOperation or ActionKind.MoveOperation or ActionKind.SuspendOperation or
                ActionKind.PrisonerMode or ActionKind.PrisonerOption or ActionKind.ConversionTarget or ActionKind.AssignPolicy))
            return null;
        if (cmd.PawnEdit.Action == ActionKind.AssignPolicy && cmd.PawnEdit.Value != (int)Assignment.Food) return null;
        return map.mapPawns.PrisonersOfColonySpawned.FirstOrDefault(p =>
            p.thingIDNumber == cmd.PawnIds[0] && p.IsPrisonerOfColony && p.Spawned && p.Map == map && !p.Dead);
    }

    // Optional tail inside the length-delimited profile. Old profiles carry no controls.
    private static void WriteCaptivity(BinaryPackWriter w, Pawn p)
    {
        var g = p.guest;
        w.WriteByte(1);
        if (p.IsSlaveOfColony)
        {
            w.WriteString(g.slaveInteractionMode?.defName ?? "");
            w.WriteSingle(p.needs?.TryGetNeed<Need_Suppression>()?.CurLevel ?? -1f);
            return;
        }
        w.WriteString(g.ExclusiveInteractionMode?.defName ?? "");
        w.WriteSingle(g.resistance);
        w.WriteSingle(g.will);
        w.WriteBool(g.Recruitable);
        w.WriteString(g.ideoForConversion?.name ?? "");
        var options = DefDatabase<PrisonerInteractionModeDef>.AllDefsListForReading
            .Where(d => d.isNonExclusiveInteraction).Take(64).ToList();
        w.WriteByte((byte)options.Count);
        foreach (var mode in options)
        {
            w.WriteString(mode.defName);
            w.WriteBool(g.IsInteractionEnabled(mode));
        }
    }

    // Local ideology load IDs are not stable between a shell and the host.
    private static Ideo? ConversionIdeo(string name)
    {
        if (!ModsConfig.IdeologyActive || string.IsNullOrEmpty(name)) return null;
        var matches = Faction.OfPlayer.ideos.AllIdeos.Where(i => i.name == name).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static void ApplyCaptivity(Binding b, ref BinaryPackReader r)
    {
        var p = b.Pawn;
        var g = p.guest;
        if (g == null || r.ReadByte() != 1) return;
        var state = new GuestState();
        if (p.IsSlaveOfColony)
        {
            var mode = Lookup<SlaveInteractionModeDef>(r.ReadString());
            float level = r.ReadSingle();
            if (level is >= 0f and <= 1f && p.needs?.TryGetNeed<Need_Suppression>() is { } need)
                need.CurLevel = level;
            if (mode == null) return;
            g.slaveInteractionMode = state.SlaveMode = mode;
        }
        else if (p.IsPrisonerOfColony)
        {
            var mode = Lookup<PrisonerInteractionModeDef>(r.ReadString());
            float resistance = r.ReadSingle(), will = r.ReadSingle();
            if (!float.IsFinite(resistance) || !float.IsFinite(will)) return;
            g.resistance = resistance;
            g.will = will;
            g.Recruitable = r.ReadBool();
            string conversion = r.ReadString();
            g.ideoForConversion = state.Conversion = ConversionIdeo(conversion);
            if (mode != null && mode == PrisonerInteractionModeDefOf.Convert &&
                conversion.Length > 0 && state.Conversion == null)
                WarnUnmatchedChoice(p.Map, "conversion", RimText.Get("本机无法匹配房主的转化目标文化，请由房主选择目标。"));
            if (mode == null || mode.isNonExclusiveInteraction) return;
            g.SetExclusiveInteraction(state.Primary = mode);
            int n = r.ReadByte();
            if (n > 64) return;
            for (int i = 0; i < n; ++i)
            {
                var option = Lookup<PrisonerInteractionModeDef>(r.ReadString());
                bool enabled = r.ReadBool();
                if (option == null || !option.isNonExclusiveInteraction) continue;
                g.ToggleNonExclusiveInteraction(option, enabled);
                state.Options[option] = enabled;
            }
        }
        else return;
        b.Guest = state;
    }

    private static void PollCaptivity(Pawn p, GuestState state)
    {
        var g = p.guest;
        if (state.SlaveMode != null && p.IsSlaveOfColony && g.slaveInteractionMode != state.SlaveMode)
        {
            // The native dialog may still cancel an execution that affects diplomacy.
            if (g.slaveInteractionMode == SlaveInteractionModeDefOf.Execute)
                Messages.Message(RimText.Get("请房主确认处决及其外交影响。"), MessageTypeDefOf.RejectInput, false);
            else if (g.slaveInteractionMode != null &&
                Send(p, new() { Action = ActionKind.SlaveMode, DefName = g.slaveInteractionMode.defName }))
                state.SlaveMode = g.slaveInteractionMode;
            g.slaveInteractionMode = state.SlaveMode;
        }
        if (state.Primary == null || !p.IsPrisonerOfColony) return;
        if (g.ExclusiveInteractionMode != state.Primary)
        {
            if (g.ExclusiveInteractionMode is { } mode && Send(p, new() { Action = ActionKind.PrisonerMode, DefName = mode.defName }))
            {
                state.Primary = mode;
                // Vanilla chooses the local primary ideology when Convert
                // is first clicked. The host sets its own default in this
                // command; only forward a subsequent explicit selection.
                if (mode == PrisonerInteractionModeDefOf.Convert && state.Conversion == null &&
                    g.ideoForConversion == Faction.OfPlayer.ideos.PrimaryIdeo)
                    state.Conversion = g.ideoForConversion;
            }
            else g.SetExclusiveInteraction(state.Primary);
        }
        if (g.ideoForConversion != state.Conversion)
        {
            if (state.Primary == PrisonerInteractionModeDefOf.Convert && g.ideoForConversion != null &&
                Send(p, new() { Action = ActionKind.ConversionTarget, DefName = g.ideoForConversion.name }))
                state.Conversion = g.ideoForConversion;
            else g.ideoForConversion = state.Conversion;
        }
        foreach (var pair in state.Options)
        {
            bool enabled = g.IsInteractionEnabled(pair.Key);
            if (pair.Value == enabled) continue;
            if (Send(p, new() { Action = ActionKind.PrisonerOption, DefName = pair.Key.defName, Value = enabled ? 1 : 0 }))
                state.Options[pair.Key] = enabled;
            else g.ToggleNonExclusiveInteraction(pair.Key, pair.Value);
            break; // Never advance an invalidated enumerator on Unity/Mono.
        }
    }

    [HarmonyPatch(typeof(ITab_Pawn_Visitor), nameof(ITab_Pawn_Visitor.NonExclusiveInteractionToggled))]
    private static class GuestBill
    {
        // The host owns the associated surgery; avoid sending an extra medical order.
        public static bool Prefix() => !ReplicaClientManager.IsReplicaMap(Find.Selector.SingleSelectedThing?.MapHeld);
    }

    private static string? SetInteraction(Pawn p, ReplicaPawnEdit edit)
    {
        string invalid = RimText.Get("该互动已不可用，请等待身份和权限刷新。");
        if (string.IsNullOrEmpty(edit.DefName) || edit.DefName.Length > 256 || p.guest == null) return invalid;
        var g = p.guest;
        if (edit.Action == ActionKind.SlaveMode)
        {
            if (!ModsConfig.IdeologyActive || !p.IsSlaveOfColony ||
                Lookup<SlaveInteractionModeDef>(edit.DefName) is not { } slave ||
                slave == SlaveInteractionModeDefOf.Execute) return invalid;
            if (slave == SlaveInteractionModeDefOf.Imprison &&
                RestUtility.FindBedFor(p, p, false, false, GuestStatus.Prisoner) == null)
                return RimText.Get("需要可用的囚犯床位。");
            g.slaveInteractionMode = slave;
            return null;
        }
        if (!p.IsPrisonerOfColony) return invalid;
        if (edit.Action == ActionKind.ConversionTarget)
        {
            if (g.ExclusiveInteractionMode != PrisonerInteractionModeDefOf.Convert ||
                ConversionIdeo(edit.DefName) is not { } target) return RimText.Get("目标文化无法唯一匹配，请房主指定。");
            if (!p.Map.mapPawns.FreeColonistsSpawned.Any(x =>
                x.Ideo == target && x.workSettings?.WorkIsActive(WorkTypeDefOf.Warden) == true))
                return RimText.Get("当前地图没有信奉该文化并启用管理工作的殖民者。");
            g.ideoForConversion = target;
            return null;
        }
        var mode = Lookup<PrisonerInteractionModeDef>(edit.DefName);
        if (mode == null || mode.isNonExclusiveInteraction != (edit.Action == ActionKind.PrisonerOption) ||
            edit.Value is < 0 or > 1 || mode.hideIfNotRecruitable && !g.Recruitable ||
            !mode.allowOnWildMan && p.IsWildMan() ||
            mode.hideIfNoBloodfeeders && (!ModsConfig.BiotechActive ||
                !p.Map.mapPawns.FreeColonistsAndPrisonersSpawned.Any(x => x.IsBloodfeeder())) ||
            mode.hideOnHemogenicPawns && ModsConfig.BiotechActive && p.genes?.HasActiveGene(GeneDefOf.Hemogenic) == true ||
            !mode.allowInClassicIdeoMode && Find.IdeoManager.classicMode ||
            ModsConfig.AnomalyActive && (mode.hideIfGrayFleshNotAppeared && !Find.Anomaly.hasSeenGrayFlesh ||
                mode.hideIfNotStudiableAsPrisoner && (!p.kindDef.studiableAsPrisoner || p.everLostEgo ||
                    p.TryGetComp<CompStudiable>()?.EverStudiable() != true))) return invalid;
        if (!mode.isNonExclusiveInteraction)
        {
            g.SetExclusiveInteraction(mode);
            if (ModsConfig.IdeologyActive && mode == PrisonerInteractionModeDefOf.Convert)
                g.ideoForConversion ??= Faction.OfPlayer.ideos.PrimaryIdeo;
            return null;
        }
        bool enable = edit.Value == 1;
        g.ToggleNonExclusiveInteraction(mode, enable);
        if (ModsConfig.BiotechActive && mode == PrisonerInteractionModeDefOf.HemogenFarm)
        {
            var bill = p.BillStack.Bills.FirstOrDefault(x => x.recipe == RecipeDefOf.ExtractHemogenPack);
            if (enable && bill == null && SanguophageUtility.CanSafelyBeQueuedForHemogenExtraction(p))
                HealthCardUtility.CreateSurgeryBill(p, RecipeDefOf.ExtractHemogenPack, null);
            else if (!enable && bill != null) p.BillStack.Delete(bill);
        }
        return null;
    }
}
