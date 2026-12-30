using System.Text;
using System.Text.Json;
using RimSphere.Protocol;

namespace RimSphere.Server;

public sealed class AdminCommandProcessor
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private readonly RimSphereServerHost _host;

    public AdminCommandProcessor(RimSphereServerHost host)
    {
        _host = host;
    }

    // Check the caller's role before dispatching an admin action.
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
            "help" => (true, "Commands: /status, /players, /admins, /admin add|remove <id>, /kick <id>, /ban <id> [mins] [reason], /unban <id>, /mute <id> [mins], /role <id> <player|mod|admin|superadmin>, /reset-token <id>, /reset-world confirm, /audit [n], /lands, /release-tile <layer> <tile> <playerId> confirm, /prune <days>, /transfer-abort <txId>, /announce <msg>, /config get|set <json>, /modban list|add|remove [pkgId], /modallow list|add|remove [pkgId], /devmode on|off, /pvp [on|off], /verboselog [on|off]"),
            "status" => (true, _host.FormatStatusSummary()),
            "players" => HandlePlayers(),
            "admins" => Require(callerRole, PlayerRole.Admin, () => (true, string.Join("\n",
                _host.GetAdministratorNames().Select(p => $"{p.Key} | {(p.Value.Length == 0 ? "尚未登录" : p.Value)}")))),
            "admin" => Require(callerRole, PlayerRole.SuperAdmin, () => HandleAdmin(parts, callerId)),
            "kick" => Require(callerRole, PlayerRole.Moderator, () => HandleKick(parts, callerId)),
            "ban" => Require(callerRole, PlayerRole.Admin, () => HandleBan(parts)),
            "unban" => Require(callerRole, PlayerRole.Admin, () => HandleUnban(parts)),
            "mute" => Require(callerRole, PlayerRole.Moderator, () => HandleMute(parts)),
            "role" => Require(callerRole, PlayerRole.SuperAdmin, () => HandleRole(parts)),
            "reset-token" => Require(callerRole, PlayerRole.Admin, () => HandleResetToken(parts)),
            "reset-world" => Require(callerRole, PlayerRole.SuperAdmin, () => HandleResetWorld(parts, callerId)),
            "audit" => Require(callerRole, PlayerRole.Admin, () => HandleAudit(parts)),
            "lands" => Require(callerRole, PlayerRole.Admin, () => (true, string.Join("\n",
                _host.Database.GetLandClaims().Select(h => $"{h.Site.Layer} {h.Site.Tile} | {h.Player} | {h.Owner} | {h.Name}")))),
            "release-tile" => Require(callerRole, PlayerRole.Admin, () => _host.AdminReleaseTile(parts,callerId)),
            "prune" => Require(callerRole, PlayerRole.Admin, () => HandlePrune(parts)),
            "transfer-abort" => Require(callerRole, PlayerRole.Admin, () => HandleTransferAbort(parts)),
            "announce" => Require(callerRole, PlayerRole.Moderator, () => HandleAnnounce(trimmed)),
            "config" => Require(callerRole, PlayerRole.Admin, () => HandleConfig(trimmed, parts, callerId)),
            "modban" => Require(callerRole, PlayerRole.Admin, () => HandleModList(parts, isBan: true, callerId)),
            "modallow" => Require(callerRole, PlayerRole.Admin, () => HandleModList(parts, isBan: false, callerId)),
            "devmode" => Require(callerRole, PlayerRole.Admin, () => HandleDevMode(parts, callerId)),
            "pvp" => Require(callerRole, PlayerRole.Admin, () => HandlePvpMode(parts, callerId)),
            "verboselog" => Require(callerRole, PlayerRole.Admin, () => HandleVerboseLog(parts, callerId)),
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

    private (bool, string) HandleAdmin(string[] parts, string callerId)
    {
        if (parts.Length < 3)
            return (false, "用法：/admin add <玩家ID或SteamID64> | /admin remove <玩家ID>");
        string action = parts[1].ToLowerInvariant();
        if (action == "add")
            return _host.SetPlayerAdminRole(parts[2], isAdmin: true, callerId);
        if (action is "remove" or "del" or "rm")
            return _host.SetPlayerAdminRole(parts[2], isAdmin: false, callerId);
        return (false, "用法：/admin add <玩家ID或SteamID64> | /admin remove <玩家ID>");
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
        bool ok = _host.SetAccountRole(parts[1], role.Value);
        return ok ? (true, $"Updated {parts[1]} to {role.Value}.") : (false, $"Player '{parts[1]}' not found.");
    }

    private (bool, string) HandleResetToken(string[] parts)
    {
        if (parts.Length < 2) return (false, "Usage: /reset-token <playerId>");
        bool ok = _host.Database.ResetPlayerAuthToken(parts[1]);
        return ok
            ? (true, $"已重置 {parts[1]} 的登录令牌。该玩家下次登录时将自动签发新令牌，原有角色、信誉与殖民地保留不变。")
            : (false, $"未找到玩家 '{parts[1]}'。");
    }

    private (bool, string) HandleResetWorld(string[] parts, string callerId)
    {
        if (parts.Length < 2 || !parts[1].Equals("confirm", StringComparison.OrdinalIgnoreCase))
            return (false, "警告：此操作将清空所有殖民地、外交、交易所与世界参数（保留玩家账号与权限）。确认请执行：/reset-world confirm");
        return _host.ResetWorldAndSaveData(callerId);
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
        _host.BroadcastSettlementList(landChanged: true);
        return (true, $"Pruned {pruned} inactive settlements (> {days} days).");
    }

    private (bool, string) HandleTransferAbort(string[] parts)
    {
        if (parts.Length < 2) return (false, "Usage: /transfer-abort <transferId>");
        bool ok = _host.TryAbortUndispatched(parts[1]);
        return ok ? (true, $"Aborted transfer {parts[1]}.") : (false, $"Transfer '{parts[1]}' not found, already dispatched or a final return.");
    }

    private (bool, string) HandleAnnounce(string trimmed)
    {
        int idx = trimmed.IndexOf(' ');
        if (idx < 0 || idx + 1 >= trimmed.Length) return (false, "Usage: /announce <message>");
        string msg = trimmed[(idx + 1)..].Trim();
        _host.BroadcastSystemNotice("ANNOUNCE", msg, isWarning: false);
        return (true, "Announcement broadcast.");
    }

    // Parse configuration updates separately from read requests.
    private (bool, string) HandleConfig(string trimmed, string[] parts, string callerId)
    {
        if (parts.Length < 2) return (false, "Usage: /config get | /config set <json>");
        string sub = parts[1].ToLowerInvariant();
        if (sub == "get")
            return (true, JsonSerializer.Serialize(_host.Config.ToLiveDto(_host.GetKnownPlayersSnapshot(), _host.IsWorldInitialized, _host.FormatWorldSummary()), JsonOpts));
        if (sub == "set")
        {
            int idx = trimmed.IndexOf("set", StringComparison.OrdinalIgnoreCase);
            if (idx < 0 || idx + 3 >= trimmed.Length) return (false, "Usage: /config set <json>");
            string json = trimmed[(idx + 3)..].Trim();
            try
            {
                var dto = JsonSerializer.Deserialize<ServerLiveConfigDto>(json, JsonOpts);
                if (dto == null) return (false, "Invalid config JSON.");
                return _host.ApplyLiveConfigUpdate(dto, callerId);
            }
            catch (Exception ex)
            {
                return (false, $"Invalid config JSON: {ex.Message}");
            }
        }
        return (false, "Usage: /config get | /config set <json>");
    }

    // Route package edits to the allow or block list.
    private (bool, string) HandleModList(string[] parts, bool isBan, string callerId)
    {
        string cmdName = isBan ? "/modban" : "/modallow";
        var set = isBan ? _host.Config.ModPolicy.BlockedModIds : _host.Config.ModPolicy.ClientOptionalAllowlist;
        string title = isBan ? "禁用模组" : "客户端可选白名单模组";
        if (parts.Length < 2 || parts[1].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new StringBuilder();
            if (set.Count == 0) sb.Append($"{title}（全局）：无。");
            else sb.Append($"{title}（全局 {set.Count}）：{string.Join(", ", set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}");
            if (isBan && _host.Config.ModPolicy.ScopedBlockedMods.Count > 0)
            {
                sb.AppendLine();
                sb.Append($"按玩家禁用（{_host.Config.ModPolicy.ScopedBlockedMods.Count}）：");
                sb.Append(string.Join("；", _host.Config.ModPolicy.ScopedBlockedMods
                    .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kv => $"{kv.Key}=[{string.Join(",", kv.Value.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))}]")));
            }
            return (true, sb.ToString());
        }
        if (parts.Length < 3)
            return (false, isBan
                ? "Usage: /modban list | add <packageId> [p1,p2,...] | remove <packageId> [playerId]"
                : $"Usage: {cmdName} list | add <packageId> | remove <packageId>");
        string action = parts[1].ToLowerInvariant();
        string pkg = parts[2].Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(pkg)) return (false, "PackageId cannot be empty.");

        if (isBan && parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3]))
        {
            var players = parts[3].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (action == "add")
            {
                if (set.Contains(pkg))
                    return (false, $"{pkg} 已在全局禁用名单中，请先移除全局禁用后再设置指定玩家。");
                if (!_host.Config.ModPolicy.ScopedBlockedMods.TryGetValue(pkg, out var targets))
                    _host.Config.ModPolicy.ScopedBlockedMods[pkg] = targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in players) targets.Add(p);
                bool saved = _host.Config.SaveIfBound();
                _host.Database.WriteAudit("INFO", "MOD_BAN", callerId, $"add {pkg} players={string.Join(",", players)}");
                int kicked = _host.EnforceBlockedModsOnConnectedClients();
                return (true, $"已对指定玩家（{string.Join(", ", players)}）禁用 {pkg}{(saved ? "（已保存）" : "")}{(kicked > 0 ? $"，已断开 {kicked} 名玩家" : "")}。");
            }
            if (action is "remove" or "del" or "rm")
            {
                if (!_host.Config.ModPolicy.ScopedBlockedMods.TryGetValue(pkg, out var targets))
                    return (false, $"{pkg} 没有按玩家禁用记录。");
                int removedCount = 0;
                foreach (var p in players)
                    if (targets.Remove(p)) removedCount++;
                if (targets.Count == 0) _host.Config.ModPolicy.ScopedBlockedMods.Remove(pkg);
                if (removedCount == 0) return (false, $"{pkg} 的禁用列表中未找到指定玩家。");
                bool saved = _host.Config.SaveIfBound();
                _host.Database.WriteAudit("INFO", "MOD_BAN", callerId, $"remove {pkg} players={string.Join(",", players)}");
                return (true, $"已从 {pkg} 的按玩家禁用列表移除 {removedCount} 人{(saved ? "（已保存）" : "")}。");
            }
        }

        if (action == "add")
        {
            set.Add(pkg);
            if (isBan) _host.Config.ModPolicy.ScopedBlockedMods.Remove(pkg);
            bool saved = _host.Config.SaveIfBound();
            _host.Database.WriteAudit("INFO", isBan ? "MOD_BAN" : "MOD_ALLOW", callerId, $"{action} {pkg}");
            int kicked = isBan ? _host.EnforceBlockedModsOnConnectedClients() : 0;
            return (true, $"已将 {pkg} 加入{title}{(saved ? "（已保存）" : "")}{(kicked > 0 ? $"，已断开 {kicked} 名使用该模组的玩家" : "")}。");
        }
        if (action is "remove" or "del" or "rm")
        {
            bool removed = set.Remove(pkg);
            bool removedScoped = isBan && _host.Config.ModPolicy.ScopedBlockedMods.Remove(pkg);
            if (!removed && !removedScoped) return (false, $"{pkg} 不在{title}中。");
            bool saved = _host.Config.SaveIfBound();
            _host.Database.WriteAudit("INFO", isBan ? "MOD_BAN" : "MOD_ALLOW", callerId, $"{action} {pkg}");
            return (true, $"已将 {pkg} 从{title}移除{(saved ? "（已保存）" : "")}。");
        }
        return (false, isBan
            ? "Usage: /modban list | add <packageId> [p1,p2,...] | remove <packageId> [playerId]"
            : $"Usage: {cmdName} list | add <packageId> | remove <packageId>");
    }

    // Apply the developer-mode rule to the current session.
    private (bool, string) HandleDevMode(string[] parts, string callerId)
    {
        if (parts.Length < 2)
            return (true, $"普通玩家开发者模式：{( _host.Config.BlockDevMode ? "已禁止" : "允许")}（用法：/devmode on|off）");
        string mode = parts[1].ToLowerInvariant();
        bool block = mode switch
        {
            "off" or "block" or "deny" or "false" or "0" => true,
            "on" or "allow" or "true" or "1" => false,
            _ => _host.Config.BlockDevMode
        };
        if (mode is not ("off" or "block" or "deny" or "false" or "0" or "on" or "allow" or "true" or "1"))
            return (false, "Usage: /devmode on | off");
        _host.Config.BlockDevMode = block;
        _host.Config.SaveIfBound();
        _host.Database.WriteAudit("INFO", "DEVMODE_POLICY", callerId, $"BlockDevMode={block}");
        _host.BroadcastDeveloperPolicy();
        return (true, block ? "已禁止普通玩家使用开发者模式（已实时同步给所有在线玩家）。" : "已允许玩家使用开发者模式（已实时同步给所有在线玩家）。");
    }

    private (bool, string) HandlePvpMode(string[] parts, string callerId)
    {
        if (parts.Length < 2)
            return (true, $"当前服务器模式：{(_host.Config.AllowPvpWar ? "敌对模式（允许互相进攻）" : "和平模式（禁止玩家间进攻）")}（用法：/pvp on|off）");
        string mode = parts[1].ToLowerInvariant();
        bool enable;
        if (mode is "on" or "hostile" or "pvp" or "true" or "1") enable = true;
        else if (mode is "off" or "peace" or "false" or "0") enable = false;
        else return (false, "Usage: /pvp on | off");
        _host.Config.AllowPvpWar = enable;
        _host.Config.SaveIfBound();
        _host.Database.WriteAudit("INFO", "PVP_POLICY", callerId, $"AllowPvpWar={enable}");
        _host.BroadcastPvpPolicy();
        return (true, enable
            ? "已切换为全局敌对模式（允许玩家间空投/穿梭机互相进攻，已实时同步）。"
            : "已切换为全局和平模式（禁止玩家间互相进攻，已实时同步）。");
    }

    private (bool, string) HandleVerboseLog(string[] parts, string callerId)
    {
        if (parts.Length < 2)
            return (true, $"详细日志：{(_host.Config.VerboseLogs ? "已开启" : "已关闭")}（用法：/verboselog on|off）");
        string mode = parts[1].ToLowerInvariant();
        bool enable;
        if (mode is "on" or "true" or "1") enable = true;
        else if (mode is "off" or "false" or "0") enable = false;
        else return (false, "Usage: /verboselog on | off");
        _host.Config.VerboseLogs = enable;
        bool saved = _host.Config.SaveIfBound();
        _host.Database.WriteAudit("INFO", "VERBOSE_LOG", callerId, $"VerboseLogs={enable}");
        return (true, enable
            ? $"已开启详细联机日志{(saved ? "（已保存）" : "")}。"
            : $"已关闭详细联机日志{(saved ? "（已保存）" : "")}。");
    }
}
