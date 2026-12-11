using System.Security.Cryptography;
using System.Text;

namespace Syzygy.Server;

public sealed record Device(string Id, string Name, string CreatedUtc, string? LastSeenUtc);

public sealed class Devices(Db db)
{
    // No 0/O/1/I so codes survive being read aloud.
    const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);

    public static string Normalize(string s)
    {
        var t = new string(s.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return t.Length == 8 ? t[..4] + "-" + t[4..] : t;
    }

    public string CreateCode()
    {
        db.Exec("DELETE FROM pairing_codes WHERE expires_utc < $n", ("$n", Db.Now()));
        var chars = new char[8];
        for (var i = 0; i < 8; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        var code = new string(chars, 0, 4) + "-" + new string(chars, 4, 4);
        db.Exec("INSERT INTO pairing_codes(code, expires_utc) VALUES($c,$e)",
            ("$c", code), ("$e", DateTime.UtcNow.Add(CodeLifetime).ToString("o")));
        return code;
    }

    /// <summary>Returns a new device token, or null if the code is unknown/expired/already used.</summary>
    public string? Pair(string code, string deviceName)
    {
        // Single DELETE makes redemption atomic, so a code can never be used twice.
        if (db.Exec("DELETE FROM pairing_codes WHERE code=$c AND expires_utc > $n",
                ("$c", Normalize(code)), ("$n", Db.Now())) != 1) return null;
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        db.Exec("INSERT INTO devices(id,name,token_hash,created_utc) VALUES($i,$n,$h,$c)",
            ("$i", Guid.NewGuid().ToString("N")), ("$n", deviceName), ("$h", Hash(token)), ("$c", Db.Now()));
        return token;
    }

    public Device? Authenticate(string token) => db.Query(
        "UPDATE devices SET last_seen_utc=$n WHERE token_hash=$h RETURNING id, name, created_utc, last_seen_utc",
        r => new Device(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)),
        ("$n", Db.Now()), ("$h", Hash(token))).FirstOrDefault();

    public List<Device> List() => db.Query(
        "SELECT id, name, created_utc, last_seen_utc FROM devices ORDER BY created_utc",
        r => new Device(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));

    public void Revoke(string id) => db.Exec("DELETE FROM devices WHERE id=$i", ("$i", id));

    static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>In-memory attempt limiter per key (client IP). Attempts are counted before the secret is checked, so parallel guesses cannot race past the limit.
/// shortcut: resets on restart.</summary>
public sealed class FailureLimiter(int max, TimeSpan window, int maxKeys = 10_000, Func<DateTime>? clock = null)
{
    readonly Dictionary<string, (int Count, DateTime Start)> _m = [];
    readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);

    /// <summary>False if the key is blocked (or the table is full of live keys: fail closed). Otherwise counts one attempt.</summary>
    public bool TryAcquire(string key)
    {
        lock (_m)
        {
            var now = _now();
            foreach (var k in _m.Where(kv => now - kv.Value.Start >= window).Select(kv => kv.Key).ToList()) _m.Remove(k);
            if (_m.TryGetValue(key, out var e))
            {
                if (e.Count >= max) return false;
                _m[key] = (e.Count + 1, e.Start);
                return true;
            }
            if (_m.Count >= maxKeys) return false;
            _m[key] = (1, now);
            return true;
        }
    }

    public void Reset(string key) { lock (_m) _m.Remove(key); }
}
