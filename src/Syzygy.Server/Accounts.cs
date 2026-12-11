using Microsoft.AspNetCore.DataProtection;
using Syzygy.Core;

namespace Syzygy.Server;

public sealed record Account(string Id, ProviderKind Kind, string DisplayName, string Email, bool ReauthRequired);

public sealed class Accounts(Db db, IDataProtectionProvider dp)
{
    readonly IDataProtector _p = dp.CreateProtector("Syzygy.RefreshToken");

    static Account Map(Microsoft.Data.Sqlite.SqliteDataReader r) =>
        new(r.GetString(0), Enum.Parse<ProviderKind>(r.GetString(1)), r.GetString(2), r.GetString(3), r.GetInt32(4) != 0);

    const string Cols = "id, kind, display_name, email, reauth_required";

    public List<Account> List() => db.Query($"SELECT {Cols} FROM accounts ORDER BY kind, email", Map);

    public Account? Get(string id) => db.Query($"SELECT {Cols} FROM accounts WHERE id=$i", Map, ("$i", id)).FirstOrDefault();

    public string? GetRefreshToken(string id) =>
        db.Query("SELECT refresh_token_enc FROM accounts WHERE id=$i", r => _p.Unprotect(r.GetString(0)), ("$i", id)).FirstOrDefault();

    /// <summary>Same provider + email updates the existing row (and clears reauth_required).</summary>
    public string Upsert(ProviderKind kind, string email, string name, string refreshToken)
    {
        var enc = _p.Protect(refreshToken);
        var existing = db.Query("SELECT id FROM accounts WHERE kind=$k AND email=$e COLLATE NOCASE",
            r => r.GetString(0), ("$k", kind.ToString()), ("$e", email)).FirstOrDefault();
        if (existing is not null)
        {
            db.Exec("UPDATE accounts SET refresh_token_enc=$t, display_name=$n, reauth_required=0 WHERE id=$i",
                ("$t", enc), ("$n", name), ("$i", existing));
            return existing;
        }
        var id = Guid.NewGuid().ToString("N");
        db.Exec("INSERT INTO accounts(id,kind,display_name,email,refresh_token_enc,created_utc) VALUES($i,$k,$n,$e,$t,$c)",
            ("$i", id), ("$k", kind.ToString()), ("$n", name), ("$e", email), ("$t", enc), ("$c", Db.Now()));
        return id;
    }

    public void SetRefreshToken(string id, string token) =>
        db.Exec("UPDATE accounts SET refresh_token_enc=$t WHERE id=$i", ("$t", _p.Protect(token)), ("$i", id));

    public void MarkReauth(string id) => db.Exec("UPDATE accounts SET reauth_required=1 WHERE id=$i", ("$i", id));

    public void Remove(string id)
    {
        db.Exec("DELETE FROM mirror_items WHERE account_id=$i", ("$i", id));
        db.Exec("DELETE FROM mirror_jobs WHERE account_id=$i", ("$i", id));
        db.Exec("DELETE FROM accounts WHERE id=$i", ("$i", id));
    }
}
