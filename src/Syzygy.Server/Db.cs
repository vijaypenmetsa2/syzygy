using Microsoft.Data.Sqlite;

namespace Syzygy.Server;

public sealed class Db
{
    readonly string _cs;

    public Db(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataDir, "syzygy.db") }.ToString();
        Exec("PRAGMA journal_mode=WAL");
        Exec("""
            CREATE TABLE IF NOT EXISTS accounts(
              id TEXT PRIMARY KEY, kind TEXT NOT NULL, display_name TEXT NOT NULL, email TEXT NOT NULL,
              refresh_token_enc TEXT NOT NULL, created_utc TEXT NOT NULL,
              reauth_required INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS devices(
              id TEXT PRIMARY KEY, name TEXT NOT NULL, token_hash TEXT NOT NULL UNIQUE,
              created_utc TEXT NOT NULL, last_seen_utc TEXT);
            CREATE TABLE IF NOT EXISTS pairing_codes(code TEXT PRIMARY KEY, expires_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS mirror_jobs(
              account_id TEXT PRIMARY KEY, target_path TEXT NOT NULL, interval_minutes INTEGER NOT NULL,
              enabled INTEGER NOT NULL, cursor TEXT, last_run_utc TEXT, last_status TEXT,
              due INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS mirror_items(
              account_id TEXT NOT NULL, cloud_id TEXT NOT NULL, rel_path TEXT NOT NULL, version TEXT,
              is_folder INTEGER NOT NULL, PRIMARY KEY(account_id, cloud_id));
            """);
        // Safe on old databases: add whichever columns are missing.
        var have = Query("PRAGMA table_info(mirror_jobs)", r => r.GetString(1)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (col, def) in new[] {
            ("due", "INTEGER NOT NULL DEFAULT 0"), ("dest_kind", "TEXT NOT NULL DEFAULT 'local'"), ("ftp_host", "TEXT"),
            ("ftp_port", "INTEGER NOT NULL DEFAULT 21"), ("ftp_user", "TEXT"), ("ftp_password_enc", "TEXT"), ("ftp_folder", "TEXT"),
            ("ftp_tls", "TEXT NOT NULL DEFAULT 'explicit'"), ("ftp_cert_sha256", "TEXT") })
            if (!have.Contains(col)) Exec($"ALTER TABLE mirror_jobs ADD COLUMN {col} {def}");
    }

    public static string Now() => DateTime.UtcNow.ToString("o");

    SqliteCommand Cmd(SqliteConnection c, string sql, (string, object?)[] p)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in p) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        return cmd;
    }

    public int Exec(string sql, params (string, object?)[] p)
    {
        using var c = new SqliteConnection(_cs);
        c.Open();
        using var cmd = Cmd(c, sql, p);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>Runs all statements atomically.</summary>
    public void Transaction(IEnumerable<(string Sql, (string, object?)[] P)> stmts)
    {
        using var c = new SqliteConnection(_cs);
        c.Open();
        using var tx = c.BeginTransaction();
        foreach (var (sql, p) in stmts)
        {
            using var cmd = Cmd(c, sql, p);
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] p)
    {
        using var c = new SqliteConnection(_cs);
        c.Open();
        using var cmd = Cmd(c, sql, p);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }
}
