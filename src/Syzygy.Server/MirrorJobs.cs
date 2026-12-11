namespace Syzygy.Server;

public sealed record MirrorJob(string AccountId, string TargetPath, int IntervalMinutes, bool Enabled,
    string? LastRunUtc, string? LastStatus, bool Due);

public sealed class MirrorJobs(Db db)
{
    public List<MirrorJob> List() => db.Query(
        "SELECT account_id, target_path, interval_minutes, enabled, last_run_utc, last_status, due FROM mirror_jobs",
        r => new MirrorJob(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3) != 0,
            r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetInt32(6) != 0));

    // A new target path invalidates the cursor so the (later) worker does a full listing.
    public void Save(string accountId, string targetPath, int intervalMinutes, bool enabled) => db.Exec("""
        INSERT INTO mirror_jobs(account_id, target_path, interval_minutes, enabled) VALUES($a,$p,$i,$e)
        ON CONFLICT(account_id) DO UPDATE SET
          cursor = CASE WHEN target_path <> excluded.target_path THEN NULL ELSE cursor END,
          target_path=excluded.target_path, interval_minutes=excluded.interval_minutes, enabled=excluded.enabled
        """, ("$a", accountId), ("$p", targetPath), ("$i", intervalMinutes), ("$e", enabled ? 1 : 0));

    // TODO mirror: the background worker picks up due=1 jobs, runs them, then clears the flag.
    public void RunNow(string accountId) => db.Exec("UPDATE mirror_jobs SET due=1 WHERE account_id=$a", ("$a", accountId));
}
