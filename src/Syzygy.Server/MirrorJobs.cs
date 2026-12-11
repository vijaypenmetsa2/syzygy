using Microsoft.AspNetCore.DataProtection;

namespace Syzygy.Server;

public sealed record MirrorJob(string AccountId, string TargetPath, int IntervalMinutes, bool Enabled,
    string? LastRunUtc, string? LastStatus, bool Due,
    string DestKind = "local", FtpsSettings? Ftps = null, bool HasPassword = false)
{
    public bool IsFtps => DestKind == "ftps";
}

/// <summary>Validated form input for saving a job.</summary>
public sealed record MirrorSpec(int Minutes, bool Enabled, string Kind, string TargetPath, FtpsSettings? Ftps, string? NewPassword);

public sealed class MirrorJobs(Db db, IDataProtectionProvider? dp = null)
{
    readonly IDataProtector _p = (dp ?? new EphemeralDataProtectionProvider()).CreateProtector("Syzygy.FtpPassword");

    readonly ITimeLimitedDataProtector _pending = (dp ?? new EphemeralDataProtectionProvider()).CreateProtector("Syzygy.FtpPendingPassword").ToTimeLimitedDataProtector();

    /// <summary>Opaque 10-minute blob bound to the account, so a typed password survives Test connection -> Trust without being rendered.</summary>
    public string ProtectPending(string accountId, string password) =>
        _pending.Protect(accountId + "\n" + password, TimeSpan.FromMinutes(10));

    /// <summary>The password in the blob, or null when it is empty, expired, invalid or for another account.</summary>
    public string? UnprotectPending(string accountId, string? blob)
    {
        if (string.IsNullOrEmpty(blob)) return null;
        try { return _pending.Unprotect(blob).Split('\n', 2) is [var a, var pw] && a == accountId && pw.Length > 0 ? pw : null; }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    const string Cols = "account_id, target_path, interval_minutes, enabled, last_run_utc, last_status, due, dest_kind, ftp_host, ftp_port, ftp_user, ftp_folder, ftp_tls, ftp_cert_sha256, ftp_password_enc";

    static MirrorJob Map(Microsoft.Data.Sqlite.SqliteDataReader r)
    {
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        var kind = r.GetString(7);
        return new(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3) != 0, S(4), S(5), r.GetInt32(6) != 0, kind,
            kind == "ftps" ? new FtpsSettings(S(8) ?? "", r.GetInt32(9), S(10) ?? "", S(11) ?? "", r.GetString(12) == "implicit", S(13)) : null,
            S(14) is { Length: > 0 });
    }

    public List<MirrorJob> List() => db.Query($"SELECT {Cols} FROM mirror_jobs", Map);

    public MirrorJob? Get(string accountId) => db.Query($"SELECT {Cols} FROM mirror_jobs WHERE account_id=$a", Map, ("$a", accountId)).FirstOrDefault();

    /// <summary>The decrypted FTPS password, only for connecting. Never log or render it.</summary>
    public string? GetFtpPassword(string accountId) =>
        db.Query("SELECT ftp_password_enc FROM mirror_jobs WHERE account_id=$a", r => r.IsDBNull(0) ? null : _p.Unprotect(r.GetString(0)), ("$a", accountId)).FirstOrDefault();

    /// <summary>Local-folder job. A new target path invalidates the cursor (full listing) and the item map (it describes the old folder).</summary>
    public void Save(string accountId, string targetPath, int intervalMinutes, bool enabled) =>
        Save(accountId, intervalMinutes, enabled, "local", targetPath, null, null, null);

    /// <summary>
    /// Changing the destination clears the cursor and item map. <paramref name="newPassword"/> null/empty keeps the saved one.
    /// The pinned certificate is kept only while host/port/TLS mode are unchanged, unless <paramref name="trustFingerprint"/> sets it.
    /// </summary>
    public void Save(string accountId, int intervalMinutes, bool enabled, string destKind, string targetPath,
        FtpsSettings? ftps, string? newPassword, string? trustFingerprint)
    {
        var old = Get(accountId);
        var ftp = destKind == "ftps" && ftps is not null;
        var changed = old is not null && (old.DestKind != destKind || (ftp
            ? old.Ftps is null || !old.Ftps.Host.Equals(ftps!.Host, StringComparison.OrdinalIgnoreCase) || old.Ftps.Port != ftps.Port || old.Ftps.Folder != ftps.Folder
            : old.TargetPath != targetPath));
        var cert = trustFingerprint ?? (old?.Ftps is { } o && ftps is not null && o.Host.Equals(ftps.Host, StringComparison.OrdinalIgnoreCase) && o.Port == ftps.Port && o.Implicit == ftps.Implicit ? o.CertSha256 : null);
        var enc = string.IsNullOrEmpty(newPassword) ? null : _p.Protect(newPassword);

        IEnumerable<(string, (string, object?)[])> Stmts()
        {
            if (changed) yield return ("DELETE FROM mirror_items WHERE account_id=$a", [("$a", accountId)]);
            yield return ("""
                INSERT INTO mirror_jobs(account_id, target_path, interval_minutes, enabled, dest_kind) VALUES($a,$p,$i,$e,$k)
                ON CONFLICT(account_id) DO UPDATE SET
                  cursor = CASE WHEN $ch=1 THEN NULL ELSE cursor END,
                  target_path = CASE WHEN $k='local' THEN excluded.target_path ELSE target_path END,
                  interval_minutes=excluded.interval_minutes, enabled=excluded.enabled, dest_kind=excluded.dest_kind
                """, [("$a", accountId), ("$p", ftp ? "" : targetPath), ("$i", intervalMinutes), ("$e", enabled ? 1 : 0), ("$k", destKind), ("$ch", changed ? 1 : 0)]);
            if (ftp)
                yield return ("""
                    UPDATE mirror_jobs SET ftp_host=$h, ftp_port=$po, ftp_user=$u, ftp_folder=$f, ftp_tls=$t, ftp_cert_sha256=$c,
                      ftp_password_enc = COALESCE($pw, ftp_password_enc) WHERE account_id=$a
                    """, [("$a", accountId), ("$h", ftps!.Host), ("$po", ftps.Port), ("$u", ftps.User), ("$f", ftps.Folder),
                          ("$t", ftps.Implicit ? "implicit" : "explicit"), ("$c", cert), ("$pw", enc)]);
        }
        db.Transaction(Stmts());
    }

    public void ClearDue(string accountId) => db.Exec("UPDATE mirror_jobs SET due=0 WHERE account_id=$a", ("$a", accountId));

    public void Finish(string accountId, string status) => db.Exec(
        "UPDATE mirror_jobs SET last_run_utc=$t, last_status=$s WHERE account_id=$a",
        ("$t", Db.Now()), ("$s", status), ("$a", accountId));

    public void RunNow(string accountId) => db.Exec("UPDATE mirror_jobs SET due=1 WHERE account_id=$a", ("$a", accountId));
}
