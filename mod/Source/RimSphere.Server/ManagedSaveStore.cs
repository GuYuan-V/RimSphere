using Microsoft.Data.Sqlite;

namespace RimSphere.Server;

public sealed record SaveVersion(long Version, string PlayerId, string Name, string Guid, long Tick,
    string Digest, long Created, bool Approved, bool Held, int Bytes);

internal sealed class SaveSpaceException : IOException;

public sealed partial class ServerDatabase
{
    internal const int SaveHistory = 5;
    internal long SaveQuota { get; set; }
    internal long SaveUsage()
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT coalesce(sum(length(payload)),0) FROM managed_saves";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    internal void SetLoadedSave(string owner, string guid, long tick)
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE players SET last_save_guid=$g,last_ticks_game=$t WHERE player_id=$o";
            cmd.Parameters.AddWithValue("$o", owner);
            cmd.Parameters.AddWithValue("$g", guid);
            cmd.Parameters.AddWithValue("$t", tick);
            cmd.ExecuteNonQuery();
        }
    }

    public List<SaveVersion> SaveVersions(string? owner = null)
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT s.version,s.owner,p.display_name,s.guid,s.tick,s.digest,s.created,s.approved,s.held,length(s.payload)
                FROM managed_saves s JOIN players p ON s.owner=p.player_id
                """ + (owner == null ? "" : " WHERE s.owner=$owner") + " ORDER BY s.owner,s.version DESC";
            if (owner != null) cmd.Parameters.AddWithValue("$owner", owner);
            using var rows = cmd.ExecuteReader();
            var list = new List<SaveVersion>();
            while (rows.Read())
                list.Add(new(rows.GetInt64(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetInt64(4),
                    rows.GetString(5), rows.GetInt64(6), rows.GetBoolean(7), rows.GetBoolean(8), rows.GetInt32(9)));
            return list;
        }
    }

    internal byte[]? ReadSave(string owner, long version)
    {
        lock (_dbLock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT payload FROM managed_saves WHERE owner=$o AND version=$v AND approved=1";
            cmd.Parameters.AddWithValue("$o", owner);
            cmd.Parameters.AddWithValue("$v", version);
            return cmd.ExecuteScalar() as byte[];
        }
    }

    internal void WriteSave(string owner, long parent, string guid, long tick, string digest, byte[] bytes)
    {
        lock (_dbLock)
        {
            var head = SaveVersions(owner).FirstOrDefault();
            if ((head?.Version ?? 0) != parent || head != null &&
                (!head.Approved || head.Held || head.Guid != guid || tick < head.Tick))
                throw new InvalidDataException("存档基线不一致。");
            InsertVersion(owner, guid, tick, digest, bytes, head != null, owner, $"parent={parent}");
        }
    }

    // Store each revision with its owner and verification metadata.
    private void InsertVersion(string owner, string guid, long tick, string digest, byte[] bytes,
        bool approved, string actor, string reason)
    {
        using var tx = _conn.BeginTransaction();
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$o", owner);
        cmd.CommandText = "SELECT coalesce(sum(length(payload)),0) FROM managed_saves";
        long originalBytes = SaveQuota > 0 ? Convert.ToInt64(cmd.ExecuteScalar()) : 0;
        cmd.Parameters.AddWithValue("$keep", SaveHistory - 1);
        cmd.CommandText = """
            DELETE FROM managed_saves WHERE owner=$o AND version NOT IN
                (SELECT version FROM managed_saves WHERE owner=$o ORDER BY version DESC LIMIT $keep)
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT coalesce(sum(length(payload)),0) FROM managed_saves";
        if (SaveQuota > 0 && Convert.ToInt64(cmd.ExecuteScalar()) + bytes.Length > Math.Max(SaveQuota, originalBytes))
            throw new SaveSpaceException();
        cmd.CommandText = """
            INSERT INTO managed_saves(owner,guid,tick,digest,created,approved,payload)
            VALUES($o,$g,$tick,$digest,$now,$approved,$bytes)
            """;
        cmd.Parameters.AddWithValue("$g", guid);
        cmd.Parameters.AddWithValue("$tick", tick);
        cmd.Parameters.AddWithValue("$digest", digest);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$approved", approved);
        cmd.Parameters.AddWithValue("$bytes", bytes);
        cmd.ExecuteNonQuery();
        WriteAuditLocked("INFO", "SAVE_VERSION", actor, $"owner={owner} {reason} tick={tick}", tx);
        tx.Commit();
    }

    // Check the expected revision before changing the active save.
    internal bool ReviewSave(string owner, long expected, string action, long target, string actor)
    {
        lock (_dbLock)
        {
            var history = SaveVersions(owner);
            var head = history.FirstOrDefault();
            if (head == null || head.Version != expected) return false;
            if (action == "restore")
            {
                var prior = history.FirstOrDefault(s => s.Version == target && s.Approved && !s.Held);
                if (prior == null || prior == head) return false;
                var data = ReadSave(owner, target)!;
                if (Protocol.ManagedSavePacket.Hash(data) != prior.Digest) return false;
                InsertVersion(owner, prior.Guid, prior.Tick, prior.Digest, data, true, actor, $"restore={target}");
                return true;
            }
            string? sql = action switch
            {
                "approve" when !head.Approved || head.Held => "UPDATE managed_saves SET approved=1,held=0",
                "reject" when !head.Approved => "DELETE FROM managed_saves",
                "hold" when !head.Held && head.Approved => "UPDATE managed_saves SET held=1",
                _ => null
            };
            if (sql == null) return false;
            using var tx = _conn.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql + " WHERE owner=$owner AND version=$version";
            cmd.Parameters.AddWithValue("$owner", owner);
            cmd.Parameters.AddWithValue("$version", expected);
            if (cmd.ExecuteNonQuery() != 1) return false;
            WriteAuditLocked("WARN", "SAVE_REVIEW", actor, $"{action} owner={owner} version={expected}", tx);
            tx.Commit();
            return true;
        }
    }
}
