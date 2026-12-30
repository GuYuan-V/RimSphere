using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

internal static class ChatAlerts
{
    private static readonly ChatInbox Inbox = new();
    private static (string Address, string ServerName, string Player) _session;
    internal static int Unread => Inbox.Unread;
    internal static string Badge => Inbox.Badge;
    internal static int HistoryVersion { get; private set; }
    internal static string LastWhisperPartnerId { get; private set; } = string.Empty;
    internal static string LastWhisperPartnerName { get; private set; } = string.Empty;

    internal static void RememberWhisperPartner(string playerId, string displayName)
    {
        if (string.IsNullOrWhiteSpace(playerId)) return;
        LastWhisperPartnerId = playerId;
        LastWhisperPartnerName = string.IsNullOrWhiteSpace(displayName) ? playerId : displayName;
    }

    internal static void Clear()
    {
        Inbox.MarkRead();
        if (!RimSphereRuntime.Welcomed) return;
        var next = (RimSphereMod.Settings.LastServerAddress, RimSphereRuntime.ServerName, RimSphereRuntime.LocalPlayerId);
        if (next == _session) return;
        _session = next;
        LastWhisperPartnerId = string.Empty;
        LastWhisperPartnerName = string.Empty;
        RimSphereRuntime.ChatHistory.Clear();
        HistoryVersion++;
    }

    internal static void Receive(ChatBroadcastPacket packet)
    {
        if (!RimSphereRuntime.Welcomed) return;
        var line = Inbox.Accept(packet, RimSphereRuntime.LocalPlayerId, RimSphereMainTabWindow.IsChatVisible,
            Environment.TickCount64);
        if (line == null) return;
        string targetName = string.Empty;
        if (packet.ChatChannel == ChatChannel.Private && !string.IsNullOrWhiteSpace(packet.TargetPlayerId))
        {
            targetName = RimSphereRuntime.Players.FirstOrDefault(p =>
                string.Equals(p.PlayerId, packet.TargetPlayerId, StringComparison.OrdinalIgnoreCase))?.DisplayName
                ?? packet.TargetPlayerId;
            bool self = string.Equals(packet.SenderId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);
            if (self) RememberWhisperPartner(packet.TargetPlayerId, targetName);
            else RememberWhisperPartner(packet.SenderId, line.Value.Sender);
        }
        var history = RimSphereRuntime.ChatHistory;
        history.Add(new ChatLogEntry(
            packet.ChatChannel,
            line.Value.Sender,
            line.Value.Body,
            packet.UnixTime,
            packet.SenderId,
            packet.TargetPlayerId,
            targetName));
        if (history.Count > ChatInbox.HistoryLimit) history.RemoveAt(0);
    }

    internal static void MarkRead() => Inbox.MarkRead();

    internal static void Draw()
    {
        if (!RimSphereMod.Settings.ShowChatPopups) return;
        if (Unread == 0 || !RimSphereRuntime.IsConnected || Inbox.Preview(Environment.TickCount64) is not { } preview ||
            RimSphereMainTabWindow.IsChatVisible) return;
        float width = Math.Min(418f, Verse.UI.screenWidth - 16f);
        var box = new Rect((Verse.UI.screenWidth - width) / 2f, 110f, width, 54f);
        bool hover = Mouse.IsOver(box) && !Find.WindowStack.MouseObscuredNow;
        var font = Text.Font;
        var anchor = Text.Anchor;
        var color = GUI.color;
        try
        {
            GUI.color = Color.white;
            Widgets.DrawBoxSolidWithOutline(box, new Color(0.045f, 0.09f, 0.14f, 0.96f),
                hover ? Color.white : new Color(0.38f, 0.72f, 0.92f), 1);
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = new Color(0.61f, 0.85f, 1f);
            Widgets.Label(new Rect(box.x + 10f, box.y + 2f, width - 102f, 21f), string.Format(RimText.Get("星环聊天 · {0} 条未读"), Badge));
            Text.Anchor = TextAnchor.MiddleRight;
            Widgets.Label(new Rect(box.xMax - 88f, box.y + 2f, 78f, 21f), RimText.Get("点击查看"));
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = Color.white;
            Widgets.Label(new Rect(box.x + 10f, box.y + 22f, width - 20f, 26f), preview.Truncate(width - 24f));
        }
        finally
        {
            Text.Font = font;
            Text.Anchor = anchor;
            GUI.color = color;
        }
        if (hover && Find.WindowStack.CurrentWindowGetsInput && Event.current.type == EventType.MouseDown &&
            Event.current.button == 0)
        {
            Event.current.Use();
            RimSphereMainTabWindow.OpenChat();
        }
    }
}

// Keep the count discoverable after the preview expires, even with the online HUD hidden.
[HarmonyPatch(typeof(MainButtonWorker), nameof(MainButtonWorker.DoButton))]
internal static class Patch_RimSphereChatBadge
{
    private static void Postfix(MainButtonWorker __instance, Rect __0)
    {
        if (ChatAlerts.Unread == 0 || __instance.def != RimSphereDefOf.RimSphere_MainButton) return;
        float w = ChatAlerts.Unread > 9 ? 24f : 16f;
        var badge = new Rect(__0.xMax - w, __0.y, w, 16f);
        var font = Text.Font;
        var anchor = Text.Anchor;
        var color = GUI.color;
        try
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = Color.white;
            Widgets.DrawBoxSolid(badge, new Color(0.76f, 0.2f, 0.12f));
            Widgets.Label(badge, ChatAlerts.Badge);
        }
        finally
        {
            Text.Font = font;
            Text.Anchor = anchor;
            GUI.color = color;
        }
    }
}
