using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimSphere.Client.Replica;

/// <summary>
/// Low-bandwidth, multi-mod-compatible Quest synchronization and host-authoritative management.
/// Host captures visible quests with FNV-1a change detection (0 bytes when unchanged) and executes
/// validated EditQuest commands natively; client renders a matching MainTabWindow_Quests view
/// without mutating the temporary replica game's QuestManager.
/// </summary>
internal static class ReplicaQuestSync
{
    private sealed class HostState
    {
        public bool Initialized;
        public ulong LastSentSig;
        public float NextCheckAt;
        public bool ForceRefresh;
    }

    private enum QuestsTab : byte { Available, Active, Historical }

    private const float CheckIntervalSec = 2.0f;

    private static readonly ConditionalWeakTable<Map, HostState> HostStates = new();
    private static readonly List<QuestPart> TmpParts = [];
    private static readonly List<ReplicaQuestEntry> Synced = [];
    private static readonly List<ReplicaQuestEntry> Filtered = [];

    private static QuestsTab _curTab = QuestsTab.Available;
    private static int _selectedId = -1;
    private static string _search = string.Empty;
    private static Vector2 _listScroll;
    private static Vector2 _detailScroll;
    private static float _lastDetailHeight = 320f;
    private static List<TabRecord>? _tabs;

    private static Texture2D? _ratingIcon;
    private static Texture2D? _dismissIcon;
    private static Texture2D? _resumeIcon;
    private static Texture2D? _dismissedBadge;
    private static Texture2D? _charityIcon;

    private static readonly Color QuestCompletedColor = GenColor.FromHex("1e591a");
    private static readonly Color QuestFailedColor = GenColor.FromHex("5e2f2f");
    private static readonly Color QuestExpiredColor = GenColor.FromHex("916e2d");
    private static readonly Color TimeLimitColor = new(1f, 1f, 1f, 0.7f);
    private static readonly Color ReqTextColor = new(1f, 0.25f, 0.25f);
    private static readonly Color ReqBorderColor = new(0.62f, 0.18f, 0.18f);
    private static readonly Color ReqBgColor = new(0.13f, 0.13f, 0.13f);

    internal static int SyncedCount => Synced.Count;

    internal static IReadOnlyList<ReplicaQuestEntry> SnapshotSynced() => Synced.ToArray();

    internal static ReplicaQuestEntry? FindSynced(int id)
    {
        for (int i = 0; i < Synced.Count; i++)
            if (Synced[i].Id == id)
                return Synced[i];
        return null;
    }

    internal static bool TryMatchQuestForLetter(string? label, string? text, out int questId)
    {
        questId = -1;
        if (Synced.Count == 0 || (string.IsNullOrWhiteSpace(label) && string.IsNullOrWhiteSpace(text)))
            return false;

        int bestLen = 0;
        for (int i = 0; i < Synced.Count; i++)
        {
            var q = Synced[i];
            if (string.IsNullOrEmpty(q.Name) || q.Name.Length < 2) continue;
            bool match =
                (!string.IsNullOrEmpty(label) && (label.IndexOf(q.Name, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  (label.Length >= 4 && q.Name.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0))) ||
                (!string.IsNullOrEmpty(text) && text.IndexOf(q.Name, StringComparison.OrdinalIgnoreCase) >= 0);
            if (match && q.Name.Length > bestLen)
            {
                bestLen = q.Name.Length;
                questId = q.Id;
            }
        }
        return questId >= 0;
    }

    internal static void OpenQuestInTab(int questId)
    {
        var q = FindSynced(questId);
        if (q == null) return;
        var st = (QuestState)q.State;
        bool dismissed = (q.Flags & ReplicaQuestFlags.Dismissed) != 0;
        if (dismissed || IsHistorical(st)) _curTab = QuestsTab.Historical;
        else if (st == QuestState.NotYetAccepted) _curTab = QuestsTab.Available;
        else _curTab = QuestsTab.Active;
        _selectedId = questId;
        _detailScroll = Vector2.zero;
        if (MainButtonDefOf.Quests is { } btn && !btn.Worker.Disabled)
            Find.MainTabsRoot?.SetCurrentTab(btn);
    }

    internal static void ForceNextCapture(Map? map)
    {
        if (map != null && HostStates.TryGetValue(map, out var state))
            state.ForceRefresh = true;
    }

    internal static void ResetHostMap(Map? map)
    {
        if (map != null)
            HostStates.Remove(map);
    }

    internal static void Clear()
    {
        Synced.Clear();
        Filtered.Clear();
        _selectedId = -1;
        _search = string.Empty;
        _listScroll = Vector2.zero;
        _detailScroll = Vector2.zero;
        _lastDetailHeight = 320f;
    }

    private static ulong HashMix(ulong h, long v)
    {
        h ^= (ulong)v;
        return h * 1099511628211UL;
    }

    private static ulong HashMix(ulong h, string? s)
    {
        if (string.IsNullOrEmpty(s)) return HashMix(h, 0);
        for (int i = 0; i < s.Length; i++)
        {
            h ^= s[i];
            h *= 1099511628211UL;
        }
        return h;
    }

    // Collect tasks visible to the current colony.
    public static ReplicaQuests? Capture(Map map, bool initial)
    {
        if (map == null || map.Disposed || ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !map.IsPlayerHome || ReplicaClientManager.IsReplicaMap(map) || Find.QuestManager == null)
            return null;

        var state = HostStates.GetValue(map, static _ => new HostState());
        float now = Time.realtimeSinceStartup;
        bool force = initial || state.ForceRefresh;
        if (!force && state.Initialized && now < state.NextCheckAt)
            return null;

        state.NextCheckAt = now + CheckIntervalSec;
        state.ForceRefresh = false;

        var source = Find.QuestManager.questsInDisplayOrder;
        if (source == null || source.Count == 0)
            source = Find.QuestManager.QuestsListForReading;

        var activeAndAvail = new List<Quest>();
        var historical = new List<Quest>();
        for (int i = 0; i < source.Count; i++)
        {
            var q = source[i];
            if (q == null || q.hidden || q.hiddenInUI) continue;
            if (q.Historical) historical.Add(q);
            else activeAndAvail.Add(q);
        }

        // Prioritize active/available quests, then newest historical quests.
        historical.Sort((a, b) => b.cleanupTick.CompareTo(a.cleanupTick));
        var selected = new List<Quest>(Math.Min(ReplicaQuests.MaxQuests, activeAndAvail.Count + historical.Count));
        for (int i = 0; i < activeAndAvail.Count && selected.Count < ReplicaQuests.MaxQuests; i++)
            selected.Add(activeAndAvail[i]);
        for (int i = 0; i < historical.Count && selected.Count < ReplicaQuests.MaxQuests; i++)
            selected.Add(historical[i]);

        // Compute compact signature before resolving descriptions/rewards so unchanged polls are cheap.
        ulong sig = 14695981039346656037UL;
        sig = HashMix(sig, selected.Count);
        for (int i = 0; i < selected.Count; i++)
        {
            var q = selected[i];
            int choiceCount = 0;
            bool canAccept = false;
            try
            {
                var parts = q.PartsListForReading;
                for (int p = 0; p < parts.Count; p++)
                    if (parts[p] is QuestPart_Choice qc) { choiceCount = qc.choices.Count; break; }
                if (q.State == QuestState.NotYetAccepted)
                    canAccept = QuestUtility.CanAcceptQuest(q).Accepted;
            }
            catch { }

            sig = HashMix(sig, q.id);
            sig = HashMix(sig, (long)q.State);
            sig = HashMix(sig, q.dismissed ? 1 : 0);
            sig = HashMix(sig, q.acceptanceTick);
            sig = HashMix(sig, q.acceptanceExpireTick);
            sig = HashMix(sig, q.cleanupTick);
            sig = HashMix(sig, q.AccepterPawnLabelCap);
            sig = HashMix(sig, canAccept ? 1 : 0);
            sig = HashMix(sig, choiceCount);
            sig = HashMix(sig, q.name);
        }

        if (!force && state.Initialized && sig == state.LastSentSig)
            return null;

        state.LastSentSig = sig;
        state.Initialized = true;

        var payload = new ReplicaQuests();
        for (int i = 0; i < selected.Count; i++)
        {
            var q = selected[i];
            try
            {
                var entry = BuildEntry(map, q);
                if (entry != null)
                    payload.Quests.Add(entry);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 跳过异常任务 {q.id}：{ex.Message}", 508600 + (q.id & 0xFFFF));
            }
        }
        return payload;
    }

    // Build a task entry with its targets and choices.
    private static ReplicaQuestEntry? BuildEntry(Map map, Quest q)
    {
        var flags = ReplicaQuestFlags.None;
        if (q.dismissed) flags |= ReplicaQuestFlags.Dismissed;
        if (q.charity) flags |= ReplicaQuestFlags.Charity;
        if (q.RequiresAccepter) flags |= ReplicaQuestFlags.RequiresAccepter;
        if (q.initiallyAccepted) flags |= ReplicaQuestFlags.InitiallyAccepted;

        string unmet = string.Empty;
        if (q.State == QuestState.NotYetAccepted)
        {
            try
            {
                var rep = QuestUtility.CanAcceptQuest(q);
                if (rep.Accepted)
                    flags |= ReplicaQuestFlags.CanAccept;
                else
                {
                    var reasons = new HashSet<string>(StringComparer.Ordinal);
                    var parts = q.PartsListForReading;
                    for (int i = 0; i < parts.Count; i++)
                    {
                        if (parts[i] is QuestPart_RequirementsToAccept { ShowInRequirementBox: not false } req)
                        {
                            var r = req.CanAccept();
                            if (!r.Accepted && !string.IsNullOrEmpty(r.Reason))
                                reasons.Add(r.Reason);
                        }
                    }
                    if (reasons.Count > 0)
                        unmet = string.Join("\n", reasons.Select(r => " - " + r));
                    else if (!string.IsNullOrEmpty(rep.Reason))
                        unmet = rep.Reason;
                }
            }
            catch { }
        }

        var entry = new ReplicaQuestEntry
        {
            Id = q.id,
            ParentId = q.parent?.id ?? -1,
            Name = Clip(q.name, ReplicaQuests.MaxNameLength),
            Description = Clip(BuildDescription(q), ReplicaQuests.MaxDescriptionLength),
            State = (byte)q.State,
            Flags = flags,
            ChallengeRating = Math.Clamp(q.challengeRating, 0, 10),
            AppearanceTick = q.appearanceTick,
            AcceptanceTick = q.acceptanceTick,
            AcceptanceExpireTick = q.acceptanceExpireTick,
            CleanupTick = q.cleanupTick,
            AccepterName = Clip(q.AccepterPawnLabelCap, ReplicaQuests.MaxNameLength),
            UnmetReason = Clip(unmet, ReplicaQuests.MaxShortTextLength),
            ActiveExpiryInfo = Clip(BuildActiveExpiryInfo(q), ReplicaQuests.MaxShortTextLength)
        };

        // Primary jump target on the hosted map and/or world map (if any)
        try
        {
            foreach (var target in q.QuestLookTargets)
            {
                if (entry.JumpCellX < 0 && target.Map == map && target.Cell.InBounds(map))
                {
                    entry.JumpCellX = target.Cell.x;
                    entry.JumpCellZ = target.Cell.z;
                }
                if (entry.JumpWorldTileId < 0 && target.IsWorldTarget && target.Tile.Valid && target.Tile.tileId >= 0)
                {
                    entry.JumpWorldTileId = target.Tile.tileId;
                    entry.Flags |= ReplicaQuestFlags.HasWorldTile;
                }
                if (entry.JumpCellX >= 0 && entry.JumpWorldTileId >= 0)
                    break;
            }
        }
        catch { }

        // Reward choices (covers vanilla + generic fallback for all modded rewards)
        QuestPart_Choice? choicePart = null;
        var allParts = q.PartsListForReading;
        for (int i = 0; i < allParts.Count; i++)
        {
            if (allParts[i] is QuestPart_Choice qc) { choicePart = qc; break; }
        }

        if (choicePart != null)
        {
            int count = Math.Min(choicePart.choices.Count, ReplicaQuests.MaxChoicesPerQuest);
            for (int j = 0; j < count; j++)
            {
                var ch = choicePart.choices[j];
                bool reqAcc = false;
                for (int p = 0; p < allParts.Count; p++)
                {
                    var part = allParts[p];
                    bool excluded = false;
                    for (int k = 0; k < choicePart.choices.Count && !excluded; k++)
                    {
                        if (k == j) continue;
                        if (choicePart.choices[k].questParts.Contains(part) && !ch.questParts.Contains(part))
                            excluded = true;
                    }
                    if (!excluded && part.RequiresAccepter)
                    {
                        reqAcc = true;
                        break;
                    }
                }

                var dto = new ReplicaQuestChoice
                {
                    Index = j,
                    RequiresAccepter = reqAcc
                };
                float totalVal = 0f;
                for (int r = 0; r < ch.rewards.Count; r++)
                {
                    var rew = ch.rewards[r];
                    if (rew == null) continue;
                    try { totalVal += Math.Max(0f, rew.TotalMarketValue); } catch { }
                    ExtractRewardLines(rew, dto.RewardLines, dto.RewardDefs);
                }
                dto.TotalMarketValue = totalVal;
                entry.Choices.Add(dto);
            }
        }

        return entry;
    }

    private static string BuildDescription(Quest q)
    {
        var sb = new StringBuilder();
        try
        {
            if (!q.description.RawText.NullOrEmpty())
                sb.Append(q.description.Resolve());
        }
        catch
        {
            if (!string.IsNullOrEmpty(q.description.RawText))
                sb.Append(q.description.RawText);
        }

        TmpParts.Clear();
        TmpParts.AddRange(q.PartsListForReading);
        TmpParts.SortBy(static x => x is QuestPartActivable a ? a.EnableTick : 0);
        for (int i = 0; i < TmpParts.Count; i++)
        {
            var part = TmpParts[i];
            if (part is QuestPartActivable { State: not QuestPartState.Enabled }) continue;
            try
            {
                string dp = part.DescriptionPart;
                if (!dp.NullOrEmpty())
                {
                    if (sb.Length != 0) sb.Append("\n\n");
                    sb.Append(dp);
                }
            }
            catch { }
        }
        TmpParts.Clear();
        return sb.ToString();
    }

    private static string BuildActiveExpiryInfo(Quest q)
    {
        if (q.State != QuestState.Ongoing) return string.Empty;
        var sb = new StringBuilder();
        TmpParts.Clear();
        TmpParts.AddRange(q.PartsListForReading);
        TmpParts.SortBy(static x => x is QuestPartActivable a ? a.EnableTick : 0);
        for (int i = 0; i < TmpParts.Count; i++)
        {
            if (TmpParts[i] is not QuestPartActivable { State: QuestPartState.Enabled } act) continue;
            try
            {
                string info = act.ExpiryInfoPart;
                if (!info.NullOrEmpty())
                {
                    if (sb.Length != 0) sb.Append('\n');
                    sb.Append(info);
                }
            }
            catch { }
        }
        TmpParts.Clear();
        return sb.ToString();
    }

    private static void ExtractRewardLines(Reward rew, List<string> lines, List<string> rewardDefs)
    {
        if (lines.Count >= ReplicaQuests.MaxRewardLinesPerChoice) return;
        try
        {
            switch (rew)
            {
                case Reward_Items ri:
                    if (ri.items != null && ri.items.Count > 0)
                    {
                        for (int i = 0; i < ri.items.Count && lines.Count < ReplicaQuests.MaxRewardLinesPerChoice; i++)
                        {
                            var t = ri.items[i];
                            if (t != null)
                            {
                                lines.Add(Clip(t.LabelCap, ReplicaQuests.MaxShortTextLength));
                                var def = t.GetInnerIfMinified()?.def;
                                if (def != null && !string.IsNullOrEmpty(def.defName) && rewardDefs.Count < ReplicaQuests.MaxRewardLinesPerChoice)
                                    rewardDefs.Add(Clip(def.defName, ReplicaQuests.MaxNameLength));
                            }
                        }
                        return;
                    }
                    break;
                case Reward_Goodwill rg:
                    lines.Add(Clip($"{rg.faction?.Name ?? RimText.Get("派系")} {"Goodwill".Translate()} {rg.amount:+#;-#;0}", ReplicaQuests.MaxShortTextLength));
                    return;
                case Reward_RoyalFavor rf:
                    string favorLabel = rf.faction?.def?.royalFavorLabel?.CapitalizeFirst() ?? "RoyalFavor".Translate().ToString();
                    lines.Add(Clip($"{rf.faction?.Name ?? RimText.Get("派系")} {favorLabel} {rf.amount:+#;-#;0}", ReplicaQuests.MaxShortTextLength));
                    return;
                case Reward_Pawn rp:
                    if (rp.pawn != null)
                    {
                        lines.Add(Clip($"{rp.pawn.LabelShortCap}（{rp.pawn.KindLabel}）", ReplicaQuests.MaxShortTextLength));
                        return;
                    }
                    break;
            }
            string fallback = rew.GetDescription(default);
            if (!fallback.NullOrEmpty())
                lines.Add(Clip(fallback.StripTags(), ReplicaQuests.MaxShortTextLength));
        }
        catch { }
    }

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    public static void Apply(Map map, ReplicaQuests? data)
    {
        if (data == null || map == null || map.Disposed || !ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !ReplicaClientManager.IsReplicaMap(map))
            return;

        Synced.Clear();
        Synced.AddRange(data.Quests);
        if (_selectedId >= 0 && FindSynced(_selectedId) == null)
            _selectedId = -1;
    }

    // Resolve a task choice on the host.
    public static string? Execute(Map map, RemoteCommandPacket cmd)
    {
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica || map.Disposed || !map.IsPlayerHome ||
            ReplicaClientManager.IsReplicaMap(map) || Find.QuestManager == null ||
            string.IsNullOrEmpty(cmd.SettlementKey) ||
            !string.Equals(Current.Game?.GetComponent<RimSphereGameComponent>()?.SettlementKey,
                cmd.SettlementKey, StringComparison.OrdinalIgnoreCase))
            return RimText.Get("任务请求与当前殖民地不匹配。");

        if (cmd.ClickedThingIds.Count != 1)
            return RimText.Get("任务参数无效。");

        int questId = cmd.ClickedThingIds[0];
        Quest? q = Find.QuestManager.QuestsListForReading.FirstOrDefault(x => x != null && x.id == questId);
        if (q == null || q.hidden)
            return RimText.Get("房主当前没有该任务。");

        switch (cmd.Label)
        {
            case "dismiss":
            case "undismiss":
            {
                if (q.Historical) return RimText.Get("已结束的任务无法忽略或恢复。");
                bool val = cmd.Label == "dismiss";
                q.dismissed = val;
                foreach (var sub in q.GetSubquests())
                    if (sub != null) sub.dismissed = val;
                ForceNextCapture(map);
                return null;
            }
            case "delete":
            {
                if (!q.Historical) return RimText.Get("只能删除已结束的历史任务。");
                q.hiddenInUI = true;
                ForceNextCapture(map);
                return null;
            }
            case "accept":
            {
                if (q.State != QuestState.NotYetAccepted)
                    return RimText.Get("该任务当前不可接受。");
                AcceptanceReport report = QuestUtility.CanAcceptQuest(q);
                if (!report.Accepted)
                    return string.IsNullOrEmpty(report.Reason) ? RimText.Get("房主尚未满足该任务的接受条件。") : report.Reason;

                var choicePart = q.PartsListForReading.OfType<QuestPart_Choice>().FirstOrDefault();
                QuestPart_Choice.Choice? chosen = null;
                bool requiresAccepter = q.RequiresAccepter;
                if (choicePart != null && choicePart.choices.Count > 0)
                {
                    if (cmd.IntValue < 0 || cmd.IntValue >= choicePart.choices.Count)
                        return RimText.Get("请选择有效的奖励方案。");
                    chosen = choicePart.choices[cmd.IntValue];
                    requiresAccepter = false;
                    foreach (var part in q.PartsListForReading)
                    {
                        bool excluded = false;
                        for (int k = 0; k < choicePart.choices.Count && !excluded; k++)
                        {
                            if (k == cmd.IntValue) continue;
                            if (choicePart.choices[k].questParts.Contains(part) && !chosen.questParts.Contains(part))
                                excluded = true;
                        }
                        if (!excluded && part.RequiresAccepter)
                        {
                            requiresAccepter = true;
                            break;
                        }
                    }
                }

                Pawn? accepter = null;
                if (requiresAccepter)
                {
                    if (cmd.PawnIds.Count != 1)
                        return RimText.Get("该任务需要指定接受者。");
                    int pawnId = cmd.PawnIds[0];
                    if (RemoteControlHost.IsPawnLockedToHost(pawnId))
                        return RimText.Get("该殖民者已被房主锁定，无法替他接受任务。");
                    accepter = map.mapPawns?.FreeColonistsSpawned?.FirstOrDefault(p => p.thingIDNumber == pawnId)
                        ?? PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists_NoSuspended
                            .FirstOrDefault(p => p.thingIDNumber == pawnId);
                    if (accepter == null || !QuestUtility.CanPawnAcceptQuest(accepter, q))
                        return RimText.Get("所选殖民者当前无法接受该任务。");
                }

                if (choicePart != null && chosen != null)
                    choicePart.Choose(chosen);
                q.Accept(accepter);
                q.dismissed = false;
                SoundDefOf.Quest_Accepted?.PlayOneShotOnCamera();
                ForceNextCapture(map);
                return null;
            }
            default:
                return RimText.Get("不支持的任务操作。");
        }
    }

    private static void SendEdit(int questId, string action, int choiceIndex = -1, int accepterRemoteId = 0)
    {
        if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.HasActiveReplica)
            return;
        bool isAccept = action == "accept";
        bool allowed = isAccept
            ? ReplicaClientManager.CurrentPermissions.CanAcceptQuests()
            : ReplicaClientManager.CurrentPermissions.CanCancelQuests();
        if (!allowed)
        {
            Messages.Message(isAccept ? RimText.Get("没有自行接受任务的权限。") : RimText.Get("没有忽略或删除任务的权限。"), MessageTypeDefOf.RejectInput, false);
            return;
        }
        var cmd = new RemoteCommandPacket
        {
            RequestId = Guid.NewGuid().ToString("N")[..10],
            SettlementKey = ReplicaClientManager.ActiveSettlementKey,
            Kind = RemoteCommandKind.EditQuest,
            Label = action,
            IntValue = choiceIndex
        };
        cmd.ClickedThingIds.Add(questId);
        if (accepterRemoteId > 0) cmd.PawnIds.Add(accepterRemoteId);
        RimSphereRuntime.Transport.Send(cmd);
    }

    private static void PromptAccept(ReplicaQuestEntry q, int choiceIndex, bool requiresAccepter)
    {
        if (!ReplicaClientManager.CurrentPermissions.CanAcceptQuests())
        {
            Messages.Message(RimText.Get("没有自行接受任务的权限。"), MessageTypeDefOf.RejectInput, false);
            return;
        }
        if (!requiresAccepter)
        {
            SendEdit(q.Id, "accept", choiceIndex);
            return;
        }

        var map = ReplicaClientManager.ActiveMap;
        var options = new List<FloatMenuOption>();
        if (map?.mapPawns?.FreeColonistsSpawned != null)
        {
            foreach (var p in map.mapPawns.FreeColonistsSpawned)
            {
                if (p == null || p.Dead || p.Downed) continue;
                if (!ReplicaClientManager.TryGetPuppetState(p, out var st) || st.LockedToHost) continue;
                int remoteId = st.RemoteThingId;
                options.Add(new FloatMenuOption(
                    "AcceptWith".Translate(p.LabelShortCap),
                    () => SendEdit(q.Id, "accept", choiceIndex, remoteId)));
            }
        }
        if (options.Count == 0)
            Messages.Message(RimText.Get("当前没有可替房主接受任务的殖民者。"), MessageTypeDefOf.RejectInput, false);
        else
            Find.WindowStack.Add(new FloatMenu(options));
    }

    private static bool IsHistorical(QuestState s) =>
        s != QuestState.NotYetAccepted && s != QuestState.Ongoing;

    private static bool MatchesTab(ReplicaQuestEntry q)
    {
        var s = (QuestState)q.State;
        bool dismissed = (q.Flags & ReplicaQuestFlags.Dismissed) != 0;
        bool hist = IsHistorical(s);
        return _curTab switch
        {
            QuestsTab.Available => !hist && s == QuestState.NotYetAccepted && !dismissed,
            QuestsTab.Active => !hist && s == QuestState.Ongoing && !dismissed,
            QuestsTab.Historical => hist || dismissed,
            _ => false
        };
    }

    private static void EnsureIcons()
    {
        _ratingIcon ??= ContentFinder<Texture2D>.Get("UI/Icons/ChallengeRatingIcon", reportFailure: false);
        _dismissIcon ??= ContentFinder<Texture2D>.Get("UI/Buttons/Dismiss", reportFailure: false);
        _resumeIcon ??= ContentFinder<Texture2D>.Get("UI/Buttons/UnDismiss", reportFailure: false);
        _dismissedBadge ??= ContentFinder<Texture2D>.Get("UI/Icons/DismissedQuestIcon", reportFailure: false);
        _charityIcon ??= ContentFinder<Texture2D>.Get("UI/Icons/CharityQuestIcon", reportFailure: false);
        _tabs ??=
        [
            new TabRecord("AvailableQuests".Translate(), () => { _curTab = QuestsTab.Available; _selectedId = -1; }, () => _curTab == QuestsTab.Available),
            new TabRecord("ActiveQuests".Translate(), () => { _curTab = QuestsTab.Active; _selectedId = -1; }, () => _curTab == QuestsTab.Active),
            new TabRecord("HistoricalQuests".Translate(), () => { _curTab = QuestsTab.Historical; _selectedId = -1; }, () => _curTab == QuestsTab.Historical)
        ];
    }

    // Draw the host's task list from the latest snapshot.
    internal static void DrawMirrorWindow(Rect rect)
    {
        EnsureIcons();

        Rect left = rect;
        left.yMin += 4f;
        left.xMax = left.width * 0.36f;

        Rect rewardsBtn = left;
        rewardsBtn.yMin = rewardsBtn.yMax - 40f;
        left.yMax -= rewardsBtn.height + 4f;

        if (Widgets.ButtonText(rewardsBtn, "ChooseRewards".Translate()))
            Messages.Message(RimText.Get("奖励偏好由房主统一配置。"), MessageTypeDefOf.NeutralEvent, false);

        // Left list + tabs + search
        Rect listBox = left;
        listBox.yMin += 32f;
        Rect searchRect = new(0f, listBox.yMax - 24f, listBox.width, 24f);
        _search = Widgets.TextField(searchRect, _search);
        listBox.yMax -= 28f;
        Widgets.DrawMenuSection(listBox);
        TabDrawer.DrawTabs(listBox, _tabs!);

        int nowTick = Find.TickManager?.TicksGame ?? 0;
        Filtered.Clear();
        for (int i = 0; i < Synced.Count; i++)
        {
            var q = Synced[i];
            if (!MatchesTab(q)) continue;
            if (!string.IsNullOrWhiteSpace(_search) &&
                q.Name.IndexOf(_search, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            Filtered.Add(q);
        }

        if (_curTab == QuestsTab.Available)
            Filtered.Sort((a, b) => a.AcceptanceExpireTick.CompareTo(b.AcceptanceExpireTick));
        else if (_curTab == QuestsTab.Active)
            Filtered.Sort((a, b) => b.AcceptanceTick.CompareTo(a.AcceptanceTick));
        else
            Filtered.Sort((a, b) => b.CleanupTick.CompareTo(a.CleanupTick));

        if (Filtered.Count == 0)
        {
            Widgets.NoneLabelCenteredVertically(listBox, "(" + "NoQuests".Translate() + ")");
        }
        else
        {
            Rect outRect = listBox.ContractedBy(10f);
            outRect.xMax += 6f;
            Rect viewRect = new(0f, 0f, outRect.width - 16f, Filtered.Count * 32f);
            Widgets.BeginScrollView(outRect, ref _listScroll, viewRect);
            var visibleIds = new HashSet<int>();
            var childrenByParent = new Dictionary<int, List<ReplicaQuestEntry>>();
            for (int i = 0; i < Filtered.Count; i++)
            {
                var fq = Filtered[i];
                visibleIds.Add(fq.Id);
                if (fq.ParentId >= 0)
                {
                    if (!childrenByParent.TryGetValue(fq.ParentId, out var kids))
                        childrenByParent[fq.ParentId] = kids = [];
                    kids.Add(fq);
                }
            }
            var visited = new HashSet<int>();
            float y = 0f;
            void DrawTree(ReplicaQuestEntry node, int depth)
            {
                if (!visited.Add(node.Id)) return;
                float indent = Math.Min(depth, 4) * 10f;
                DrawRow(new Rect(indent, y, Math.Max(40f, viewRect.width - 4f - indent), 32f), node, nowTick);
                y += 32f;
                if (childrenByParent.TryGetValue(node.Id, out var kids))
                {
                    for (int k = 0; k < kids.Count; k++)
                        DrawTree(kids[k], depth + 1);
                }
            }
            for (int i = 0; i < Filtered.Count; i++)
            {
                var fq = Filtered[i];
                if (fq.ParentId >= 0 && visibleIds.Contains(fq.ParentId)) continue;
                DrawTree(fq, 0);
            }
            for (int i = 0; i < Filtered.Count; i++)
                DrawTree(Filtered[i], 0);
            Widgets.EndScrollView();
        }

        // Right detail view
        Rect right = rect;
        right.yMin += 4f;
        right.xMin = left.xMax + 17f;
        Widgets.DrawMenuSection(right);

        var selected = _selectedId >= 0 ? FindSynced(_selectedId) : null;
        if (selected == null)
        {
            Widgets.NoneLabelCenteredVertically(right, "(" + "NoQuestSelected".Translate() + ")");
            return;
        }

        Rect outDetail = right.ContractedBy(17f);
        Rect viewDetail = new(0f, 0f, outDetail.width - 16f, Math.Max(outDetail.height, _lastDetailHeight));
        Widgets.BeginScrollView(outDetail, ref _detailScroll, viewDetail);
        float curY = 0f;
        bool canAcceptPerm = ReplicaClientManager.CurrentPermissions.CanAcceptQuests();
        bool canCancelPerm = ReplicaClientManager.CurrentPermissions.CanCancelQuests();
        var st = (QuestState)selected.State;
        bool hist = IsHistorical(st);
        bool dismissed = (selected.Flags & ReplicaQuestFlags.Dismissed) != 0;

        // Title
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0f, curY, viewDetail.width - 44f, 34f), selected.Name.Truncate(viewDetail.width - 44f));
        Text.Font = GameFont.Small;

        // Dismiss / Restore / Delete icon button
        Rect dismissRect = new(viewDetail.width - 36f, curY, 32f, 32f);
        Texture2D? icon = (!hist && dismissed) ? _resumeIcon : _dismissIcon;
        if (!canCancelPerm) GUI.color = Color.grey;
        if (icon != null && Widgets.ButtonImage(dismissRect, icon))
        {
            if (hist) SendEdit(selected.Id, "delete");
            else SendEdit(selected.Id, dismissed ? "undismiss" : "dismiss");
        }
        GUI.color = Color.white;
        if (Mouse.IsOver(dismissRect))
            TooltipHandler.TipRegion(dismissRect, canCancelPerm
                ? (hist ? "DeleteQuest".Translate() : (dismissed ? "UnDismissQuest".Translate() : "DismissQuest".Translate()))
                : RimText.Get("需「忽略/删除任务」权限"));

        curY += Text.LineHeight + 22f;
        float beforeButtonsY = curY;

        // Accept button when no choices exist
        if (st == QuestState.NotYetAccepted && selected.Choices.Count == 0)
        {
            Rect btn = new(0f, curY, 180f, 40f);
            bool canAccept = (selected.Flags & ReplicaQuestFlags.CanAccept) != 0 && canAcceptPerm;
            if (!canAccept) GUI.color = Color.grey;
            if (Widgets.ButtonText(btn, "AcceptQuest".Translate()))
                PromptAccept(selected, -1, (selected.Flags & ReplicaQuestFlags.RequiresAccepter) != 0);
            GUI.color = Color.white;
            if (!canAcceptPerm)
                TooltipHandler.TipRegion(btn, RimText.Get("需「自行接受任务」权限"));
            else if ((selected.Flags & ReplicaQuestFlags.CanAccept) == 0 && !string.IsNullOrEmpty(selected.UnmetReason))
                TooltipHandler.TipRegion(btn, selected.UnmetReason);
            curY += 44f;
        }

        // Right-aligned metadata
        float rightY = beforeButtonsY;
        if (st == QuestState.NotYetAccepted && selected.AcceptanceExpireTick > nowTick)
        {
            GUI.color = TimeLimitColor;
            Text.Anchor = TextAnchor.MiddleRight;
            Widgets.Label(new Rect(0f, rightY, viewDetail.width, 22f),
                "QuestExpiresIn".Translate((selected.AcceptanceExpireTick - nowTick).ToStringTicksToPeriod()));
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;
            rightY += 22f;
        }
        else if (st == QuestState.Ongoing && !string.IsNullOrEmpty(selected.ActiveExpiryInfo))
        {
            GUI.color = TimeLimitColor;
            Text.Anchor = TextAnchor.MiddleRight;
            float ih = Text.CalcHeight(selected.ActiveExpiryInfo, viewDetail.width);
            Widgets.Label(new Rect(0f, rightY, viewDetail.width, ih), selected.ActiveExpiryInfo);
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;
            rightY += ih;
        }
        if (!string.IsNullOrEmpty(selected.AccepterName) && selected.AcceptanceTick >= 0)
        {
            GUI.color = TimeLimitColor;
            Text.Anchor = TextAnchor.MiddleRight;
            Widgets.Label(new Rect(0f, rightY, viewDetail.width, 22f), string.Format(RimText.Get("接受者：{0}"), selected.AccepterName));
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;
            rightY += 22f;
        }
        curY = Math.Max(curY, rightY);

        // Outcome banner for historical quests
        if (hist)
        {
            string? outcome = st switch
            {
                QuestState.EndedOfferExpired => "QuestOutcomeInfo_OfferExpired".Translate(),
                QuestState.EndedUnknownOutcome or QuestState.EndedSuccess => "QuestOutcomeInfo_UnknownOrSuccess".Translate(),
                QuestState.EndedFailed => "QuestOutcomeInfo_Failed".Translate(),
                QuestState.EndedInvalid => "QuestOutcomeInfo_Invalid".Translate(),
                _ => null
            };
            if (!string.IsNullOrEmpty(outcome))
            {
                curY += 10f;
                Widgets.Label(new Rect(0f, curY, viewDetail.width, 24f), outcome);
                curY += 24f;
            }
        }

        // Description
        if (!string.IsNullOrEmpty(selected.Description))
        {
            curY += 12f;
            float dh = Text.CalcHeight(selected.Description, viewDetail.width);
            Widgets.Label(new Rect(0f, curY, viewDetail.width, dh), selected.Description);
            curY += dh;
        }

        // Unmet requirement box
        if (st == QuestState.NotYetAccepted && !string.IsNullOrEmpty(selected.UnmetReason))
        {
            curY += 14f;
            string msg = "QuestAcceptanceRequirementsDescription".Translate() + ":\n" + selected.UnmetReason;
            float mh = Text.CalcHeight(msg, viewDetail.width - 16f);
            Rect box = new(0f, curY, viewDetail.width, mh + 16f);
            Widgets.DrawBoxSolid(box, ReqBgColor);
            GUI.color = ReqTextColor;
            Widgets.Label(box.ContractedBy(8f), msg);
            GUI.color = ReqBorderColor;
            Widgets.DrawBox(box, 2);
            GUI.color = Color.white;
            curY += box.height;
        }

        // Reward choices
        if (selected.Choices.Count > 0)
        {
            curY += 14f;
            bool canAccept = (selected.Flags & ReplicaQuestFlags.CanAccept) != 0 && canAcceptPerm;
            for (int c = 0; c < selected.Choices.Count; c++)
            {
                var ch = selected.Choices[c];
                string text = ch.RewardLines.Count > 0 ? string.Join("、", ch.RewardLines) : RimText.Get("（奖励详情见任务描述）");
                if (ch.TotalMarketValue > 0f)
                    text += $"\n{"TotalValue".Translate(ch.TotalMarketValue.ToStringMoney("F0"))}";
                var resolvedDefs = new List<ThingDef>();
                for (int d = 0; d < ch.RewardDefs.Count; d++)
                {
                    var td = DefDatabase<ThingDef>.GetNamedSilentFail(ch.RewardDefs[d]);
                    if (td != null) resolvedDefs.Add(td);
                }
                float iconRowH = resolvedDefs.Count > 0 ? 28f : 0f;
                float textX = st == QuestState.NotYetAccepted ? 112f : 10f;
                float textW = viewDetail.width - textX - 10f;
                float cardH = Math.Max(42f, iconRowH + Text.CalcHeight(text, textW) + 16f);
                Rect card = new(0f, curY, viewDetail.width, cardH);
                Widgets.DrawBoxSolid(card, new Color(0.13f, 0.13f, 0.13f));
                if (st == QuestState.NotYetAccepted)
                {
                    Rect acceptBtn = new(card.x, card.y, 102f, card.height);
                    if (!canAccept) GUI.color = Color.grey;
                    if (Widgets.ButtonText(acceptBtn, "AcceptQuestFor".Translate() + ":"))
                        PromptAccept(selected, ch.Index, ch.RequiresAccepter);
                    GUI.color = Color.white;
                    if (!canAcceptPerm)
                        TooltipHandler.TipRegion(acceptBtn, RimText.Get("需「自行接受任务」权限"));
                }
                float contentY = card.y + 8f;
                if (resolvedDefs.Count > 0)
                {
                    float ix = card.x + textX;
                    for (int r = 0; r < resolvedDefs.Count && ix + 24f <= card.xMax - 6f; r++)
                    {
                        var td = resolvedDefs[r];
                        var ir = new Rect(ix, contentY, 22f, 22f);
                        try { Widgets.ThingIcon(ir, td); } catch { }
                        TooltipHandler.TipRegion(ir, td.LabelCap);
                        ix += 26f;
                    }
                    contentY += iconRowH;
                }
                Widgets.Label(new Rect(card.x + textX, contentY, textW, card.yMax - contentY - 4f), text);
                curY += cardH + 8f;
            }
        }

        // Jump to target on replica map and/or world map
        float jumpX = 0f;
        bool drewJump = false;
        if (selected.JumpCellX >= 0 && selected.JumpCellZ >= 0 && ReplicaClientManager.ActiveMap is { } repMap)
        {
            var jumpCell = new IntVec3(selected.JumpCellX, 0, selected.JumpCellZ);
            if (jumpCell.InBounds(repMap))
            {
                if (!drewJump) { curY += 12f; drewJump = true; }
                if (Widgets.ButtonText(new Rect(jumpX, curY, 160f, 26f), RimText.Get("跳转至任务目标")))
                {
                    Find.CameraDriver?.JumpToCurrentMapLoc(jumpCell);
                    Find.MainTabsRoot?.EscapeCurrentTab();
                }
                jumpX += 168f;
            }
        }
        if (selected.JumpWorldTileId >= 0)
        {
            if (!drewJump) { curY += 12f; drewJump = true; }
            if (Widgets.ButtonText(new Rect(jumpX, curY, 160f, 26f), RimText.Get("在世界地图查看")))
            {
                CameraJumper.TryJump(new GlobalTargetInfo(new PlanetTile(selected.JumpWorldTileId)));
                Find.MainTabsRoot?.EscapeCurrentTab();
            }
        }
        if (drewJump) curY += 30f;

        _lastDetailHeight = curY + 16f;
        Widgets.EndScrollView();
    }

    private static void DrawRow(Rect rect, ReplicaQuestEntry q, int nowTick)
    {
        var st = (QuestState)q.State;
        bool hist = IsHistorical(st);
        if (hist)
        {
            Rect bg = rect.ContractedBy(2f);
            Widgets.DrawRectFast(bg, st switch
            {
                QuestState.EndedSuccess => QuestCompletedColor,
                QuestState.EndedFailed => QuestFailedColor,
                _ => QuestExpiredColor
            });
        }
        if (_selectedId == q.Id)
            Widgets.DrawHighlightSelected(rect);

        Rect timeRect = new(rect.xMax - 39f, rect.y, 35f, rect.height);
        Rect ratingRect = new(timeRect.x - 60f, rect.y, 60f, rect.height);
        Rect nameRect = new(rect.x + 4f, rect.y, Math.Max(20f, rect.width - 99f), rect.height);

        Text.Anchor = TextAnchor.MiddleLeft;
        Widgets.Label(nameRect, q.Name.Truncate(nameRect.width));

        string shortTime = string.Empty;
        Color timeColor = Color.gray;
        if (st == QuestState.NotYetAccepted && q.AcceptanceExpireTick > 0)
        {
            int left = Math.Max(0, q.AcceptanceExpireTick - nowTick);
            shortTime = left.ToStringTicksToPeriod(allowSeconds: true, shortForm: true);
            timeColor = ColorLibrary.RedReadable;
        }
        else if (hist && q.CleanupTick >= 0)
        {
            shortTime = Math.Max(0, nowTick - q.CleanupTick).ToStringTicksToPeriod(allowSeconds: false, shortForm: true);
        }
        else if (q.AcceptanceTick >= 0)
        {
            shortTime = Math.Max(0, nowTick - q.AcceptanceTick).ToStringTicksToPeriod(allowSeconds: false, shortForm: true);
        }

        if (!string.IsNullOrEmpty(shortTime))
        {
            GUI.color = timeColor;
            Text.Anchor = TextAnchor.MiddleRight;
            Widgets.Label(timeRect, shortTime);
            GUI.color = Color.white;
        }

        if ((q.Flags & ReplicaQuestFlags.Dismissed) != 0 && !hist && _dismissedBadge != null)
            GUI.DrawTexture(new Rect(ratingRect.xMax - 20f, ratingRect.y + 8f, 15f, 15f), _dismissedBadge);
        else if ((q.Flags & ReplicaQuestFlags.Charity) != 0 && !hist && _charityIcon != null)
            GUI.DrawTexture(new Rect(ratingRect.x - 15f, ratingRect.y + 8f, 15f, 15f), _charityIcon);

        if (_ratingIcon != null)
        {
            int stars = Math.Clamp(q.ChallengeRating, 1, 5);
            for (int s = 0; s < stars; s++)
                GUI.DrawTexture(new Rect(ratingRect.xMax - 15 * (s + 1), ratingRect.y + 8f, 15f, 15f), _ratingIcon);
        }

        GenUI.ResetLabelAlign();
        if (Widgets.ButtonInvisible(rect))
        {
            _selectedId = q.Id;
            _detailScroll = Vector2.zero;
            SoundDefOf.Click?.PlayOneShotOnCamera();
        }
    }

    [HarmonyPatch(typeof(MainTabWindow_Quests), nameof(MainTabWindow_Quests.DoWindowContents))]
    private static class Patch_MirrorQuestsWindow
    {
        // A themed window may replace the vanilla tab at priority 800. Only
        // pure mirrors have a remote quest list. Leave all other tabs alone.
        [HarmonyPriority(Priority.First + 1)]
        public static bool Prefix(Rect __0)
        {
            if (!ReplicaClientManager.ShouldIsolatePureCoopReplica || !ReplicaClientManager.HasActiveReplica)
                return true;
            try
            {
                DrawMirrorWindow(__0);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 镜像任务面板绘制失败：{ex.Message}", 508699);
            }
            return false;
        }
    }
}
