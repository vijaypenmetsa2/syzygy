using System.Collections.Concurrent;
using Syzygy.Core;

namespace Syzygy.Server;

public sealed class TokenService(Accounts accounts, OAuthClient oauth)
{
    static readonly TimeSpan MinRemaining = TimeSpan.FromMinutes(5);
    readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();
    readonly ConcurrentDictionary<string, TokenResponse> _cache = new();

    public void Forget(string id) => _cache.TryRemove(id, out _);

    TokenResponse? Fresh(string id) =>
        _cache.TryGetValue(id, out var t) && t.ExpiresUtc - DateTimeOffset.UtcNow > MinRemaining ? t : null;

    /// <summary>Null = unknown account. Throws ReauthRequiredException when the refresh token is dead.</summary>
    public async Task<TokenResponse?> GetAsync(string id, CancellationToken ct)
    {
        if (Fresh(id) is { } hit) return hit;

        // One refresh at a time per account: refresh tokens rotate, so racing callers would invalidate each other.
        var gate = _gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (Fresh(id) is { } hit2) return hit2;
            var acc = accounts.Get(id);
            if (acc is null) return null;
            if (acc.ReauthRequired) throw new ReauthRequiredException();
            var refresh = accounts.GetRefreshToken(id)!;

            OAuthTokens r;
            try { r = await oauth.RefreshAsync(acc.Kind, refresh, ct); }
            catch (ReauthRequiredException)
            {
                accounts.MarkReauth(id);
                _cache.TryRemove(id, out _);
                throw;
            }
            if (r.RefreshToken is { } rotated && rotated != refresh) accounts.SetRefreshToken(id, rotated);
            var t = new TokenResponse(r.AccessToken, DateTimeOffset.UtcNow.AddSeconds(r.ExpiresIn));
            _cache[id] = t;
            return t;
        }
        finally { gate.Release(); }
    }
}
