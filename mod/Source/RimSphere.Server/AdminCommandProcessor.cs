using System.Text;
using RimSphere.Protocol;

namespace RimSphere.Server;

public sealed class AdminCommandProcessor
{
    private readonly RimSphereServerHost _host;

    public AdminCommandProcessor(RimSphereServerHost host)
    {
        _host = host;
    }

    public (bool Ok, string Output) Execute(PlayerRole callerRole, string callerId, string rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
            return (false, "Empty command. Type /help.");

        string trimmed = rawLine.Trim();
        if (trimmed.StartsWith('/')) trimmed = trimmed[1..];
        string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return (false, "Empty command.");

        string cmd = parts[0].ToLowerInvariant();
        return cmd switch
        {
            "help" => (true, "Commands: /status, /players, /kick <id>, /ban <id> [mins] [reason], /unban <id>, /mute <id> [mins], /role <id> <player|mod|admin|superadmin>, /audit [n], /prune <days>, /transfer-abort <txId>, /announce <msg>"),
            "status" => (true, _host.FormatStatusSummary()),
            "players" => HandlePlayers(),
            "kick" => Require(callerRole, PlayerRole.Moderator, () => HandleKick(parts, callerId)),
            "ban" => Require(callerRole, PlayerRole.Admin, () => HandleBan(parts)),
            "unban" => Require(callerRole, PlayerRole.Admin, () => HandleUnban(parts)),
            "mute" => Require(callerRole, PlayerRole.Moderator, () => HandleMute(parts)),
            "role" => Require(callerRole, PlayerRole.SuperAdmin, () => HandleRole(parts)),
            "audit" => Require(callerRole, PlayerRole.Admin, () => HandleAudit(parts)),
            "prune" => Require(callerRole, PlayerRole.Admin, () => HandlePrune(parts)),
            "transfer-abort" => Require(callerRole, PlayerRole.Admin, () => HandleTransferAbort(parts)),
            "announce" => Require(callerRole, PlayerRole.Moderator, () => HandleAnnounce(trimmed)),
            _ => (false, $"Unknown command '{cmd}'. Type /help.")
        };
    }

    private static (bool, string) Require(PlayerRole role, PlayerRole minRole, Func<(bool, string)> action)
    {
        if (role < minRole)
            return (false, $"Permission denied: requires {minRole} (you are {role}).");
        return action();
    }

    private (bool, string) HandlePlayers()
    {
        var list = _host.GetOnlinePlayersSnapshot();
        if (list.Count == 0) return (true, "No online players.");
        var sb = new StringBuilder();
        foreach (var p in list)
            sb.AppendLine($"{p.PlayerId} | {p.DisplayName} | role={p.Role} | mode={p.Mode} | ping={p.PingMs}ms");
        return (true, sb.ToString().TrimEnd());
    }

    private (bool, string) HandleKick(string[] parts, string callerId)
    {
        if (parts.Length < 2) return (false, "Usage: /kick <playerId> [reason]");
        string reason = parts.Length > 2 ? string.Join(' ', parts[2..]) : $"Kicked by {callerId}";
        bool ok = _host.KickPlayer(parts[1], reason);
        return ok ? (true, $"Kicked {parts[1]}.") : (false, $"Player '{parts[1]}' is not online.");
    }

    private (bool, string) HandleBan(string[] parts)
    {
        if (parts.Length < 2) return (false, "Usage: /ban <playerId> [minutes|-1] [reason]");
        string target = parts[1];
        long minutes = parts.Length >= 3 && long.TryParse(parts[2], out long m) ? m : -1;
        string reason = parts.Length >= 4 ? string.Join(' ', parts[3..]) : "Banned by administrator";
        long until = minutes < 0 ? -1 : DateTimeOffset.UtcNow.ToUnixTimeSeconds() + minutes * 60;
        _host.Database.SetBan(target, until, reason);
        _host.KickPlayer(target, $"Banned: {reason}");
        return (true, $"Banned {target} (until={until}).");
    }

    private (bool, string) HandleUnban(string[] parts)
    {
        if (parts.Length < 2) return (false, "Usage: /unban <playerId>");
        _host.Database.SetBan(parts[1], 0, string.Empty);
        return (true, $"Unbanned {parts[1]}.");
    }

    private (bool, string) HandleMute(string[] parts)
    {
        if (parts.Length < 2) return (false, "Usage: /mute <playerId> [minutes]");
        long minutes = parts.Length >= 3 && long.TryParse(parts[2], out long m) ? m : 30;
        long until = minutes <= 0 ? 0 : DateTimeOffset.UtcNow.ToUnixTimeSeconds() + minutes * 60;
        _host.Database.SetMute(parts[1], until);
        return (true, until == 0 ? $"Unmuted {parts[1]}." : $"Muted {parts[1]} for {minutes} minutes.");
    }

    private (bool, string) HandleRole(string[] parts)
    {
        if (parts.Length < 3) return (false, "Usage: /role <playerId> <player|mod|admin|superadmin>");
        PlayerRole? role = parts[2].ToLowerInvariant() switch
        {
            "player" => PlayerRole.Player,
            "mod" or "moderator" => PlayerRole.Moderator,
            "admin" => PlayerRole.Admin,
            "superadmin" => PlayerRole.SuperAdmin,
            _ => null
        };
        if (role == null) return (false, "Invalid role.");
        bool ok = _host.Database.SetRole(parts[1], role.Value);
        return ok ? (true, $"Updated {parts[1]} to {role.Value}.") : (false, $"Player '{parts[1]}' not found.");
    }

    private (bool, string) HandleAudit(string[] parts)
    {
        int limit = parts.Length >= 2 && int.TryParse(parts[1], out int n) ? n : 15;
        var logs = _host.Database.GetRecentAuditLogs(limit);
        if (logs.Count == 0) return (true, "No audit entries.");
        var sb = new StringBuilder();
        foreach (var e in logs)
            sb.AppendLine($"#{e.Id} [{e.Severity}][{e.Category}] ({e.PlayerId}) {e.Detail}");
        return (true, sb.ToString().TrimEnd());
    }

    private (bool, string) HandlePrune(string[] parts)
    {
        if (parts.Length < 2 || !int.TryParse(parts[1], out int days) || days < 1)
            return (false, "Usage: /prune <inactiveDays>");
        int pruned = _host.Database.PruneInactiveSettlements(days);
        _host.BroadcastSettlementList();
        return (true, $"Pruned {pruned} inactive settlements (> {days} days).");
    }

    private (bool, string) HandleTransferAbort(string[] parts)
    {
        if (parts.Length < 2) return (false, "Usage: /transfer-abort <transferId>");
        bool ok = _host.Database.AbortTransferByAdmin(parts[1], "Aborted via admin command");
        return ok ? (true, $"Aborted transfer {parts[1]}.") : (false, $"Transfer '{parts[1]}' not found or already committed.");
    }

    private (bool, string) HandleAnnounce(string trimmed)
    {
        int idx = trimmed.IndexOf(' ');
        if (idx < 0 || idx + 1 >= trimmed.Length) return (false, "Usage: /announce <message>");
        string msg = trimmed[(idx + 1)..].Trim();
        _host.BroadcastSystemNotice("ANNOUNCE", msg, isWarning: false);
        return (true, "Announcement broadcast.");
    }
}
