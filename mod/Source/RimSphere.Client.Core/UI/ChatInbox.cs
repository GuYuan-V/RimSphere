using System.Globalization;
using System.Text;
using RimSphere.Protocol;

namespace RimSphere.Client.UI;

/// <summary>One replaceable preview, with unread state independent of game ticks and HUD visibility.</summary>
internal sealed class ChatInbox
{
    internal const int PreviewMs = 8000;
    internal const int HistoryLimit = 200;
    internal int Unread { get; private set; }
    internal string Badge => Unread > 99 ? "99+" : Unread.ToString(CultureInfo.InvariantCulture);
    private string? _preview;
    private long _expires;

    internal readonly record struct Line(string Sender, string Body);

    // Both the window's Accept binding and an unbound keypad Enter can reach this
    // path. Clear only a queued message, so the same keystroke cannot send twice.
    internal static bool Submit(ref string draft, string? composing, Func<string, bool> send)
    {
        if (!string.IsNullOrEmpty(composing) || string.IsNullOrWhiteSpace(draft) || !send(draft.Trim())) return false;
        draft = string.Empty;
        return true;
    }

    internal Line? Accept(ChatBroadcastPacket packet, string localId, bool chatVisible, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(localId) || string.IsNullOrWhiteSpace(packet.SenderId) ||
            packet.ChatChannel is not (ChatChannel.Global or ChatChannel.Alliance or ChatChannel.Private)) return null;
        bool self = string.Equals(packet.SenderId, localId, StringComparison.OrdinalIgnoreCase);
        if (packet.ChatChannel == ChatChannel.Private && (string.IsNullOrWhiteSpace(packet.TargetPlayerId) ||
            (!self && !string.Equals(packet.TargetPlayerId, localId, StringComparison.OrdinalIgnoreCase)))) return null;

        string text = PlainText(packet.Text, 500);
        if (text.Length == 0) return null;
        string sender = PlainText(packet.SenderName, 40);
        if (sender.Length == 0) sender = "玩家";
        if (chatVisible) MarkRead();
        else if (!self)
        {
            Unread = Math.Min(Unread + 1, HistoryLimit);
            _expires = nowMs + PreviewMs;
            string name = PlainText(sender, 16);
            // Only public chat is previewed outside the chat window.
            _preview = packet.ChatChannel switch
            {
                ChatChannel.Private => $"{name} 发来一条私信",
                ChatChannel.Alliance => $"{name} 发来一条联盟消息",
                _ => $"{name}  {PlainText(text, 48)}"
            };
        }
        return new Line(sender, text);
    }

    internal string? Preview(long nowMs)
    {
        if (nowMs >= _expires) _preview = null;
        return _preview;
    }

    internal void MarkRead()
    {
        Unread = 0;
        _preview = null;
        _expires = 0;
    }

    private static bool IsInvisible(int code) => code is 0x061C or 0x200B or 0x200E or 0x200F or 0xFEFF
        or >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069;

    private static bool IsPlain(string value)
    {
        foreach (char c in value)
            if (c is '<' or '>' || char.IsWhiteSpace(c) || char.IsControl(c) || char.IsSurrogate(c) || IsInvisible(c))
                return false;
        return true;
    }

    // Unity interprets <tags> in labels. Keep them literal and prevent forged lines or bidi overrides.
    internal static string PlainText(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || maxLength <= 0) return string.Empty;
        // Normal names are drawn every frame. Leave them allocation-free.
        if (value.Length <= maxLength && IsPlain(value)) return value;
        var result = new StringBuilder(Math.Min(value.Length, maxLength));
        bool spaced = true;
        foreach (var rune in value.EnumerateRunes())
        {
            int code = rune.Value;
            if (IsInvisible(code)) continue;
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                if (!spaced) result.Append(' ');
                spaced = true;
            }
            else
            {
                if (code is '<' or '>') result.Append(code == '<' ? '＜' : '＞');
                else if (rune.IsBmp) result.Append((char)code);
                else result.Append(rune.ToString());
                spaced = false;
            }
            if (result.Length > maxLength)
            {
                int end = maxLength;
                if (char.IsHighSurrogate(result[end - 1])) end--;
                return result.ToString(0, end).TrimEnd() + "…";
            }
        }
        return result.ToString().TrimEnd();
    }
}
