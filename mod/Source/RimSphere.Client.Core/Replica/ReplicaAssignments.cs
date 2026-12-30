using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using ActionKind = RimSphere.Protocol.ReplicaPawnAction;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaPawnSync
{
    private enum Assignment { Food, Apparel, Drugs, Reading }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Map, HashSet<string>> SelectionWarnings = new();

    private static void WarnUnmatchedChoice(Map map, string category, string text)
    {
        if (!ReplicaClientManager.IsSilentInspecting && ReplicaClientManager.CurrentReplica(map) &&
            SelectionWarnings.GetOrCreateValue(map).Add(category))
            Messages.Message(text, MessageTypeDefOf.CautionInput, false);
    }

    private sealed class AssignmentState
    {
        public readonly Policy?[] Previous = new Policy?[4];
        public readonly bool[] Unmatched = new bool[4];
        public readonly bool[] Reselected = new bool[4];
        public HostilityResponseMode? Response;
        public readonly Dictionary<InventoryStockGroupDef, (ThingDef? Thing, int Count)> InventoryStock = new();
    }

    private static Policy? CurrentPolicy(Pawn p, Assignment kind)
    {
        if (!p.RaceProps.Humanlike || (p.IsPrisoner && kind != Assignment.Food)) return null;
        return kind switch
        {
            Assignment.Food when p.foodRestriction?.Configurable == true => p.foodRestriction.CurrentFoodPolicy,
            Assignment.Apparel => p.outfits?.CurrentApparelPolicy,
            Assignment.Drugs => p.drugs?.CurrentPolicy,
            Assignment.Reading => p.reading?.CurrentPolicy,
            _ => null
        };
    }

    // Never guess by list position. Two colonies can have the same policy ID but different names.
    private static Policy? ResolvePolicy(Assignment kind, int id, string name)
    {
        var game = Current.Game;
        IEnumerable<Policy> choices = kind switch
        {
            Assignment.Food => game.foodRestrictionDatabase.AllFoodRestrictions,
            Assignment.Apparel => game.outfitDatabase.AllOutfits,
            Assignment.Drugs => game.drugPolicyDatabase.AllPolicies,
            Assignment.Reading => game.readingPolicyDatabase.AllReadingPolicies,
            _ => Array.Empty<Policy>()
        };
        return choices.FirstOrDefault(x => x.id == id && x.label == name);
    }

    private static void SelectPolicy(Pawn p, Policy choice)
    {
        switch (choice)
        {
            case FoodPolicy food: p.foodRestriction.CurrentFoodPolicy = food; break;
            case ApparelPolicy apparel: p.outfits.CurrentApparelPolicy = apparel; break;
            case DrugPolicy drugs: p.drugs.CurrentPolicy = drugs; break;
            case ReadingPolicy reading: p.reading.CurrentPolicy = reading; break;
        }
    }

    // The stock "Manage" buttons and the final "Edit..." dropdown entries
    // open the current game's database. In an independent session this is the
    // visiting player's own colony, even while looking at the host's map.
    [HarmonyPatch(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) })]
    private static class LocalPolicyEditor
    {
        private static bool Prefix(Window __0)
        {
            if (__0 is not (Dialog_ManageFoodPolicies or Dialog_ManageApparelPolicies or
                Dialog_ManageDrugPolicies or Dialog_ManageReadingPolicies) ||
                Current.ProgramState != ProgramState.Playing || !ReplicaClientManager.IsReplicaMap(Find.CurrentMap))
                return true;
            Messages.Message(RimText.Get("共管时可选择已有方案。请由房主编辑方案内容，或返回自己的殖民地管理本地方案。"),
                MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }

    private static void WriteAssignments(BinaryPackWriter w, Pawn p)
    {
        w.WriteByte(0xA1);
        for (int i = 0; i < 4; ++i)
        {
            Policy? policy = CurrentPolicy(p, (Assignment)i);
            if (policy?.label is not { Length: > 0 and <= 256 })
            {
                w.WriteBool(false);
                continue;
            }
            w.WriteBool(true);
            w.WriteVarInt32(policy.id);
            w.WriteString(policy.label);
        }
        w.WriteByte(p.IsPrisoner || p.playerSettings == null ? byte.MaxValue : (byte)p.playerSettings.hostilityResponse);
        if (!p.IsPrisoner && p.inventoryStock != null)
        {
            var groups = DefDatabase<InventoryStockGroupDef>.AllDefsListForReading;
            int count = Math.Min(groups.Count, 64);
            if (count > 0)
            {
                w.WriteByte(0xA2);
                w.WriteVarUInt32((uint)count);
                for (int i = 0; i < count; i++)
                {
                    var group = groups[i];
                    var thing = p.inventoryStock.GetDesiredThingForGroup(group);
                    int desired = p.inventoryStock.GetDesiredCountForGroup(group);
                    w.WriteString(group.defName);
                    w.WriteString(thing?.defName ?? string.Empty);
                    w.WriteVarInt32(desired);
                }
            }
        }
    }

    private static void ApplyAssignments(Binding binding, ref BinaryPackReader r)
    {
        if (r.ReadByte() != 0xA1) return;
        var p = binding.Pawn;
        var state = new AssignmentState();
        for (int i = 0; i < state.Previous.Length; ++i)
        {
            if (!r.ReadBool()) continue;
            var kind = (Assignment)i;
            var match = ResolvePolicy(kind, r.ReadVarInt32(), r.ReadString());
            var local = CurrentPolicy(p, kind);
            if (local == null) continue;
            if (match == null)
            {
                // Keep a comparison baseline only. Never send the shell's
                // fallback automatically or lose the next explicit change.
                state.Previous[i] = local;
                state.Unmatched[i] = true;
                WarnUnmatchedChoice(p.Map, kind.ToString(),
                    RimText.Get("部分房主方案在本机没有匹配项，方案栏暂时显示本地值。可重新选择双方已有的方案，包括当前显示的方案。"));
                continue;
            }
            SelectPolicy(p, match);
            state.Previous[i] = match;
        }
        var response = (HostilityResponseMode)r.ReadByte();
        if (!p.IsPrisoner && p.playerSettings != null && Enum.IsDefined(response))
            state.Response = p.playerSettings.hostilityResponse = response;
        if (r.Remaining > 0)
        {
            var probe = r;
            if (probe.ReadByte() == 0xA2)
            {
                int count = probe.ReadListCount();
                if (count > 64) throw new InvalidDataException("Too many inventory stock entries.");
                for (int i = 0; i < count; i++)
                {
                    string gName = probe.ReadString();
                    string tName = probe.ReadString();
                    int desired = probe.ReadVarInt32();
                    if (p.IsPrisoner || p.inventoryStock == null) continue;
                    var group = Lookup<InventoryStockGroupDef>(gName);
                    if (group == null) continue;
                    var td = tName.Length > 0 ? Lookup<ThingDef>(tName) : null;
                    if (td != null && group.thingDefs != null && group.thingDefs.Contains(td))
                        p.inventoryStock.SetThingForGroup(group, td);
                    int clamped = Math.Clamp(desired, group.min, group.max);
                    p.inventoryStock.SetCountForGroup(group, clamped);
                    state.InventoryStock[group] = (p.inventoryStock.GetDesiredThingForGroup(group), p.inventoryStock.GetDesiredCountForGroup(group));
                }
                r = probe;
            }
        }
        binding.Assignments = state;
    }

    // A missing host policy can look identical to choosing the displayed local
    // fallback. Only an actual dropdown action counts as an explicit re-selection.
    // A setter hook would echo snapshot application and automatic default choices.
    private static IEnumerable<Widgets.DropdownMenuElement<T>> TrackChoice<T>(Pawn pawn, Assignment kind,
        IEnumerable<Widgets.DropdownMenuElement<T>> items) where T : Policy
    {
        foreach (var item in items)
        {
            if (item.payload is { } policy && item.option?.action is { } choose)
            {
                item.option.action = () =>
                {
                    if (!Bindings.TryGetValue(pawn, out var b) || !CanEditBoundPawn(b) || !b.SettingsReady ||
                        b.Assignments is not { } state || state.Previous[(int)kind] == null) return;
                    choose();
                    int i = (int)kind;
                    state.Reselected[i] = state.Unmatched[i] && state.Previous[i] == policy &&
                        CurrentPolicy(pawn, kind) == policy;
                };
            }
            else if (item.payload == null && item.option?.action is { } edit)
            {
                // A menu opened on a replica may outlive a map switch.
                item.option.action = () => { if (Mirror(pawn) && pawn.Map == Find.CurrentMap) edit(); };
            }
            yield return item;
        }
    }

    [HarmonyPatch(typeof(PawnColumnWorker_FoodRestriction), "Button_GenerateMenu")]
    private static class FoodSelection
    {
        private static void Postfix(Pawn __0, ref IEnumerable<Widgets.DropdownMenuElement<FoodPolicy>> __result)
        {
            if (Mirror(__0)) __result = TrackChoice(__0, Assignment.Food, __result);
        }
    }

    [HarmonyPatch(typeof(PawnColumnWorker_Outfit), "Button_GenerateMenu")]
    private static class ApparelSelection
    {
        private static void Postfix(Pawn __0, ref IEnumerable<Widgets.DropdownMenuElement<ApparelPolicy>> __result)
        {
            if (Mirror(__0)) __result = TrackChoice(__0, Assignment.Apparel, __result);
        }
    }

    [HarmonyPatch(typeof(DrugPolicyUIUtility), "Button_GenerateMenu")]
    private static class DrugSelection
    {
        private static void Postfix(Pawn __0, ref IEnumerable<Widgets.DropdownMenuElement<DrugPolicy>> __result)
        {
            if (Mirror(__0)) __result = TrackChoice(__0, Assignment.Drugs, __result);
        }
    }

    [HarmonyPatch(typeof(ReadingColumnUIUtility), "Button_GenerateMenu")]
    private static class ReadingSelection
    {
        private static void Postfix(Pawn __0, ref IEnumerable<Widgets.DropdownMenuElement<ReadingPolicy>> __result)
        {
            if (Mirror(__0)) __result = TrackChoice(__0, Assignment.Reading, __result);
        }
    }

    private static void PollAssignments(Pawn p, AssignmentState state)
    {
        for (int i = 0; i < state.Previous.Length; ++i)
        {
            var before = state.Previous[i];
            if (before == null) continue;
            var choice = CurrentPolicy(p, (Assignment)i);
            if (choice == null || (before == choice && !state.Reselected[i])) continue;
            state.Reselected[i] = false;
            if (Send(p, new() { Action = ActionKind.AssignPolicy, Value = i, TargetId = choice.id, DefName = choice.label }))
            {
                state.Previous[i] = choice;
                state.Unmatched[i] = false;
            }
            else SelectPolicy(p, before);
        }
        if (state.Response is { } old && p.playerSettings is { } settings && old != settings.hostilityResponse)
        {
            if (Send(p, new() { Action = ActionKind.HostilityResponse, Value = (int)settings.hostilityResponse }))
                state.Response = settings.hostilityResponse;
            else settings.hostilityResponse = old;
        }
        if (!p.IsPrisoner && p.inventoryStock != null && state.InventoryStock.Count > 0)
        {
            List<InventoryStockGroupDef>? dirty = null;
            foreach (var kv in state.InventoryStock)
            {
                var curThing = p.inventoryStock.GetDesiredThingForGroup(kv.Key);
                int curCount = p.inventoryStock.GetDesiredCountForGroup(kv.Key);
                if (curThing != kv.Value.Thing || curCount != kv.Value.Count)
                    (dirty ??= []).Add(kv.Key);
            }
            if (dirty != null)
            {
                foreach (var group in dirty)
                {
                    var prev = state.InventoryStock[group];
                    var curThing = p.inventoryStock.GetDesiredThingForGroup(group);
                    int curCount = Math.Clamp(p.inventoryStock.GetDesiredCountForGroup(group), group.min, group.max);
                    string payload = $"{group.defName}\n{curThing?.defName ?? string.Empty}";
                    if (payload.Length <= 256 && Send(p, new() { Action = ActionKind.InventoryStock, Value = curCount, DefName = payload }))
                        state.InventoryStock[group] = (curThing, curCount);
                    else
                    {
                        if (prev.Thing != null && group.thingDefs != null && group.thingDefs.Contains(prev.Thing))
                            p.inventoryStock.SetThingForGroup(group, prev.Thing);
                        p.inventoryStock.SetCountForGroup(group, prev.Count);
                    }
                }
            }
        }
    }

    private static string? AssignPolicy(Pawn p, ReplicaPawnEdit edit)
    {
        string invalid = RimText.Get("无法分配该方案，请核对房主的方案编号和名称。");
        if (edit.Action == ActionKind.InventoryStock)
        {
            if (p.IsPrisoner || !p.RaceProps.Humanlike || p.inventoryStock == null ||
                string.IsNullOrEmpty(edit.DefName) || edit.DefName.Length > 256)
                return RimText.Get("该人物无法设置携带配置。");
            int sep = edit.DefName.IndexOf('\n');
            string gName = sep >= 0 ? edit.DefName[..sep] : edit.DefName;
            string tName = sep >= 0 ? edit.DefName[(sep + 1)..] : string.Empty;
            var group = DefDatabase<InventoryStockGroupDef>.GetNamedSilentFail(gName);
            if (group == null || edit.Value < group.min || edit.Value > group.max)
                return RimText.Get("无效的携带配置或数量。");
            if (tName.Length > 0)
            {
                var td = DefDatabase<ThingDef>.GetNamedSilentFail(tName);
                if (td == null || group.thingDefs == null || !group.thingDefs.Contains(td))
                    return RimText.Get("无效的携带物品类型。");
                p.inventoryStock.SetThingForGroup(group, td);
            }
            p.inventoryStock.SetCountForGroup(group, edit.Value);
            return null;
        }
        if (edit.Action == ActionKind.HostilityResponse)
        {
            if (p.IsPrisoner || !p.RaceProps.Humanlike || p.playerSettings == null || edit.Value is < 0 or > 255 ||
                !Enum.IsDefined((HostilityResponseMode)edit.Value)) return RimText.Get("该人物无法设置遇敌反应。");
            p.playerSettings.hostilityResponse = (HostilityResponseMode)edit.Value;
            return null;
        }
        var kind = (Assignment)edit.Value;
        if (kind == Assignment.Apparel && p.IsQuestLodger()) return RimText.Get("任务寄宿者无法更换衣着方案。");
        if (edit.DefName is not { Length: > 0 and <= 256 } || CurrentPolicy(p, kind) == null ||
            ResolvePolicy(kind, edit.TargetId, edit.DefName) is not { } policy) return invalid;
        SelectPolicy(p, policy);
        return null;
    }
}
