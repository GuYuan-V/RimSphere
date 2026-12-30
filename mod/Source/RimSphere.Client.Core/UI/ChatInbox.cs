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

    // Resolve names and reply targets without consuming unrelated commands.
    internal static bool TryParseWhisperCommand(
        string input,
        IReadOnlyList<PlayerInfoDto> players,
        string localPlayerId,
        string lastWhisperPartnerId,
        out string targetPlayerId,
        out string targetDisplayName,
        out string body,
        out string error)
    {
        targetPlayerId = string.Empty;
        targetDisplayName = string.Empty;
        body = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(input)) return false;
        string trimmed = input.Trim();
        if (!trimmed.StartsWith('/')) return false;

        int firstSpace = trimmed.IndexOf(' ');
        string cmd = (firstSpace < 0 ? trimmed : trimmed[..firstSpace]).ToLowerInvariant();
        if (cmd is not ("/w" or "/msg" or "/tell" or "/whisper" or "/r"))
            return false;

        string rest = firstSpace < 0 ? string.Empty : trimmed[(firstSpace + 1)..].TrimStart();
        if (cmd == "/r")
        {
            if (rest.Length == 0)
            {
                error = RimText.Get("用法：/r 消息内容");
                return true;
            }
            if (string.IsNullOrWhiteSpace(lastWhisperPartnerId))
            {
                error = RimText.Get("暂无可回复的私聊对象，请使用 /w 玩家名 消息。");
                return true;
            }
            var partner = players.FirstOrDefault(p =>
                p.Online &&
                string.Equals(p.PlayerId, lastWhisperPartnerId, StringComparison.OrdinalIgnoreCase));
            if (partner == null)
            {
                error = RimText.Get("对方已离线，无法回复私聊。");
                return true;
            }
            targetPlayerId = partner.PlayerId;
            targetDisplayName = partner.DisplayName;
            body = rest;
            return true;
        }

        if (rest.Length == 0)
        {
            error = string.Format(RimText.Get("用法：{0} 玩家名 消息内容"), cmd);
            return true;
        }

        string nameToken;
        string msg;
        if (rest.StartsWith('"'))
        {
            int endQuote = rest.IndexOf('"', 1);
            if (endQuote <= 1)
            {
                error = string.Format(RimText.Get("用法：{0} \"玩家名\" 消息内容"), cmd);
                return true;
            }
            nameToken = rest[1..endQuote].Trim();
            msg = rest[(endQuote + 1)..].Trim();
        }
        else
        {
            int sp = rest.IndexOf(' ');
            if (sp <= 0)
            {
                error = string.Format(RimText.Get("用法：{0} 玩家名 消息内容"), cmd);
                return true;
            }
            nameToken = rest[..sp].Trim();
            msg = rest[(sp + 1)..].Trim();
        }

        if (nameToken.Length == 0 || msg.Length == 0)
        {
            error = string.Format(RimText.Get("用法：{0} 玩家名 消息内容"), cmd);
            return true;
        }

        var candidates = players
            .Where(p => p.Online && !string.Equals(p.PlayerId, localPlayerId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var exact = candidates.FirstOrDefault(p =>
            string.Equals(p.DisplayName, nameToken, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.PlayerId, nameToken, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            targetPlayerId = exact.PlayerId;
            targetDisplayName = exact.DisplayName;
            body = msg;
            return true;
        }

        var prefixMatches = candidates
            .Where(p => p.DisplayName.StartsWith(nameToken, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (prefixMatches.Count == 1)
        {
            targetPlayerId = prefixMatches[0].PlayerId;
            targetDisplayName = prefixMatches[0].DisplayName;
            body = msg;
            return true;
        }

        error = prefixMatches.Count > 1
            ? string.Format(RimText.Get("匹配到多个在线玩家（{0}），请输入完整昵称。"), string.Join("、", prefixMatches.Take(4).Select(p => p.DisplayName)))
            : string.Format(RimText.Get("未找到在线玩家「{0}」。"), nameToken);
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
        if (sender.Length == 0) sender = RimText.Get("玩家");
        if (chatVisible) MarkRead();
        else if (!self)
        {
            Unread = Math.Min(Unread + 1, HistoryLimit);
            _expires = nowMs + PreviewMs;
            string name = PlainText(sender, 16);
            // Only public chat is previewed outside the chat window.
            _preview = packet.ChatChannel switch
            {
                ChatChannel.Private => string.Format(RimText.Get("{0} 发来一条私信"), name),
                ChatChannel.Alliance => string.Format(RimText.Get("{0} 发来一条联盟消息"), name),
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
