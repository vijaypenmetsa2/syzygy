using Microsoft.Data.Sqlite;

namespace Syzygy.Client;

/// <summary>state.db: what we have materialised locally per account, plus sync cursors. A connection per call; SQLite serialises writers.</summary>
public sealed class StateDb
{
    readonly string _cs = new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(AppPaths.DataDir, "state.db"),
        Pooling = true,
    }.ToString();

    public StateDb()
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS items(
              account_id TEXT NOT NULL, cloud_id TEXT NOT NULL, parent_cloud_id TEXT, rel_path TEXT NOT NULL,
              name TEXT NOT NULL, version TEXT, size INTEGER NOT NULL, is_folder INTEGER NOT NULL,
              is_native INTEGER NOT NULL DEFAULT 0, web_url TEXT,
              PRIMARY KEY(account_id, cloud_id));
            CREATE TABLE IF NOT EXISTS cursors(account_id TEXT PRIMARY KEY, cursor TEXT);
            -- write path queue (moves, deletes, re-uploads); plain uploads are rediscovered by the startup scan.
            CREATE TABLE IF NOT EXISTS pending_ops(
              id INTEGER PRIMARY KEY, account_id TEXT NOT NULL, kind TEXT NOT NULL,
              rel_path TEXT, cloud_id TEXT, payload TEXT, attempts INTEGER NOT NULL DEFAULT 0, created_utc TEXT NOT NULL,
              next_attempt_utc TEXT);
            """);
        try { Exec(c, "ALTER TABLE pending_ops ADD COLUMN next_attempt_utc TEXT"); } catch (SqliteException) { } // db from before the write path
        using var m = c.CreateCommand();
        m.CommandText = "SELECT COALESCE(MAX(id),0) FROM pending_ops";
        _opSeq = (long)m.ExecuteScalar()!;
    }

    long _opSeq;
    /// <summary>Ids order the write queue across accounts; persisted ops keep theirs across restarts.</summary>
    public long NextOpId() => Interlocked.Increment(ref _opSeq);

    public sealed record OpRow(long Id, string Kind, string? RelPath, string? CloudId, string? Payload, int Attempts, DateTime NextAttemptUtc);

    public void SaveOp(string accountId, OpRow o)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO pending_ops(id,account_id,kind,rel_path,cloud_id,payload,attempts,created_utc,next_attempt_utc)
            VALUES($id,$a,$k,$r,$c,$p,$n,$t,$x)
            """;
        cmd.Parameters.AddWithValue("$id", o.Id);
        cmd.Parameters.AddWithValue("$a", accountId);
        cmd.Parameters.AddWithValue("$k", o.Kind);
        cmd.Parameters.AddWithValue("$r", (object?)o.RelPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$c", (object?)o.CloudId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$p", (object?)o.Payload ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$n", o.Attempts);
        cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$x", o.NextAttemptUtc.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public void UpdateOp(long id, int attempts, DateTime nextAttemptUtc)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE pending_ops SET attempts=$n, next_attempt_utc=$x WHERE id=$id";
        cmd.Parameters.AddWithValue("$n", attempts);
        cmd.Parameters.AddWithValue("$x", nextAttemptUtc.ToString("o"));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public void DeleteOp(long id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM pending_ops WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public List<OpRow> LoadOps(string accountId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,kind,rel_path,cloud_id,payload,attempts,next_attempt_utc FROM pending_ops WHERE account_id=$a ORDER BY id";
        cmd.Parameters.AddWithValue("$a", accountId);
        using var r = cmd.ExecuteReader();
        var list = new List<OpRow>();
        while (r.Read())
            list.Add(new OpRow(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.GetInt32(5),
                r.IsDBNull(6) ? DateTime.UtcNow : DateTime.Parse(r.GetString(6), null, System.Globalization.DateTimeStyles.RoundtripKind)));
        return list;
    }

    /// <summary>Forces the next poll to do a full listing (used to restore the cloud copy after a conflict).</summary>
    public void ClearCursor(string accountId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM cursors WHERE account_id=$a";
        cmd.Parameters.AddWithValue("$a", accountId);
        cmd.ExecuteNonQuery();
    }

    SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        return c;
    }

    static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public List<ItemRow> LoadItems(string accountId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT cloud_id,parent_cloud_id,rel_path,name,version,size,is_folder,is_native,web_url FROM items WHERE account_id=$a";
        cmd.Parameters.AddWithValue("$a", accountId);
        using var r = cmd.ExecuteReader();
        var list = new List<ItemRow>();
        while (r.Read())
            list.Add(new ItemRow(accountId, r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.GetInt64(5), r.GetInt64(6) != 0, r.GetInt64(7) != 0, r.IsDBNull(8) ? null : r.GetString(8)));
        return list;
    }

    public string? GetCursor(string accountId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT cursor FROM cursors WHERE account_id=$a";
        cmd.Parameters.AddWithValue("$a", accountId);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Atomically applies row changes and (optionally) the new cursor.</summary>
    public void Commit(string accountId, IEnumerable<ItemRow> upserts, IEnumerable<string> removedIds, string? cursor)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var id in removedIds)
        {
            using var d = c.CreateCommand();
            d.Transaction = tx;
            d.CommandText = "DELETE FROM items WHERE account_id=$a AND cloud_id=$i";
            d.Parameters.AddWithValue("$a", accountId);
            d.Parameters.AddWithValue("$i", id);
            d.ExecuteNonQuery();
        }
        foreach (var it in upserts)
        {
            using var u = c.CreateCommand();
            u.Transaction = tx;
            u.CommandText = """
                INSERT OR REPLACE INTO items(account_id,cloud_id,parent_cloud_id,rel_path,name,version,size,is_folder,is_native,web_url)
                VALUES($a,$i,$p,$r,$n,$v,$s,$f,$nat,$w)
                """;
            u.Parameters.AddWithValue("$a", accountId);
            u.Parameters.AddWithValue("$i", it.CloudId);
            u.Parameters.AddWithValue("$p", (object?)it.ParentId ?? DBNull.Value);
            u.Parameters.AddWithValue("$r", it.RelPath);
            u.Parameters.AddWithValue("$n", it.Name);
            u.Parameters.AddWithValue("$v", (object?)it.Version ?? DBNull.Value);
            u.Parameters.AddWithValue("$s", it.Size);
            u.Parameters.AddWithValue("$f", it.IsFolder ? 1 : 0);
            u.Parameters.AddWithValue("$nat", it.IsNative ? 1 : 0);
            u.Parameters.AddWithValue("$w", (object?)it.WebUrl ?? DBNull.Value);
            u.ExecuteNonQuery();
        }
        if (cursor is not null)
        {
            using var k = c.CreateCommand();
            k.Transaction = tx;
            k.CommandText = "INSERT OR REPLACE INTO cursors(account_id,cursor) VALUES($a,$c)";
            k.Parameters.AddWithValue("$a", accountId);
            k.Parameters.AddWithValue("$c", cursor);
            k.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
