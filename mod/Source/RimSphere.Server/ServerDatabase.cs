using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RimSphere.Protocol;
using RimSphere.Transport;

namespace RimSphere.Server;

public sealed record AuthResult(
    bool Ok,
    RejectReason RejectReason,
    string Detail,
    string PlayerId,
    string IssuedToken,
    PlayerRole Role,
    int Reputation,
    bool SaveRollbackDetected);

public sealed record EscrowPreparationResult(
    bool Ok,
    string TransferId,
    TransferState State,
    string Reason);

public sealed record PendingDeliveryRecord(
    string TransferId,
    TransferKind Kind,
    string FromPlayerId,
    string FromPlayerName,
    string Summary,
    List<string> PawnUids,
    byte[] PayloadBlob,
    bool HostCanControl = false);

public sealed record AuditEntry(
    long Id,
    long UnixTime,
    string Severity,
    string Category,
    string PlayerId,
    string Detail);

public sealed record ExchangeBuyOutcome(
    bool Success,
    string Message,
    int RefundSilver,
    PendingDeliveryRecord? BuyerDelivery,
    PendingDeliveryRecord? SellerSilverDelivery,
    string SellerPlayerId);

public sealed record DiplomacyOutcome(
    bool Success,
    string Message,
    DiplomacyPairDto? Pair);

public sealed record RansomPayOutcome(
    bool Success,
    string Message,
    int RefundSilver,
    PendingDeliveryRecord? OwnerPawnDelivery,
    PendingDeliveryRecord? CaptorSilverDelivery,
    string CaptorPlayerId,
    string OwnerPlayerId);

/// <summary>
/// ACID SQLite (WAL) persistence for 10+ player long-running dedicated servers:
/// players, settlements, escrow anti-dupe ledger, global pawn uniqueness registry, and SL audit logs.
/// </summary>
public sealed partial class ServerDatabase : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly object _dbLock = new();

    public ServerDatabase(string databasePath)
    {
        if (databasePath != ":memory:")
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(databasePath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }

        var sb = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _conn = new SqliteConnection(sb.ToString());
        _conn.Open();
        InitializeSchema();
        InitializeLand();
    }

    private void InitializeSchema()
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS players (
                    player_id TEXT PRIMARY KEY,
                    display_name TEXT NOT NULL,
                    auth_token_hash TEXT NOT NULL,
                    role INTEGER NOT NULL DEFAULT 0,
                    reputation INTEGER NOT NULL DEFAULT 100,
                    last_save_guid TEXT NOT NULL DEFAULT '',
                    last_ticks_game INTEGER NOT NULL DEFAULT 0,
                    ban_until_unix INTEGER NOT NULL DEFAULT 0,
                    ban_reason TEXT NOT NULL DEFAULT '',
                    mute_until_unix INTEGER NOT NULL DEFAULT 0,
                    created_at INTEGER NOT NULL,
                    last_seen INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS managed_saves (
                    version INTEGER PRIMARY KEY AUTOINCREMENT,
                    owner TEXT NOT NULL REFERENCES players(player_id),
                    guid TEXT NOT NULL,
                    tick INTEGER NOT NULL,
                    digest TEXT NOT NULL,
                    created INTEGER NOT NULL,
                    approved INTEGER NOT NULL,
                    held INTEGER NOT NULL DEFAULT 0,
                    payload BLOB NOT NULL
                );
                CREATE INDEX IF NOT EXISTS managed_by_player ON managed_saves(owner,version DESC);

                CREATE TABLE IF NOT EXISTS settlements (
                    settlement_key TEXT PRIMARY KEY,
                    owner_player_id TEXT NOT NULL,
                    owner_name TEXT NOT NULL,
                    settlement_name TEXT NOT NULL,
                    tile_id INTEGER NOT NULL,
                    layer_id INTEGER NOT NULL DEFAULT 0,
                    colonists INTEGER NOT NULL DEFAULT 0,
                    wealth INTEGER NOT NULL DEFAULT 0,
                    days_passed INTEGER NOT NULL DEFAULT 0,
                    coop_open INTEGER NOT NULL DEFAULT 0,
                    under_raid INTEGER NOT NULL DEFAULT 0,
                    protection_until_unix INTEGER NOT NULL DEFAULT 0,
                    last_active_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS diplomacy (
                    pair_key TEXT PRIMARY KEY,
                    player_a TEXT NOT NULL DEFAULT '',
                    player_b TEXT NOT NULL DEFAULT '',
                    relation INTEGER NOT NULL DEFAULT 0,
                    war_ready_at INTEGER NOT NULL DEFAULT 0,
                    truce_until INTEGER NOT NULL DEFAULT 0,
                    pending_proposer TEXT NOT NULL DEFAULT '',
                    pending_action INTEGER NOT NULL DEFAULT 0,
                    updated_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS exchange_offers (
                    offer_id TEXT PRIMARY KEY,
                    client_nonce TEXT NOT NULL UNIQUE,
                    seller_player_id TEXT NOT NULL,
                    seller_name TEXT NOT NULL,
                    summary TEXT NOT NULL,
                    price_silver INTEGER NOT NULL,
                    market_value INTEGER NOT NULL,
                    payload_blob BLOB NOT NULL,
                    status INTEGER NOT NULL DEFAULT 0,
                    buyer_player_id TEXT NOT NULL DEFAULT '',
                    created_at INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS revoked_pawns (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    host_player_id TEXT NOT NULL,
                    settlement_key TEXT NOT NULL,
                    pawn_uid TEXT NOT NULL,
                    reason TEXT NOT NULL,
                    created_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS prisoner_ransoms (
                    ransom_id TEXT PRIMARY KEY,
                    captor_player_id TEXT NOT NULL,
                    captor_name TEXT NOT NULL,
                    owner_player_id TEXT NOT NULL,
                    pawn_uid TEXT NOT NULL,
                    pawn_name TEXT NOT NULL,
                    ransom_silver INTEGER NOT NULL,
                    pawn_payload_blob BLOB NOT NULL,
                    status INTEGER NOT NULL DEFAULT 0,
                    expires_at INTEGER NOT NULL,
                    created_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS escrow_transfers (
                    transfer_id TEXT PRIMARY KEY,
                    client_nonce TEXT NOT NULL UNIQUE,
                    kind INTEGER NOT NULL,
                    from_player_id TEXT NOT NULL,
                    from_player_name TEXT NOT NULL,
                    to_player_id TEXT NOT NULL,
                    target_settlement_key TEXT NOT NULL DEFAULT '',
                    pawn_uids_json TEXT NOT NULL DEFAULT '[]',
                    declared_value INTEGER NOT NULL DEFAULT 0,
                    summary TEXT NOT NULL DEFAULT '',
                    state INTEGER NOT NULL,
                    payload_blob BLOB NOT NULL,
                    host_can_control INTEGER NOT NULL DEFAULT 0,
                    created_at INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS pawn_registry (
                    pawn_uid TEXT PRIMARY KEY,
                    owner_player_id TEXT NOT NULL,
                    location_state INTEGER NOT NULL DEFAULT 0,
                    host_settlement_key TEXT NOT NULL DEFAULT '',
                    active_transfer_id TEXT NOT NULL DEFAULT '',
                    updated_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS audit_logs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    unix_time INTEGER NOT NULL,
                    severity TEXT NOT NULL,
                    category TEXT NOT NULL,
                    player_id TEXT NOT NULL DEFAULT '',
                    detail TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_transfers_to_state ON escrow_transfers(to_player_id, state);
                CREATE INDEX IF NOT EXISTS idx_audit_time ON audit_logs(unix_time DESC);
                """;
            cmd.ExecuteNonQuery();

            // Safe schema migration for pre-existing databases.
            bool hasHostCtrl = false;
            using (var info = _conn.CreateCommand())
            {
                info.CommandText = "PRAGMA table_info(escrow_transfers);";
                using var ir = info.ExecuteReader();
                while (ir.Read())
                {
                    if (string.Equals(ir.GetString(1), "host_can_control", StringComparison.OrdinalIgnoreCase))
                    {
                        hasHostCtrl = true;
                        break;
                    }
                }
            }
            if (!hasHostCtrl)
            {
                using var alter = _conn.CreateCommand();
                alter.CommandText = "ALTER TABLE escrow_transfers ADD COLUMN host_can_control INTEGER NOT NULL DEFAULT 0;";
                alter.ExecuteNonQuery();
            }
        }
    }

    public AuthResult AuthenticateOrCreatePlayer(
        string requestedPlayerId,
        string presentedToken,
        string displayName,
        string saveGuid,
        long saveTicksGame,
        ISet<string> configuredAdmins, bool requireAdminForDev = false)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string cleanName = SanitizeName(displayName);
        if (cleanName.Length is < 1 or > 32)
            return new AuthResult(false, RejectReason.InvalidName, "玩家昵称长度须为 1~32 个字符。", "", "", PlayerRole.Player, 100, false);

        lock (_dbLock)
        {
            bool isNewPlayer = string.IsNullOrWhiteSpace(requestedPlayerId);
            if (!isNewPlayer && !PlayerIdentityRules.IsValidRequestedPlayerId(requestedPlayerId))
                return new AuthResult(false, RejectReason.InvalidName, "玩家 ID 格式无效。", "", "", PlayerRole.Player, 100, false);
            string playerId = isNewPlayer ? "p_" + Guid.NewGuid().ToString("N")[..12] : requestedPlayerId.Trim();

            using var select = _conn.CreateCommand();
            select.CommandText = """
                SELECT auth_token_hash, role, reputation, last_save_guid, last_ticks_game, ban_until_unix, ban_reason
                FROM players WHERE player_id = $id
                """;
            select.Parameters.AddWithValue("$id", playerId);

            using var reader = select.ExecuteReader();
            if (!reader.Read())
            {
                reader.Close();
                string issuedToken = GenerateToken();
                string tokenHash = HashToken(issuedToken);
                PlayerRole role = PlayerIdentityRules.MatchesAdminEntry(configuredAdmins, playerId) ? PlayerRole.SuperAdmin : PlayerRole.Player;

                // Promote the very first player on a fresh database to SuperAdmin if no admin is configured.
                if (role == PlayerRole.Player && configuredAdmins.Count == 0 && CountPlayersLocked() == 0)
                    role = PlayerRole.SuperAdmin;
                if (requireAdminForDev && role < PlayerRole.Admin) return DevBlocked();

                using var insert = _conn.CreateCommand();
                insert.CommandText = """
                    INSERT INTO players (player_id, display_name, auth_token_hash, role, reputation, last_save_guid, last_ticks_game, created_at, last_seen)
                    VALUES ($id, $name, $hash, $role, 100, $saveGuid, $ticks, $now, $now)
                    """;
                insert.Parameters.AddWithValue("$id", playerId);
                insert.Parameters.AddWithValue("$name", cleanName);
                insert.Parameters.AddWithValue("$hash", tokenHash);
                insert.Parameters.AddWithValue("$role", (int)role);
                insert.Parameters.AddWithValue("$saveGuid", saveGuid ?? string.Empty);
                insert.Parameters.AddWithValue("$ticks", Math.Max(0, saveTicksGame));
                insert.Parameters.AddWithValue("$now", now);
                insert.ExecuteNonQuery();

                WriteAuditLocked("INFO", "AUTH", playerId, $"Registered new player '{cleanName}' (role={role}).");
                return new AuthResult(true, RejectReason.Unknown, string.Empty, playerId, issuedToken, role, 100, false);
            }

            string storedHash = reader.GetString(0);
            var storedRole = (PlayerRole)reader.GetInt32(1);
            int rep = reader.GetInt32(2);
            string lastSaveGuid = reader.GetString(3);
            long lastTicks = reader.GetInt64(4);
            long banUntil = reader.GetInt64(5);
            string banReason = reader.GetString(6);
            reader.Close();

            bool tokenReset = string.IsNullOrEmpty(storedHash);
            string activeToken = presentedToken;
            string nextHash = storedHash;
            if (tokenReset)
            {
                activeToken = GenerateToken();
                nextHash = HashToken(activeToken);
                WriteAuditLocked("INFO", "AUTH_REISSUE", playerId, $"Reissued auth token for '{cleanName}' after admin reset.");
            }
            else if (string.IsNullOrEmpty(presentedToken) || !CryptographicOperations.FixedTimeEquals(
                         Encoding.UTF8.GetBytes(storedHash),
                         Encoding.UTF8.GetBytes(HashToken(presentedToken))))
            {
                WriteAuditLocked("WARN", "AUTH", playerId, $"Failed token check for '{cleanName}'.");
                return new AuthResult(false, RejectReason.AuthFailed,
                    "此玩家 ID 已在本服注册但登录令牌不匹配（若更换了域名/IP、重装系统或清除了本地配置，请更新客户端或联系管理员在服务端执行 /reset-token <玩家ID>）。",
                    "", "", PlayerRole.Player, rep, false);
            }

            if (banUntil > now || banUntil == -1)
            {
                string detail = string.IsNullOrEmpty(banReason) ? "你已被此服务器封禁。" : $"你已被此服务器封禁：{banReason}";
                return new AuthResult(false, RejectReason.Banned, detail, playerId, "", storedRole, rep, false);
            }

            if (PlayerIdentityRules.MatchesAdminEntry(configuredAdmins, playerId) && storedRole < PlayerRole.SuperAdmin)
                storedRole = PlayerRole.SuperAdmin;
            if (requireAdminForDev && storedRole < PlayerRole.Admin) return DevBlocked();

            // Detect Save-Load rollback (same save GUID moving backwards in game ticks by > 600 ticks / 10s).
            bool sameSave = !string.IsNullOrEmpty(saveGuid)
                            && string.Equals(saveGuid, lastSaveGuid, StringComparison.OrdinalIgnoreCase);
            bool rollback = sameSave
                            && saveTicksGame > 0
                            && lastTicks > 0
                            && saveTicksGame + 600 < lastTicks;

            if (rollback)
            {
                WriteAuditLocked("WARN", "SL_ROLLBACK", playerId,
                    $"Save '{saveGuid}' regressed from tick {lastTicks} to {saveTicksGame} (-{lastTicks - saveTicksGame} ticks).");
            }

            long nextTicks = saveTicksGame > 0 && (!sameSave || rollback || saveTicksGame > lastTicks)
                ? saveTicksGame
                : lastTicks;

            using var update = _conn.CreateCommand();
            update.CommandText = """
                UPDATE players
                SET display_name = $name,
                    auth_token_hash = $hash,
                    role = $role,
                    last_save_guid = CASE WHEN $saveGuid != '' THEN $saveGuid ELSE last_save_guid END,
                    last_ticks_game = $ticks,
                    last_seen = $now
                WHERE player_id = $id
                """;
            update.Parameters.AddWithValue("$name", cleanName);
            update.Parameters.AddWithValue("$hash", nextHash);
            update.Parameters.AddWithValue("$role", (int)storedRole);
            update.Parameters.AddWithValue("$saveGuid", saveGuid ?? string.Empty);
            update.Parameters.AddWithValue("$ticks", Math.Max(0, nextTicks));
            update.Parameters.AddWithValue("$now", now);
            update.Parameters.AddWithValue("$id", playerId);
            update.ExecuteNonQuery();

            return new AuthResult(true, RejectReason.Unknown, string.Empty, playerId, activeToken, storedRole, rep, rollback);
        }
    }

    public bool ResetPlayerAuthToken(string playerId)
    {
        if (string.IsNullOrWhiteSpace(playerId)) return false;
        string target = playerId.Trim();
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE players SET auth_token_hash = '' WHERE player_id = $id";
            cmd.Parameters.AddWithValue("$id", target);
            int rows = cmd.ExecuteNonQuery();
            if (rows == 0 && target.Length == 17 && target.All(char.IsAsciiDigit))
            {
                target = "steam_" + target;
                cmd.Parameters["$id"].Value = target;
                rows = cmd.ExecuteNonQuery();
            }
            if (rows > 0)
            {
                WriteAuditLocked("WARN", "AUTH_RESET", target, $"Admin cleared auth token hash for '{target}'.");
                return true;
            }
            return false;
        }
    }

    private static AuthResult DevBlocked() => new(false, RejectReason.DevModeBlocked,
        "服务器已禁止普通玩家开启开发者模式，请关闭开发者模式后重连。", "", "", PlayerRole.Player, 100, false);

    public Dictionary<string, string> GetAdministratorNames(IEnumerable<string> configured)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in configured) names[entry] = "";
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT player_id,display_name FROM players WHERE role >= $admin";
            cmd.Parameters.AddWithValue("$admin", (int)PlayerRole.Admin);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string id = reader.GetString(0);
                if (id.StartsWith("steam_", StringComparison.OrdinalIgnoreCase) && names.ContainsKey(id[6..]))
                    id = id[6..];
                names[id] = reader.GetString(1);
            }
        }
        return names;
    }

    public PlayerRole GetPlayerRole(string playerId)
    {
        if (string.IsNullOrWhiteSpace(playerId)) return PlayerRole.Player;
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT role FROM players WHERE player_id = $id";
            cmd.Parameters.AddWithValue("$id", playerId.Trim());
            object? val = cmd.ExecuteScalar();
            return val is long r ? (PlayerRole)(int)r : val is int i ? (PlayerRole)i : PlayerRole.Player;
        }
    }

    public bool IsPlayerMuted(string playerId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT mute_until_unix FROM players WHERE player_id = $id";
            cmd.Parameters.AddWithValue("$id", playerId);
            object? val = cmd.ExecuteScalar();
            if (val is long muteUntil)
                return muteUntil == -1 || muteUntil > now;
            return false;
        }
    }

    public void SetBan(string playerId, long banUntilUnix, string reason)
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE players SET ban_until_unix = $until, ban_reason = $reason WHERE player_id = $id";
            cmd.Parameters.AddWithValue("$until", banUntilUnix);
            cmd.Parameters.AddWithValue("$reason", reason ?? string.Empty);
            cmd.Parameters.AddWithValue("$id", playerId);
            cmd.ExecuteNonQuery();
            WriteAuditLocked("WARN", "ADMIN_BAN", playerId, $"ban_until={banUntilUnix}, reason='{reason}'");
        }
    }

    public void SetMute(string playerId, long muteUntilUnix)
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE players SET mute_until_unix = $until WHERE player_id = $id";
            cmd.Parameters.AddWithValue("$until", muteUntilUnix);
            cmd.Parameters.AddWithValue("$id", playerId);
            cmd.ExecuteNonQuery();
            WriteAuditLocked("INFO", "ADMIN_MUTE", playerId, $"mute_until={muteUntilUnix}");
        }
    }

    public bool SetRole(string playerId, PlayerRole role)
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE players SET role = $role WHERE player_id = $id";
            cmd.Parameters.AddWithValue("$role", (int)role);
            cmd.Parameters.AddWithValue("$id", playerId);
            int rows = cmd.ExecuteNonQuery();
            if (rows > 0)
                WriteAuditLocked("INFO", "ADMIN_ROLE", playerId, $"Role set to {role}");
            return rows > 0;
        }
    }

    public SettlementInfoDto UpsertSettlement(
        string ownerPlayerId,
        string ownerName,
        SettlementRegisterPacket reg,
        int protectionHours,
        IReadOnlyList<LandClaim>? homes = null)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string key = string.IsNullOrWhiteSpace(reg.SettlementKey)
            ? $"stl_{ownerPlayerId}_{reg.TileId}_{reg.LayerId}"
            : reg.SettlementKey.Trim();
        long protectionUntil = now + Math.Max(0, protectionHours) * 3600L;

        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            ClaimHomes(tx, ownerPlayerId, key, reg, homes);
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO settlements (settlement_key, owner_player_id, owner_name, settlement_name, tile_id, layer_id, coop_open, protection_until_unix, last_active_at)
                VALUES ($key, $owner, $ownerName, $name, $tile, $layer, $coop, $prot, $now)
                ON CONFLICT(settlement_key) DO UPDATE SET
                    owner_name = excluded.owner_name,
                    settlement_name = excluded.settlement_name,
                    tile_id = excluded.tile_id,
                    layer_id = excluded.layer_id,
                    coop_open = excluded.coop_open,
                    last_active_at = excluded.last_active_at
                WHERE settlements.owner_player_id = excluded.owner_player_id
                """;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$owner", ownerPlayerId);
            cmd.Parameters.AddWithValue("$ownerName", ownerName);
            cmd.Parameters.AddWithValue("$name", SanitizeName(reg.SettlementName));
            cmd.Parameters.AddWithValue("$tile", reg.TileId);
            cmd.Parameters.AddWithValue("$layer", reg.LayerId);
            cmd.Parameters.AddWithValue("$coop", reg.CoopOpen ? 1 : 0);
            cmd.Parameters.AddWithValue("$prot", protectionUntil);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
            tx.Commit();

            return GetSettlementLocked(key) ?? new SettlementInfoDto
            {
                SettlementKey = key,
                OwnerPlayerId = ownerPlayerId,
                OwnerName = ownerName,
                SettlementName = reg.SettlementName,
                TileId = reg.TileId,
                LayerId = reg.LayerId,
                CoopOpen = reg.CoopOpen,
                ProtectionUntilUnix = protectionUntil
            };
        }
    }

    public bool UpdateSettlementHeartbeat(string ownerPlayerId, ColonyStatsHeartbeatPacket hb, out bool rollbackDetected)
    {
        rollbackDetected = false;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_dbLock)
        {
            using (var check = _conn.CreateCommand())
            {
                check.CommandText = "SELECT last_ticks_game FROM players WHERE player_id = $id";
                check.Parameters.AddWithValue("$id", ownerPlayerId);
                if (check.ExecuteScalar() is long prevTicks && hb.SaveTicksGame > 0 && hb.SaveTicksGame + 600 < prevTicks)
                {
                    rollbackDetected = true;
                    WriteAuditLocked("WARN", "SL_ROLLBACK", ownerPlayerId,
                        $"In-session heartbeat tick regressed from {prevTicks} to {hb.SaveTicksGame}.");
                }
            }

            using (var updPlayer = _conn.CreateCommand())
            {
                updPlayer.CommandText = """
                    UPDATE players
                    SET last_ticks_game = CASE WHEN $ticks > 0 THEN $ticks ELSE last_ticks_game END,
                        last_seen = $now
                    WHERE player_id = $id
                    """;
                updPlayer.Parameters.AddWithValue("$ticks", Math.Max(0, hb.SaveTicksGame));
                updPlayer.Parameters.AddWithValue("$now", now);
                updPlayer.Parameters.AddWithValue("$id", ownerPlayerId);
                updPlayer.ExecuteNonQuery();
            }

            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                UPDATE settlements
                SET colonists = $col, wealth = $wealth, days_passed = $days, coop_open = $coop, under_raid = $raid, last_active_at = $now
                WHERE settlement_key = $key AND owner_player_id = $owner
                """;
            cmd.Parameters.AddWithValue("$col", Math.Max(0, hb.ColonistCount));
            cmd.Parameters.AddWithValue("$wealth", Math.Max(0, hb.Wealth));
            cmd.Parameters.AddWithValue("$days", Math.Max(0, hb.DaysPassed));
            cmd.Parameters.AddWithValue("$coop", hb.CoopOpen ? 1 : 0);
            cmd.Parameters.AddWithValue("$raid", hb.UnderRaid ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$key", hb.SettlementKey);
            cmd.Parameters.AddWithValue("$owner", ownerPlayerId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public List<SettlementInfoDto> GetAllSettlements()
    {
        lock (_dbLock)
        {
            var result = new List<SettlementInfoDto>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT settlement_key, owner_player_id, owner_name, settlement_name, tile_id, layer_id,
                       colonists, wealth, days_passed, coop_open, under_raid, protection_until_unix
                FROM settlements AS s WHERE EXISTS (
                    SELECT 1 FROM settlement_tiles t WHERE t.layer_id=s.layer_id
                    AND t.tile_id=s.tile_id AND t.settlement_key=s.settlement_key
                ) ORDER BY last_active_at DESC
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                result.Add(ReadSettlement(r));
            }
            return result;
        }
    }

    public int PruneInactiveSettlements(int inactiveDays)
    {
        long cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Math.Max(1, inactiveDays) * 86400L;
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM settlements WHERE last_active_at < $cutoff";
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            int deleted = cmd.ExecuteNonQuery();
            WriteAuditLocked("INFO", "WORLD_PRUNE", "SYSTEM", $"Pruned {deleted} inactive settlements older than {inactiveDays} days.");
            return deleted;
        }
    }

    /// <summary>
    /// Atomic Escrow Transfer preparation preventing SL-replay item/pawn duplication on public servers.
    /// </summary>
    public EscrowPreparationResult TryPrepareTransfer(
        string fromPlayerId,
        string fromPlayerName,
        TransferPreparePacket req,
        int maxMarketValue)
    {
        if (string.IsNullOrWhiteSpace(req.ClientNonce))
            return new EscrowPreparationResult(false, "", TransferState.Rejected, "Missing ClientNonce.");

        if (req.DeclaredMarketValue < 0 || req.DeclaredMarketValue > maxMarketValue)
            return new EscrowPreparationResult(false, "", TransferState.Rejected,
                $"Declared market value {req.DeclaredMarketValue} exceeds server cap {maxMarketValue}.");

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string transferId = "tx_" + Guid.NewGuid().ToString("N")[..14];

        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            try
            {
                // 1. Idempotent nonce guard (stops SL-replay dupes).
                using (var nonceCmd = _conn.CreateCommand())
                {
                    nonceCmd.Transaction = tx;
                    nonceCmd.CommandText = "SELECT transfer_id FROM escrow_transfers WHERE client_nonce = $nonce";
                    nonceCmd.Parameters.AddWithValue("$nonce", req.ClientNonce);
                    if (nonceCmd.ExecuteScalar() is string existingId)
                    {
                        WriteAuditLocked("WARN", "DUPE_NONCE", fromPlayerId,
                            $"Blocked duplicate transfer nonce '{req.ClientNonce}' (existing={existingId}).", tx);
                        tx.Commit();
                        return new EscrowPreparationResult(false, existingId, TransferState.Rejected, "Duplicate transfer nonce (anti-dupe guard).");
                    }
                }

                // 2. Global pawn uniqueness state-machine check.
                bool isReturn = req.Kind == TransferKind.PawnReturn;
                foreach (string pawnUid in req.PawnUids)
                {
                    if (string.IsNullOrWhiteSpace(pawnUid)) continue;

                    PawnLocationState currentState = PawnLocationState.Home;
                    bool exists = false;
                    string ownerId = fromPlayerId;

                    using (var pCheck = _conn.CreateCommand())
                    {
                        pCheck.Transaction = tx;
                        pCheck.CommandText = "SELECT owner_player_id, location_state FROM pawn_registry WHERE pawn_uid = $uid";
                        pCheck.Parameters.AddWithValue("$uid", pawnUid);
                        using var pr = pCheck.ExecuteReader();
                        if (pr.Read())
                        {
                            exists = true;
                            ownerId = pr.GetString(0);
                            currentState = (PawnLocationState)pr.GetInt32(1);
                        }
                    }

                    if (!isReturn)
                    {
                        if (exists && currentState != PawnLocationState.Home)
                        {
                            WriteAuditLocked("WARN", "PAWN_DUPE", fromPlayerId,
                                $"Blocked outbound transfer for pawn '{pawnUid}' currently in state {currentState}.", tx);
                            tx.Commit();
                            return new EscrowPreparationResult(false, "", TransferState.Rejected,
                                $"Pawn '{pawnUid}' is not at Home (current state: {currentState}).");
                        }

                        UpsertPawnStateLocked(tx, pawnUid, ownerId, PawnLocationState.InTransit, req.TargetSettlementKey, transferId, now);
                    }
                    else
                    {
                        if (!exists || currentState != PawnLocationState.AtRemoteHost)
                        {
                            tx.Rollback();
                            return new EscrowPreparationResult(false, "", TransferState.Rejected,
                                $"Cannot return pawn '{pawnUid}' from state {currentState}.");
                        }

                        UpsertPawnStateLocked(tx, pawnUid, ownerId, PawnLocationState.Returning, req.TargetSettlementKey, transferId, now);
                    }
                }

                // 3. Persist locked escrow record.
                using (var ins = _conn.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText = """
                        INSERT INTO escrow_transfers
                            (transfer_id, client_nonce, kind, from_player_id, from_player_name, to_player_id,
                             target_settlement_key, pawn_uids_json, declared_value, summary, state, payload_blob, host_can_control, created_at, updated_at)
                        VALUES ($tid, $nonce, $kind, $fromId, $fromName, $toId, $stl, $pawns, $val, $sum, $state, $blob, $hostCtrl, $now, $now)
                        """;
                    ins.Parameters.AddWithValue("$tid", transferId);
                    ins.Parameters.AddWithValue("$nonce", req.ClientNonce);
                    ins.Parameters.AddWithValue("$kind", (int)req.Kind);
                    ins.Parameters.AddWithValue("$fromId", fromPlayerId);
                    ins.Parameters.AddWithValue("$fromName", fromPlayerName);
                    ins.Parameters.AddWithValue("$toId", req.TargetPlayerId);
                    ins.Parameters.AddWithValue("$stl", req.TargetSettlementKey ?? string.Empty);
                    ins.Parameters.AddWithValue("$pawns", JsonSerializer.Serialize(req.PawnUids));
                    ins.Parameters.AddWithValue("$val", req.DeclaredMarketValue);
                    ins.Parameters.AddWithValue("$sum", req.Summary ?? string.Empty);
                    ins.Parameters.AddWithValue("$state", (int)TransferState.Locked);
                    ins.Parameters.AddWithValue("$blob", req.PayloadBlob);
                    ins.Parameters.AddWithValue("$hostCtrl", req.HostCanControl ? 1 : 0);
                    ins.Parameters.AddWithValue("$now", now);
                    ins.ExecuteNonQuery();
                }

                tx.Commit();
                return new EscrowPreparationResult(true, transferId, TransferState.Locked, "Locked in server escrow.");
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    public bool AckTransfer(string transferId, string receiverPlayerId, bool accepted)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            TransferKind kind;
            string toPlayer;
            string targetStl;
            List<string> pawnUids;

            using (var sel = _conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT kind, to_player_id, target_settlement_key, pawn_uids_json, state FROM escrow_transfers WHERE transfer_id = $tid";
                sel.Parameters.AddWithValue("$tid", transferId);
                using var r = sel.ExecuteReader();
                if (!r.Read()) return false;
                kind = (TransferKind)r.GetInt32(0);
                toPlayer = r.GetString(1);
                targetStl = r.GetString(2);
                pawnUids = JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? new List<string>();
                var state = (TransferState)r.GetInt32(4);
                if (!string.Equals(toPlayer, receiverPlayerId, StringComparison.OrdinalIgnoreCase) || state == TransferState.Committed)
                    return false;
            }

            TransferState nextTransferState = accepted ? TransferState.Committed : TransferState.Aborted;
            using (var upd = _conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE escrow_transfers SET state = $st, updated_at = $now WHERE transfer_id = $tid";
                upd.Parameters.AddWithValue("$st", (int)nextTransferState);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$tid", transferId);
                upd.ExecuteNonQuery();
            }

            PawnLocationState nextPawnState = (accepted, kind == TransferKind.PawnReturn) switch
            {
                (true, true) => PawnLocationState.Home,
                (true, false) => PawnLocationState.AtRemoteHost,
                (false, _) => PawnLocationState.Home
            };

            foreach (string uid in pawnUids)
            {
                using var pu = _conn.CreateCommand();
                pu.Transaction = tx;
                pu.CommandText = """
                    UPDATE pawn_registry
                    SET location_state = $st, host_settlement_key = $stl, active_transfer_id = '', updated_at = $now
                    WHERE pawn_uid = $uid
                    """;
                pu.Parameters.AddWithValue("$st", (int)nextPawnState);
                pu.Parameters.AddWithValue("$stl", nextPawnState == PawnLocationState.AtRemoteHost ? targetStl : string.Empty);
                pu.Parameters.AddWithValue("$now", now);
                pu.Parameters.AddWithValue("$uid", uid);
                pu.ExecuteNonQuery();
            }

            tx.Commit();
            return true;
        }
    }

    public List<PendingDeliveryRecord> GetPendingDeliveriesFor(string toPlayerId)
    {
        lock (_dbLock)
        {
            var list = new List<PendingDeliveryRecord>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT transfer_id, kind, from_player_id, from_player_name, summary, pawn_uids_json, payload_blob, host_can_control
                FROM escrow_transfers
                WHERE to_player_id = $to AND state IN ($locked, $delivered)
                ORDER BY created_at ASC
                """;
            cmd.Parameters.AddWithValue("$to", toPlayerId);
            cmd.Parameters.AddWithValue("$locked", (int)TransferState.Locked);
            cmd.Parameters.AddWithValue("$delivered", (int)TransferState.Delivered);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new PendingDeliveryRecord(
                    r.GetString(0),
                    (TransferKind)r.GetInt32(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.GetString(4),
                    JsonSerializer.Deserialize<List<string>>(r.GetString(5)) ?? new List<string>(),
                    (byte[])r[6],
                    r.GetInt32(7) != 0));
            }
            return list;
        }
    }

    public bool AbortTransferByAdmin(string transferId, string reason)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            using (var upd = _conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE escrow_transfers SET state = $st, updated_at = $now WHERE transfer_id = $tid AND state != $committed";
                upd.Parameters.AddWithValue("$st", (int)TransferState.Aborted);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$tid", transferId);
                upd.Parameters.AddWithValue("$committed", (int)TransferState.Committed);
                if (upd.ExecuteNonQuery() == 0)
                    return false;
            }

            using (var pu = _conn.CreateCommand())
            {
                pu.Transaction = tx;
                pu.CommandText = "UPDATE pawn_registry SET location_state = $home, active_transfer_id = '', updated_at = $now WHERE active_transfer_id = $tid";
                pu.Parameters.AddWithValue("$home", (int)PawnLocationState.Home);
                pu.Parameters.AddWithValue("$now", now);
                pu.Parameters.AddWithValue("$tid", transferId);
                pu.ExecuteNonQuery();
            }

            WriteAuditLocked("WARN", "TRANSFER_ABORT", "ADMIN", $"Aborted transfer {transferId}: {reason}", tx);
            tx.Commit();
            return true;
        }
    }

    public List<AuditEntry> GetRecentAuditLogs(int limit = 20)
    {
        lock (_dbLock)
        {
            var list = new List<AuditEntry>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT id, unix_time, severity, category, player_id, detail FROM audit_logs ORDER BY id DESC LIMIT $lim";
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 200));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new AuditEntry(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5)));
            }
            return list;
        }
    }

    public PawnLocationState GetPawnLocation(string pawnUid)
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT location_state FROM pawn_registry WHERE pawn_uid = $uid";
            cmd.Parameters.AddWithValue("$uid", pawnUid);
            object? res = cmd.ExecuteScalar();
            return res is long v ? (PawnLocationState)v : PawnLocationState.Home;
        }
    }

    public bool HasActivePawnsAtSettlement(string ownerPlayerId, string settlementKey)
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*) FROM pawn_registry
                WHERE owner_player_id = $owner AND host_settlement_key = $stl AND location_state = $atHost
                """;
            cmd.Parameters.AddWithValue("$owner", ownerPlayerId);
            cmd.Parameters.AddWithValue("$stl", settlementKey);
            cmd.Parameters.AddWithValue("$atHost", (int)PawnLocationState.AtRemoteHost);
            return (long)(cmd.ExecuteScalar() ?? 0L) > 0;
        }
    }

    public bool HasFriendlySupportPawnsAtSettlement(string ownerPlayerId, string settlementKey)
    {
        lock (_dbLock)
        {
            var activeUids = new List<string>();
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT pawn_uid FROM pawn_registry
                    WHERE owner_player_id = $owner AND host_settlement_key = $stl AND location_state = $atHost
                    """;
                cmd.Parameters.AddWithValue("$owner", ownerPlayerId);
                cmd.Parameters.AddWithValue("$stl", settlementKey);
                cmd.Parameters.AddWithValue("$atHost", (int)PawnLocationState.AtRemoteHost);
                using var r = cmd.ExecuteReader();
                while (r.Read()) activeUids.Add(r.GetString(0));
            }
            if (activeUids.Count == 0) return false;

            var activeSet = new HashSet<string>(activeUids, StringComparer.OrdinalIgnoreCase);
            using var txCmd = _conn.CreateCommand();
            txCmd.CommandText = """
                SELECT kind, pawn_uids_json FROM escrow_transfers
                WHERE from_player_id = $owner AND target_settlement_key = $stl
                  AND state = $committed
                ORDER BY updated_at DESC
                """;
            txCmd.Parameters.AddWithValue("$owner", ownerPlayerId);
            txCmd.Parameters.AddWithValue("$stl", settlementKey);
            txCmd.Parameters.AddWithValue("$committed", (int)TransferState.Committed);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var tr = txCmd.ExecuteReader();
            while (tr.Read())
            {
                var kind = (TransferKind)tr.GetInt32(0);
                var uids = JsonSerializer.Deserialize<List<string>>(tr.GetString(1)) ?? new List<string>();
                foreach (string uid in uids)
                {
                    if (!activeSet.Contains(uid) || !seen.Add(uid)) continue;
                    if (kind is TransferKind.VisitSupportPawns or TransferKind.RaidReinforcePawns)
                        return true;
                }
            }
            return false;
        }
    }

    public int ReleaseSettledWarPawns(string ownerPlayerId, IEnumerable<string> deadPawnUids)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int released = 0;
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            foreach (string uid in deadPawnUids)
            {
                if (string.IsNullOrWhiteSpace(uid)) continue;
                using var upd = _conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE pawn_registry
                    SET location_state = $home, host_settlement_key = '', active_transfer_id = '', updated_at = $now
                    WHERE pawn_uid = $uid AND owner_player_id = $owner
                    """;
                upd.Parameters.AddWithValue("$home", (int)PawnLocationState.Home);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$uid", uid);
                upd.Parameters.AddWithValue("$owner", ownerPlayerId);
                released += upd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return released;
    }

    public List<string> EmergencyRecallAndQueueRevocations(
        string ownerPlayerId,
        string hostPlayerId,
        string settlementKey,
        IEnumerable<string> pawnUids,
        string reason)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var recalled = new List<string>();

        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            foreach (string uid in pawnUids)
            {
                using var check = _conn.CreateCommand();
                check.Transaction = tx;
                check.CommandText = "SELECT owner_player_id, location_state FROM pawn_registry WHERE pawn_uid = $uid";
                check.Parameters.AddWithValue("$uid", uid);
                using var r = check.ExecuteReader();
                if (!r.Read()) continue;
                string owner = r.GetString(0);
                var loc = (PawnLocationState)r.GetInt32(1);
                r.Close();

                if (!string.Equals(owner, ownerPlayerId, StringComparison.OrdinalIgnoreCase) || loc == PawnLocationState.Home)
                    continue;

                using (var upd = _conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE pawn_registry SET location_state = $home, host_settlement_key = '', active_transfer_id = '', updated_at = $now WHERE pawn_uid = $uid";
                    upd.Parameters.AddWithValue("$home", (int)PawnLocationState.Home);
                    upd.Parameters.AddWithValue("$now", now);
                    upd.Parameters.AddWithValue("$uid", uid);
                    upd.ExecuteNonQuery();
                }

                using (var rev = _conn.CreateCommand())
                {
                    rev.Transaction = tx;
                    rev.CommandText = "INSERT INTO revoked_pawns (host_player_id, settlement_key, pawn_uid, reason, created_at) VALUES ($host, $stl, $uid, $reason, $now)";
                    rev.Parameters.AddWithValue("$host", hostPlayerId);
                    rev.Parameters.AddWithValue("$stl", settlementKey);
                    rev.Parameters.AddWithValue("$uid", uid);
                    rev.Parameters.AddWithValue("$reason", reason);
                    rev.Parameters.AddWithValue("$now", now);
                    rev.ExecuteNonQuery();
                }

                recalled.Add(uid);
            }

            if (recalled.Count > 0)
                WriteAuditLocked("WARN", "EMERGENCY_RECALL", ownerPlayerId, $"Recalled {recalled.Count} pawn(s) from offline host '{hostPlayerId}'; queued remote revocation.", tx);

            tx.Commit();
        }

        return recalled;
    }

    public List<(string SettlementKey, string PawnUid, string Reason)> ConsumePendingRevocations(string hostPlayerId)
    {
        lock (_dbLock)
        {
            var list = new List<(string, string, string)>();
            using var tx = _conn.BeginTransaction();
            using (var sel = _conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT settlement_key, pawn_uid, reason FROM revoked_pawns WHERE host_player_id = $host";
                sel.Parameters.AddWithValue("$host", hostPlayerId);
                using var r = sel.ExecuteReader();
                while (r.Read())
                    list.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
            }

            if (list.Count > 0)
            {
                using var del = _conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM revoked_pawns WHERE host_player_id = $host";
                del.Parameters.AddWithValue("$host", hostPlayerId);
                del.ExecuteNonQuery();
            }

            tx.Commit();
            return list;
        }
    }

    // ==================== DIPLOMACY ====================

    public DiplomacyOutcome ApplyDiplomacyAction(
        string actorId,
        string targetId,
        DiplomacyActionKind action,
        int warPrepMinutes,
        int truceHours)
    {
        if (string.IsNullOrWhiteSpace(targetId) || string.Equals(actorId, targetId, StringComparison.OrdinalIgnoreCase))
            return new DiplomacyOutcome(false, "Invalid diplomacy target.", null);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string a = string.CompareOrdinal(actorId, targetId) < 0 ? actorId : targetId;
        string b = string.CompareOrdinal(actorId, targetId) < 0 ? targetId : actorId;
        string pairKey = $"{a}|{b}";

        lock (_dbLock)
        {
            var pair = GetDiplomacyPairLocked(pairKey) ?? new DiplomacyPairDto
            {
                PlayerA = a,
                PlayerB = b,
                Relation = DiplomacyRelation.Neutral
            };

            switch (action)
            {
                case DiplomacyActionKind.ProposeAlliance:
                    if (pair.Relation == DiplomacyRelation.Ally)
                        return new DiplomacyOutcome(false, "Already allied.", pair);
                    if (pair.Relation == DiplomacyRelation.Hostile)
                        return new DiplomacyOutcome(false, "Make peace before proposing alliance.", pair);
                    pair.PendingProposerId = actorId;
                    pair.PendingAction = DiplomacyActionKind.ProposeAlliance;
                    break;

                case DiplomacyActionKind.AcceptAlliance:
                    if (pair.PendingAction != DiplomacyActionKind.ProposeAlliance || string.Equals(pair.PendingProposerId, actorId, StringComparison.OrdinalIgnoreCase))
                        return new DiplomacyOutcome(false, "No incoming alliance proposal to accept.", pair);
                    pair.Relation = DiplomacyRelation.Ally;
                    pair.PendingProposerId = string.Empty;
                    pair.PendingAction = 0;
                    break;

                case DiplomacyActionKind.DeclineAlliance:
                    if (pair.PendingAction != DiplomacyActionKind.ProposeAlliance)
                        return new DiplomacyOutcome(false, "No alliance proposal pending.", pair);
                    pair.PendingProposerId = string.Empty;
                    pair.PendingAction = 0;
                    break;

                case DiplomacyActionKind.BreakAlliance:
                    if (pair.Relation != DiplomacyRelation.Ally)
                        return new DiplomacyOutcome(false, "Not currently allied.", pair);
                    pair.Relation = DiplomacyRelation.Neutral;
                    pair.PendingProposerId = string.Empty;
                    pair.PendingAction = 0;
                    break;

                case DiplomacyActionKind.DeclareWar:
                    if (pair.Relation == DiplomacyRelation.Hostile)
                        return new DiplomacyOutcome(false, "Already at war.", pair);
                    if (pair.TruceUntilUnix > now)
                        return new DiplomacyOutcome(false, "Cannot declare war during active truce.", pair);
                    if (IsPlayerUnderNewColonyProtectionLocked(targetId, now))
                        return new DiplomacyOutcome(false, "Target colony is currently under new-colony protection.", pair);
                    pair.Relation = DiplomacyRelation.Hostile;
                    pair.WarReadyAtUnix = now + Math.Max(0, warPrepMinutes) * 60L;
                    pair.PendingProposerId = string.Empty;
                    pair.PendingAction = 0;
                    WriteAuditLocked("INFO", "WAR_DECLARED", actorId, $"Declared war on {targetId} (warReadyAt={pair.WarReadyAtUnix}).");
                    break;

                case DiplomacyActionKind.ProposePeace:
                    if (pair.Relation != DiplomacyRelation.Hostile)
                        return new DiplomacyOutcome(false, "Not at war.", pair);
                    pair.PendingProposerId = actorId;
                    pair.PendingAction = DiplomacyActionKind.ProposePeace;
                    break;

                case DiplomacyActionKind.AcceptPeace:
                    if (pair.PendingAction != DiplomacyActionKind.ProposePeace || string.Equals(pair.PendingProposerId, actorId, StringComparison.OrdinalIgnoreCase))
                        return new DiplomacyOutcome(false, "No incoming peace proposal to accept.", pair);
                    pair.Relation = DiplomacyRelation.Neutral;
                    pair.WarReadyAtUnix = 0;
                    pair.TruceUntilUnix = now + Math.Max(1, truceHours) * 3600L;
                    pair.PendingProposerId = string.Empty;
                    pair.PendingAction = 0;
                    break;

                case DiplomacyActionKind.DeclinePeace:
                    if (pair.PendingAction != DiplomacyActionKind.ProposePeace)
                        return new DiplomacyOutcome(false, "No peace proposal pending.", pair);
                    pair.PendingProposerId = string.Empty;
                    pair.PendingAction = 0;
                    break;

                case DiplomacyActionKind.SetHostile:
                    if (pair.Relation == DiplomacyRelation.Hostile)
                        return new DiplomacyOutcome(true, "已处于敌对状态。", pair);
                    pair.Relation = DiplomacyRelation.Hostile;
                    pair.WarReadyAtUnix = 0;
                    pair.TruceUntilUnix = 0;
                    pair.PendingProposerId = string.Empty;
                    pair.PendingAction = 0;
                    WriteAuditLocked("INFO", "PVP_HOSTILE_ON", actorId, $"Enabled hostile PvP relation with {targetId}.");
                    break;

                case DiplomacyActionKind.SetPeace:
                    if (pair.Relation == DiplomacyRelation.Neutral)
                        return new DiplomacyOutcome(true, "已处于和平状态。", pair);
                    pair.Relation = DiplomacyRelation.Neutral;
                    pair.WarReadyAtUnix = 0;
                    pair.TruceUntilUnix = 0;
                    pair.PendingProposerId = string.Empty;
                    pair.PendingAction = 0;
                    WriteAuditLocked("INFO", "PVP_PEACE_ON", actorId, $"Switched relation with {targetId} back to peace.");
                    break;

                default:
                    return new DiplomacyOutcome(false, "Unknown diplomacy action.", pair);
            }

            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO diplomacy (pair_key, player_a, player_b, relation, war_ready_at, truce_until, pending_proposer, pending_action, updated_at)
                VALUES ($k, $a, $b, $rel, $war, $truce, $prop, $act, $now)
                ON CONFLICT(pair_key) DO UPDATE SET
                    relation = excluded.relation,
                    war_ready_at = excluded.war_ready_at,
                    truce_until = excluded.truce_until,
                    pending_proposer = excluded.pending_proposer,
                    pending_action = excluded.pending_action,
                    updated_at = excluded.updated_at
                """;
            cmd.Parameters.AddWithValue("$k", pairKey);
            cmd.Parameters.AddWithValue("$a", a);
            cmd.Parameters.AddWithValue("$b", b);
            cmd.Parameters.AddWithValue("$rel", (int)pair.Relation);
            cmd.Parameters.AddWithValue("$war", pair.WarReadyAtUnix);
            cmd.Parameters.AddWithValue("$truce", pair.TruceUntilUnix);
            cmd.Parameters.AddWithValue("$prop", pair.PendingProposerId);
            cmd.Parameters.AddWithValue("$act", (int)pair.PendingAction);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();

            return new DiplomacyOutcome(true, $"Diplomacy updated: {action} ({pair.Relation}).", pair);
        }
    }

    public List<DiplomacyPairDto> GetAllDiplomacyPairs()
    {
        lock (_dbLock)
        {
            var list = new List<DiplomacyPairDto>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT player_a, player_b, relation, war_ready_at, truce_until, pending_proposer, pending_action FROM diplomacy";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new DiplomacyPairDto
                {
                    PlayerA = r.GetString(0),
                    PlayerB = r.GetString(1),
                    Relation = (DiplomacyRelation)r.GetInt32(2),
                    WarReadyAtUnix = r.GetInt64(3),
                    TruceUntilUnix = r.GetInt64(4),
                    PendingProposerId = r.GetString(5),
                    PendingAction = (DiplomacyActionKind)r.GetInt32(6)
                });
            }
            return list;
        }
    }

    public DiplomacyRelation GetRelationBetween(string p1, string p2)
    {
        string a = string.CompareOrdinal(p1, p2) < 0 ? p1 : p2;
        string b = string.CompareOrdinal(p1, p2) < 0 ? p2 : p1;
        lock (_dbLock)
        {
            return GetDiplomacyPairLocked($"{a}|{b}")?.Relation ?? DiplomacyRelation.Neutral;
        }
    }

    public DiplomacyPairDto? GetDiplomacyPair(string p1, string p2)
    {
        string a = string.CompareOrdinal(p1, p2) < 0 ? p1 : p2;
        string b = string.CompareOrdinal(p1, p2) < 0 ? p2 : p1;
        lock (_dbLock)
        {
            return GetDiplomacyPairLocked($"{a}|{b}");
        }
    }

    public bool IsSettlementProtected(string settlementKey, out long untilUnix)
    {
        untilUnix = 0;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT protection_until_unix FROM settlements WHERE settlement_key = $k";
            cmd.Parameters.AddWithValue("$k", settlementKey);
            if (cmd.ExecuteScalar() is long until && until > now)
            {
                untilUnix = until;
                return true;
            }
            return false;
        }
    }

    public void SetSettlementProtection(string settlementKey, int hours)
    {
        long until = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Math.Max(0, hours) * 3600L;
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE settlements SET protection_until_unix = $u WHERE settlement_key = $k";
            cmd.Parameters.AddWithValue("$u", until);
            cmd.Parameters.AddWithValue("$k", settlementKey);
            cmd.ExecuteNonQuery();
        }
    }

    public int AdjustPlayerReputation(string playerId, int delta)
    {
        lock (_dbLock)
        {
            using var upd = _conn.CreateCommand();
            upd.CommandText = "UPDATE players SET reputation = MAX(0, reputation + $d) WHERE player_id = $id";
            upd.Parameters.AddWithValue("$d", delta);
            upd.Parameters.AddWithValue("$id", playerId);
            upd.ExecuteNonQuery();

            using var sel = _conn.CreateCommand();
            sel.CommandText = "SELECT reputation FROM players WHERE player_id = $id";
            sel.Parameters.AddWithValue("$id", playerId);
            return sel.ExecuteScalar() is long v ? (int)v : 0;
        }
    }

    public int GetPlayerReputation(string playerId)
    {
        lock (_dbLock)
        {
            using var sel = _conn.CreateCommand();
            sel.CommandText = "SELECT reputation FROM players WHERE player_id = $id";
            sel.Parameters.AddWithValue("$id", playerId);
            return sel.ExecuteScalar() is long v ? (int)v : 0;
        }
    }

    // ==================== PRISONER RANSOMS ====================

    public (bool Ok, string RansomId, string Message) CreatePrisonerRansom(
        string captorId,
        string captorName,
        string ownerId,
        string pawnUid,
        string pawnName,
        int ransomSilver,
        byte[] pawnPayload,
        int maxRansomSilver,
        int expireHours)
    {
        if (ransomSilver < 0 || ransomSilver > maxRansomSilver)
            return (false, "", $"Ransom must be between 0 and {maxRansomSilver} silver.");
        if (pawnPayload.Length == 0)
            return (false, "", "Missing captured pawn payload.");

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long expires = now + Math.Max(1, expireHours) * 3600L;
        string ransomId = "rsm_" + Guid.NewGuid().ToString("N")[..12];

        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO prisoner_ransoms
                    (ransom_id, captor_player_id, captor_name, owner_player_id, pawn_uid, pawn_name, ransom_silver, pawn_payload_blob, status, expires_at, created_at)
                VALUES ($id, $cid, $cname, $oid, $puid, $pname, $silver, $blob, 0, $exp, $now)
                """;
            cmd.Parameters.AddWithValue("$id", ransomId);
            cmd.Parameters.AddWithValue("$cid", captorId);
            cmd.Parameters.AddWithValue("$cname", captorName);
            cmd.Parameters.AddWithValue("$oid", ownerId);
            cmd.Parameters.AddWithValue("$puid", pawnUid);
            cmd.Parameters.AddWithValue("$pname", pawnName);
            cmd.Parameters.AddWithValue("$silver", ransomSilver);
            cmd.Parameters.AddWithValue("$blob", pawnPayload);
            cmd.Parameters.AddWithValue("$exp", expires);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }

        return (true, ransomId, $"Prisoner ransom created for {pawnName} ({ransomSilver} silver).");
    }

    public List<RansomOfferDto> GetOpenRansomsForPlayer(string playerId)
    {
        lock (_dbLock)
        {
            var list = new List<RansomOfferDto>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT ransom_id, captor_player_id, captor_name, owner_player_id, pawn_uid, pawn_name, ransom_silver, expires_at
                FROM prisoner_ransoms
                WHERE status = 0 AND (owner_player_id = $pid OR captor_player_id = $pid)
                ORDER BY created_at DESC
                """;
            cmd.Parameters.AddWithValue("$pid", playerId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new RansomOfferDto
                {
                    RansomId = r.GetString(0),
                    CaptorPlayerId = r.GetString(1),
                    CaptorName = r.GetString(2),
                    OwnerPlayerId = r.GetString(3),
                    PawnUid = r.GetString(4),
                    PawnName = r.GetString(5),
                    RansomSilver = r.GetInt32(6),
                    ExpiresAtUnix = r.GetInt64(7)
                });
            }
            return list;
        }
    }

    public RansomPayOutcome TryResolveRansom(string actorId, string actorName, string ransomId, bool freeRelease)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            string captorId, captorName, ownerId, pawnUid, pawnName;
            int silver, status;
            byte[] blob;

            using (var sel = _conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT captor_player_id, captor_name, owner_player_id, pawn_uid, pawn_name, ransom_silver, status, pawn_payload_blob FROM prisoner_ransoms WHERE ransom_id = $id";
                sel.Parameters.AddWithValue("$id", ransomId);
                using var r = sel.ExecuteReader();
                if (!r.Read())
                    return new RansomPayOutcome(false, "Ransom ticket not found.", 0, null, null, "", "");

                captorId = r.GetString(0);
                captorName = r.GetString(1);
                ownerId = r.GetString(2);
                pawnUid = r.GetString(3);
                pawnName = r.GetString(4);
                silver = r.GetInt32(5);
                status = r.GetInt32(6);
                blob = (byte[])r[7];
            }

            if (status != 0)
                return new RansomPayOutcome(false, "Ransom already resolved.", freeRelease ? 0 : silver, null, null, captorId, ownerId);

            if (freeRelease && !string.Equals(actorId, captorId, StringComparison.OrdinalIgnoreCase))
                return new RansomPayOutcome(false, "Only captor can release for free.", 0, null, null, captorId, ownerId);

            if (!freeRelease && !string.Equals(actorId, ownerId, StringComparison.OrdinalIgnoreCase))
                return new RansomPayOutcome(false, "Only prisoner's owner can pay ransom.", silver, null, null, captorId, ownerId);

            using (var upd = _conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE prisoner_ransoms SET status = 1 WHERE ransom_id = $id AND status = 0";
                upd.Parameters.AddWithValue("$id", ransomId);
                if (upd.ExecuteNonQuery() == 0)
                    return new RansomPayOutcome(false, "Ransom already resolved.", freeRelease ? 0 : silver, null, null, captorId, ownerId);
            }

            // Release prisoner pawn back to owner via Escrow PawnReturn + set pawn_registry back to Home!
            string retTxId = "tx_rsm_" + Guid.NewGuid().ToString("N")[..10];
            string retSummary = freeRelease ? $"释放俘虏归还：{pawnName}" : $"赎回俘虏归还：{pawnName}";
            InsertEscrowDeliveryLocked(tx, retTxId, $"rsm_ret_{ransomId}", TransferKind.PawnReturn,
                captorId, captorName, ownerId, retSummary, blob, now);

            using (var pu = _conn.CreateCommand())
            {
                pu.Transaction = tx;
                pu.CommandText = "UPDATE pawn_registry SET location_state = $home, host_settlement_key = '', active_transfer_id = '', updated_at = $now WHERE pawn_uid = $uid";
                pu.Parameters.AddWithValue("$home", (int)PawnLocationState.Home);
                pu.Parameters.AddWithValue("$now", now);
                pu.Parameters.AddWithValue("$uid", pawnUid);
                pu.ExecuteNonQuery();
            }

            PendingDeliveryRecord? silverDelivery = null;
            if (!freeRelease && silver > 0)
            {
                string payTxId = "tx_rsmpay_" + Guid.NewGuid().ToString("N")[..10];
                byte[] silverBlob = Encoding.UTF8.GetBytes($"SILVER:{silver}");
                string paySum = $"俘虏赎金到账：{silver} 白银（{actorName} 赎回 {pawnName}）";
                InsertEscrowDeliveryLocked(tx, payTxId, $"rsm_pay_{ransomId}", TransferKind.GiftItems,
                    ownerId, actorName, captorId, paySum, silverBlob, now);
                silverDelivery = new PendingDeliveryRecord(payTxId, TransferKind.GiftItems, ownerId, actorName, paySum, new List<string>(), silverBlob);
            }

            tx.Commit();
            var ownerDelivery = new PendingDeliveryRecord(retTxId, TransferKind.PawnReturn, captorId, captorName, retSummary, new List<string> { pawnUid }, blob);
            return new RansomPayOutcome(true, freeRelease ? $"Released {pawnName}." : $"Ransom paid ({silver} silver); {pawnName} returning via drop pod.", 0, ownerDelivery, silverDelivery, captorId, ownerId);
        }
    }

    private DiplomacyPairDto? GetDiplomacyPairLocked(string pairKey)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT player_a, player_b, relation, war_ready_at, truce_until, pending_proposer, pending_action FROM diplomacy WHERE pair_key = $k";
        cmd.Parameters.AddWithValue("$k", pairKey);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new DiplomacyPairDto
        {
            PlayerA = r.GetString(0),
            PlayerB = r.GetString(1),
            Relation = (DiplomacyRelation)r.GetInt32(2),
            WarReadyAtUnix = r.GetInt64(3),
            TruceUntilUnix = r.GetInt64(4),
            PendingProposerId = r.GetString(5),
            PendingAction = (DiplomacyActionKind)r.GetInt32(6)
        };
    }

    private bool IsPlayerUnderNewColonyProtectionLocked(string playerId, long now)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT MAX(protection_until_unix) FROM settlements WHERE owner_player_id = $pid";
        cmd.Parameters.AddWithValue("$pid", playerId);
        object? val = cmd.ExecuteScalar();
        return val is long until && until > now;
    }

    // ==================== ATOMIC ASYNC EXCHANGE MARKET ====================

    public (bool Ok, string OfferId, string Message) TryPostExchangeOffer(
        string sellerPlayerId,
        string sellerName,
        ExchangePostPacket post,
        int maxOffersPerPlayer,
        int maxMarketValue)
    {
        if (string.IsNullOrWhiteSpace(post.ClientNonce) || post.PayloadBlob.Length == 0)
            return (false, "", "Empty offer payload or missing nonce.");
        if (post.PriceSilver < 0 || post.PriceSilver > 10_000_000)
            return (false, "", "Price must be between 0 and 10,000,000 silver.");
        if (post.MarketValue < 0 || post.MarketValue > maxMarketValue)
            return (false, "", $"Offer market value exceeds server limit ({maxMarketValue}).");

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string offerId = "ex_" + Guid.NewGuid().ToString("N")[..12];

        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            using (var dup = _conn.CreateCommand())
            {
                dup.Transaction = tx;
                dup.CommandText = "SELECT offer_id FROM exchange_offers WHERE client_nonce = $n";
                dup.Parameters.AddWithValue("$n", post.ClientNonce);
                if (dup.ExecuteScalar() is string existing)
                {
                    WriteAuditLocked("WARN", "EXCHANGE_DUPE", sellerPlayerId, $"Blocked duplicate offer nonce '{post.ClientNonce}'.", tx);
                    tx.Commit();
                    return (false, existing, "Duplicate offer nonce.");
                }
            }

            using (var cnt = _conn.CreateCommand())
            {
                cnt.Transaction = tx;
                cnt.CommandText = "SELECT COUNT(*) FROM exchange_offers WHERE seller_player_id = $s AND status = 0";
                cnt.Parameters.AddWithValue("$s", sellerPlayerId);
                if ((long)(cnt.ExecuteScalar() ?? 0L) >= maxOffersPerPlayer)
                {
                    tx.Rollback();
                    return (false, "", $"Too many open offers (max {maxOffersPerPlayer}).");
                }
            }

            using (var ins = _conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO exchange_offers (offer_id, client_nonce, seller_player_id, seller_name, summary, price_silver, market_value, payload_blob, status, created_at, updated_at)
                    VALUES ($id, $n, $sid, $sname, $sum, $price, $mv, $blob, 0, $now, $now)
                    """;
                ins.Parameters.AddWithValue("$id", offerId);
                ins.Parameters.AddWithValue("$n", post.ClientNonce);
                ins.Parameters.AddWithValue("$sid", sellerPlayerId);
                ins.Parameters.AddWithValue("$sname", sellerName);
                ins.Parameters.AddWithValue("$sum", post.Summary);
                ins.Parameters.AddWithValue("$price", post.PriceSilver);
                ins.Parameters.AddWithValue("$mv", post.MarketValue);
                ins.Parameters.AddWithValue("$blob", post.PayloadBlob);
                ins.Parameters.AddWithValue("$now", now);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
            return (true, offerId, "Offer posted to exchange.");
        }
    }

    public List<ExchangeOfferDto> GetOpenExchangeOffers()
    {
        lock (_dbLock)
        {
            var list = new List<ExchangeOfferDto>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT offer_id, seller_player_id, seller_name, summary, price_silver, market_value, created_at
                FROM exchange_offers WHERE status = 0 ORDER BY created_at DESC LIMIT 200
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ExchangeOfferDto
                {
                    OfferId = r.GetString(0),
                    SellerPlayerId = r.GetString(1),
                    SellerName = r.GetString(2),
                    Summary = r.GetString(3),
                    PriceSilver = r.GetInt32(4),
                    MarketValue = r.GetInt32(5),
                    CreatedAtUnix = r.GetInt64(6)
                });
            }
            return list;
        }
    }

    /// <summary>
    /// Atomic buy operation inside a single SQLite transaction: prevents concurrent double-buy race conditions
    /// and guarantees both buyer item delivery and seller silver payout (even if seller is offline).
    /// </summary>
    public ExchangeBuyOutcome TryBuyExchangeOffer(string buyerPlayerId, string buyerName, string offerId, string clientNonce)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            string sellerId, sellerName, summary;
            int priceSilver, status;
            byte[] payload;

            using (var sel = _conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT seller_player_id, seller_name, summary, price_silver, status, payload_blob FROM exchange_offers WHERE offer_id = $id";
                sel.Parameters.AddWithValue("$id", offerId);
                using var r = sel.ExecuteReader();
                if (!r.Read())
                    return new ExchangeBuyOutcome(false, "Offer not found.", 0, null, null, string.Empty);

                sellerId = r.GetString(0);
                sellerName = r.GetString(1);
                summary = r.GetString(2);
                priceSilver = r.GetInt32(3);
                status = r.GetInt32(4);
                payload = (byte[])r[5];
            }

            if (status != 0)
                return new ExchangeBuyOutcome(false, "Offer was already sold or cancelled.", priceSilver, null, null, sellerId);

            if (string.Equals(sellerId, buyerPlayerId, StringComparison.OrdinalIgnoreCase))
                return new ExchangeBuyOutcome(false, "Cannot buy your own offer.", priceSilver, null, null, sellerId);

            using (var upd = _conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE exchange_offers SET status = 1, buyer_player_id = $b, updated_at = $now WHERE offer_id = $id AND status = 0";
                upd.Parameters.AddWithValue("$b", buyerPlayerId);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$id", offerId);
                if (upd.ExecuteNonQuery() == 0)
                    return new ExchangeBuyOutcome(false, "Offer was already purchased by another player.", priceSilver, null, null, sellerId);
            }

            // Queue buyer's item delivery in escrow_transfers.
            string buyerTxId = "tx_buy_" + Guid.NewGuid().ToString("N")[..10];
            InsertEscrowDeliveryLocked(tx, buyerTxId, $"buy_{clientNonce}_{offerId}", TransferKind.ExchangeLot,
                sellerId, sellerName, buyerPlayerId, summary, payload, now);

            // Queue seller's silver payout in escrow_transfers (delivered via offline mailbox if seller is offline!).
            PendingDeliveryRecord? silverDelivery = null;
            if (priceSilver > 0)
            {
                string sellerTxId = "tx_pay_" + Guid.NewGuid().ToString("N")[..10];
                byte[] silverMarker = Encoding.UTF8.GetBytes($"SILVER:{priceSilver}");
                string silverSummary = $"交易所货款：{priceSilver} 白银（{buyerName} 购买了 {summary}）";
                InsertEscrowDeliveryLocked(tx, sellerTxId, $"pay_{clientNonce}_{offerId}", TransferKind.GiftItems,
                    buyerPlayerId, buyerName, sellerId, silverSummary, silverMarker, now);
                silverDelivery = new PendingDeliveryRecord(sellerTxId, TransferKind.GiftItems, buyerPlayerId, buyerName, silverSummary, new List<string>(), silverMarker);
            }

            tx.Commit();
            var buyerDelivery = new PendingDeliveryRecord(buyerTxId, TransferKind.ExchangeLot, sellerId, sellerName, summary, new List<string>(), payload);
            return new ExchangeBuyOutcome(true, $"Purchased '{summary}' for {priceSilver} silver.", 0, buyerDelivery, silverDelivery, sellerId);
        }
    }

    public (bool Ok, string Message, PendingDeliveryRecord? ReturnDelivery) TryCancelExchangeOffer(string sellerPlayerId, string offerId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            string ownerId, summary;
            int status;
            byte[] payload;

            using (var sel = _conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT seller_player_id, summary, status, payload_blob FROM exchange_offers WHERE offer_id = $id";
                sel.Parameters.AddWithValue("$id", offerId);
                using var r = sel.ExecuteReader();
                if (!r.Read()) return (false, "Offer not found.", null);
                ownerId = r.GetString(0);
                summary = r.GetString(1);
                status = r.GetInt32(2);
                payload = (byte[])r[3];
            }

            if (!string.Equals(ownerId, sellerPlayerId, StringComparison.OrdinalIgnoreCase))
                return (false, "Not your offer.", null);
            if (status != 0)
                return (false, "Offer already sold or cancelled.", null);

            using (var upd = _conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE exchange_offers SET status = 2, updated_at = $now WHERE offer_id = $id AND status = 0";
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$id", offerId);
                if (upd.ExecuteNonQuery() == 0) return (false, "Offer already sold.", null);
            }

            string retTxId = "tx_cxl_" + Guid.NewGuid().ToString("N")[..10];
            string retSummary = $"撤回挂单退回：{summary}";
            InsertEscrowDeliveryLocked(tx, retTxId, $"cxl_{offerId}", TransferKind.ExchangeLot,
                "EXCHANGE", "全服交易所", sellerPlayerId, retSummary, payload, now);
            tx.Commit();

            return (true, "Offer cancelled; items returning via drop pod.",
                new PendingDeliveryRecord(retTxId, TransferKind.ExchangeLot, "EXCHANGE", "全服交易所", retSummary, new List<string>(), payload));
        }
    }

    private void InsertEscrowDeliveryLocked(
        SqliteTransaction tx,
        string transferId,
        string nonce,
        TransferKind kind,
        string fromId,
        string fromName,
        string toId,
        string summary,
        byte[] payload,
        long now)
    {
        using var ins = _conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO escrow_transfers
                (transfer_id, client_nonce, kind, from_player_id, from_player_name, to_player_id,
                 target_settlement_key, pawn_uids_json, declared_value, summary, state, payload_blob, created_at, updated_at)
            VALUES ($tid, $nonce, $kind, $fromId, $fromName, $toId, '', '[]', 0, $sum, $state, $blob, $now, $now)
            """;
        ins.Parameters.AddWithValue("$tid", transferId);
        ins.Parameters.AddWithValue("$nonce", nonce);
        ins.Parameters.AddWithValue("$kind", (int)kind);
        ins.Parameters.AddWithValue("$fromId", fromId);
        ins.Parameters.AddWithValue("$fromName", fromName);
        ins.Parameters.AddWithValue("$toId", toId);
        ins.Parameters.AddWithValue("$sum", summary);
        ins.Parameters.AddWithValue("$state", (int)TransferState.Locked);
        ins.Parameters.AddWithValue("$blob", payload);
        ins.Parameters.AddWithValue("$now", now);
        ins.ExecuteNonQuery();
    }

    public void WriteAudit(string severity, string category, string playerId, string detail)
    {
        lock (_dbLock)
        {
            WriteAuditLocked(severity, category, playerId, detail);
        }
    }

    private void WriteAuditLocked(string severity, string category, string playerId, string detail, SqliteTransaction? tx = null)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO audit_logs (unix_time, severity, category, player_id, detail) VALUES ($t, $sev, $cat, $pid, $det)";
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$sev", severity);
        cmd.Parameters.AddWithValue("$cat", category);
        cmd.Parameters.AddWithValue("$pid", playerId ?? string.Empty);
        cmd.Parameters.AddWithValue("$det", detail ?? string.Empty);
        cmd.ExecuteNonQuery();
    }

    private void UpsertPawnStateLocked(
        SqliteTransaction tx,
        string pawnUid,
        string ownerPlayerId,
        PawnLocationState state,
        string hostSettlementKey,
        string activeTransferId,
        long now)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO pawn_registry (pawn_uid, owner_player_id, location_state, host_settlement_key, active_transfer_id, updated_at)
            VALUES ($uid, $owner, $state, $stl, $tid, $now)
            ON CONFLICT(pawn_uid) DO UPDATE SET
                location_state = excluded.location_state,
                host_settlement_key = excluded.host_settlement_key,
                active_transfer_id = excluded.active_transfer_id,
                updated_at = excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$uid", pawnUid);
        cmd.Parameters.AddWithValue("$owner", ownerPlayerId);
        cmd.Parameters.AddWithValue("$state", (int)state);
        cmd.Parameters.AddWithValue("$stl", hostSettlementKey ?? string.Empty);
        cmd.Parameters.AddWithValue("$tid", activeTransferId ?? string.Empty);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
    }

    private SettlementInfoDto? GetSettlementLocked(string key)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT settlement_key, owner_player_id, owner_name, settlement_name, tile_id, layer_id,
                   colonists, wealth, days_passed, coop_open, under_raid, protection_until_unix
            FROM settlements WHERE settlement_key = $key
            """;
        cmd.Parameters.AddWithValue("$key", key);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadSettlement(r) : null;
    }

    private static SettlementInfoDto ReadSettlement(SqliteDataReader r) => new()
    {
        SettlementKey = r.GetString(0),
        OwnerPlayerId = r.GetString(1),
        OwnerName = r.GetString(2),
        SettlementName = r.GetString(3),
        TileId = r.GetInt32(4),
        LayerId = r.GetInt32(5),
        ColonistCount = r.GetInt32(6),
        Wealth = r.GetInt32(7),
        DaysPassed = r.GetInt32(8),
        CoopOpen = r.GetInt32(9) != 0,
        UnderRaid = r.GetInt32(10) != 0,
        ProtectionUntilUnix = r.GetInt64(11)
    };

    public List<(string PlayerId, string DisplayName)> GetKnownPlayers(int limit = 200)
    {
        var result = new List<(string PlayerId, string DisplayName)>();
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT player_id, display_name FROM players ORDER BY last_seen DESC LIMIT $limit";
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                result.Add((reader.GetString(0), reader.GetString(1)));
        }
        return result;
    }

    public int ResetAllWorldData(string actorId)
    {
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            int clearedSettlements = 0;
            using (var cnt = _conn.CreateCommand())
            {
                cnt.Transaction = tx;
                cnt.CommandText = "SELECT COUNT(*) FROM settlements";
                clearedSettlements = Convert.ToInt32(cnt.ExecuteScalar() ?? 0L);
            }

            foreach (string table in new[]
                     {
                         "managed_saves", "settlements", "diplomacy", "exchange_offers",
                         "revoked_pawns", "prisoner_ransoms", "escrow_transfers", "pawn_registry"
                     })
            {
                using var del = _conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = $"DELETE FROM {table}";
                del.ExecuteNonQuery();
            }

            using (var resetPlayers = _conn.CreateCommand())
            {
                resetPlayers.Transaction = tx;
                resetPlayers.CommandText = "UPDATE players SET last_save_guid = '', last_ticks_game = 0";
                resetPlayers.ExecuteNonQuery();
            }

            WriteAuditLocked("WARN", "WORLD_RESET", actorId, $"Reset all world data ({clearedSettlements} settlements cleared).", tx);
            tx.Commit();
            return clearedSettlements;
        }
    }

    private long CountPlayersLocked()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM players";
        return (long)(cmd.ExecuteScalar() ?? 0L);
    }

    private static string GenerateToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    private static string HashToken(string token)
    {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes("RimSphere.v1::" + token));
        return Convert.ToHexString(bytes);
    }

    private static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            if (!char.IsControl(c) && c != '<' && c != '>')
                sb.Append(c);
        }
        return sb.ToString();
    }

    public void Dispose() => _conn.Dispose();
}
