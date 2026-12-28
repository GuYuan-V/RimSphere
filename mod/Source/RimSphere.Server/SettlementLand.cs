using Microsoft.Data.Sqlite;
using RimSphere.Protocol;
using RimSphere.Transport;

namespace RimSphere.Server;

public sealed class LandConflictException(string message) : InvalidOperationException(message);

public sealed partial class ServerDatabase
{
    // settlements tracks the current host/stream. Changing the viewed map must
    // never surrender the other homes, even if this client only reports one.
    private void InitializeLand()
    {
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='settlement_tiles'";
            bool migrate = cmd.ExecuteScalar() == null;
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS settlement_tiles (
                    layer_id INTEGER NOT NULL,
                    tile_id INTEGER NOT NULL,
                    settlement_key TEXT NOT NULL,
                    name TEXT NOT NULL,
                    PRIMARY KEY(layer_id, tile_id)
                );
                CREATE INDEX IF NOT EXISTS claimed_by_colony ON settlement_tiles(settlement_key);
                CREATE TRIGGER IF NOT EXISTS clear_colony_tiles AFTER DELETE ON settlements
                BEGIN
                    DELETE FROM settlement_tiles WHERE settlement_key=OLD.settlement_key;
                END;
                """;
            cmd.ExecuteNonQuery();
            // Old rows only have a last-active timestamp. Prefer the first surviving
            // row, keep conflicting data intact and never re-import it on restart.
            if (migrate)
            {
                cmd.CommandText = """
                    INSERT OR IGNORE INTO settlement_tiles(layer_id,tile_id,settlement_key,name)
                    SELECT layer_id,tile_id,settlement_key,settlement_name FROM settlements
                    WHERE layer_id BETWEEN 0 AND 65535 AND tile_id BETWEEN 0 AND 16777215 ORDER BY rowid;
                    """;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    private const string LandQuery = """
        SELECT t.layer_id,t.tile_id,t.name,t.settlement_key,s.owner_player_id,s.owner_name
        FROM settlement_tiles t JOIN settlements s ON s.settlement_key=t.settlement_key
        """;
    private static LandClaim ReadLand(SqliteDataReader r) =>
        new(new(r.GetInt32(0), r.GetInt32(1)), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5));

    public List<LandClaim> GetLandClaims()
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = LandQuery + " ORDER BY t.layer_id,t.tile_id";
            using var r = cmd.ExecuteReader();
            List<LandClaim> rows = [];
            while (r.Read()) rows.Add(ReadLand(r));
            return rows;
        }
    }

    public LandClaim? GetLand(HomeTile site) => GetLand(site, null);

    private LandClaim? GetLand(HomeTile site, SqliteTransaction? tx)
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = LandQuery + " WHERE t.layer_id=$l AND t.tile_id=$t";
            cmd.Parameters.AddWithValue("$l", site.Layer);
            cmd.Parameters.AddWithValue("$t", site.Tile);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadLand(r) : null;
        }
    }

    private void ClaimHomes(SqliteTransaction tx, string owner, string key, SettlementRegisterPacket reg,
        IReadOnlyList<LandClaim>? homes)
    {
        if (key.Length > 160 || key.Any(char.IsControl) || homes?.Count > LandPacket.MaxHomes)
            throw new LandConflictException("殖民地标识或据点数量无效。");
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM settlements WHERE settlement_key=$key COLLATE NOCASE
            AND (owner_player_id<>$owner OR settlement_key<>$key)
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$owner", owner);
        if (cmd.ExecuteScalar() != null) throw new LandConflictException("无法登记其他玩家的殖民地。");

        var sites = new Dictionary<HomeTile, string>();
        if (homes != null)
            foreach (var h in homes) sites[h.Site] = h.Name;
        sites[new(reg.LayerId, reg.TileId)] = reg.SettlementName;
        cmd.CommandText = """
            INSERT INTO settlement_tiles(layer_id,tile_id,settlement_key,name) VALUES ($l,$t,$key,$n)
            ON CONFLICT(layer_id,tile_id) DO UPDATE SET name=excluded.name
            WHERE settlement_tiles.settlement_key=excluded.settlement_key
            """;
        var l = cmd.Parameters.Add("$l", SqliteType.Integer);
        var t = cmd.Parameters.Add("$t", SqliteType.Integer);
        var n = cmd.Parameters.Add("$n", SqliteType.Text);
        foreach (var (site, name) in sites)
        {
            if (!site.Valid) throw new LandConflictException("无法登记无效的星球地块。");
            l.Value = site.Layer;
            t.Value = site.Tile;
            n.Value = PublicRoomListing.Text(SanitizeName(name), 96);
            if (cmd.ExecuteNonQuery() == 0)
                throw new LandConflictException(GetLand(site, tx)?.Occupied ?? "此地块已被占用。");
        }
        cmd.CommandText = "SELECT COUNT(*) FROM settlement_tiles WHERE settlement_key=$key";
        if (Convert.ToInt64(cmd.ExecuteScalar()) > LandPacket.MaxHomes)
            throw new LandConflictException($"登记的据点已达 {LandPacket.MaxHomes} 个，请先释放弃置的地块。");
    }

    // The caller must match both owner and the specific colony, including
    // when an old client replays an abandonment after the tile changed hands.
    internal bool ReleaseLand(HomeTile site, string player, string key, string actor, out bool last)
    {
        last = false;
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            if (GetLand(site, tx) is not { } row || row.Player != player || row.Key != key) return false;
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$l", site.Layer);
            cmd.Parameters.AddWithValue("$t", site.Tile);
            cmd.CommandText = "DELETE FROM settlement_tiles WHERE layer_id=$l AND tile_id=$t AND settlement_key=$key";
            if (cmd.ExecuteNonQuery() != 1) return false;
            cmd.CommandText = "SELECT 1 FROM settlement_tiles WHERE settlement_key=$key LIMIT 1";
            last = cmd.ExecuteScalar() == null;
            cmd.CommandText = last ? "DELETE FROM settlements WHERE settlement_key=$key" : """
                UPDATE settlements SET (layer_id,tile_id,settlement_name) = (
                    SELECT layer_id,tile_id,name FROM settlement_tiles WHERE settlement_key=$key
                    ORDER BY layer_id,tile_id LIMIT 1
                ) WHERE settlement_key=$key AND layer_id=$l AND tile_id=$t
                """;
            cmd.ExecuteNonQuery();
            WriteAuditLocked("INFO", "LAND_RELEASE", actor, $"Released {site.Layer}/{site.Tile} from {key}", tx);
            tx.Commit();
            return true;
        }
    }
}
