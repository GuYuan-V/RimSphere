using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimWorld;
using Verse;

namespace RimSphere.Client.Compat;

/// <summary>
/// Projects host-synced quests (ReplicaQuestSync) into UI Rethemed - Notifications'
/// CalendarSource_Quests on PureCoop replicas so quest deadlines appear on the Calendar tab.
/// Pure runtime reflection — zero hard dependency on UIRethemedNotifications.
/// </summary>
[HarmonyPatch]
internal static class CalendarCompat
{
    private static Type? _eventType;
    private static FieldInfo? _tickField;
    private static FieldInfo? _labelField;
    private static FieldInfo? _shortLabelField;
    private static FieldInfo? _detailField;
    private static FieldInfo? _clickField;

    private static MethodBase? TargetMethod()
    {
        var srcType = AccessTools.TypeByName("UIRethemed.Notifications.CalendarSource_Quests");
        _eventType = AccessTools.TypeByName("UIRethemed.Notifications.CalendarEvent");
        if (srcType == null || _eventType == null) return null;
        _tickField = AccessTools.Field(_eventType, "tick");
        _labelField = AccessTools.Field(_eventType, "label");
        _shortLabelField = AccessTools.Field(_eventType, "shortLabel");
        _detailField = AccessTools.Field(_eventType, "detail");
        _clickField = AccessTools.Field(_eventType, "click");
        return AccessTools.Method(srcType, "Collect", [typeof(int), typeof(List<>).MakeGenericType(_eventType)]);
    }

    private static bool Prepare() => TargetMethod() != null;

    private static void Postfix(int __0, object __1)
    {
        if (!ReplicaClientManager.ShouldIsolatePureCoopReplica || _eventType == null || __1 is not System.Collections.IList into)
            return;

        int now = Find.TickManager?.TicksGame ?? 0;
        var synced = ReplicaQuestSync.SnapshotSynced();
        for (int i = 0; i < synced.Count; i++)
        {
            var q = synced[i];
            if ((q.Flags & Protocol.ReplicaQuestFlags.Dismissed) != 0) continue;
            var state = (QuestState)q.State;
            if (state is not (QuestState.NotYetAccepted or QuestState.Ongoing)) continue;

            int dueTick = state == QuestState.NotYetAccepted ? q.AcceptanceExpireTick : q.CleanupTick;
            if (dueTick <= now || dueTick > __0) continue;

            try
            {
                object? ev = Activator.CreateInstance(_eventType);
                if (ev == null) continue;
                string name = ColoredText.StripTags(q.Name ?? string.Empty);
                string label = state == QuestState.NotYetAccepted ? string.Format(RimText.Get("任务到期：{0}"), name) : name;
                string detailText = string.IsNullOrEmpty(q.ActiveExpiryInfo) ? q.Description : q.ActiveExpiryInfo;
                int questId = q.Id;

                _tickField?.SetValue(ev, dueTick);
                _labelField?.SetValue(ev, label);
                _shortLabelField?.SetValue(ev, name);
                _detailField?.SetValue(ev, (Func<string>)(() => detailText));
                _clickField?.SetValue(ev, (Action)(() => ReplicaQuestSync.OpenQuestInTab(questId)));
                into.Add(ev);
            }
            catch { }
        }
    }
}
