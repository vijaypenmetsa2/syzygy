using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Syzygy.Core;

namespace Syzygy.Server;

public sealed record OAuthTokens(string AccessToken, string? RefreshToken, int ExpiresIn);
public sealed record Profile(string Email, string DisplayName);
public sealed class ReauthRequiredException : Exception;
public sealed class OAuthException(string error) : Exception($"OAuth error: {error}");

public sealed class OAuthClient(Config cfg, HttpClient http)
{
    sealed record P(string Auth, string Token, string Scope, Creds? Creds, string Slug);

    P For(ProviderKind k) => k == ProviderKind.OneDrive
        ? new("https://login.microsoftonline.com/common/oauth2/v2.0/authorize",
              "https://login.microsoftonline.com/common/oauth2/v2.0/token",
              "offline_access Files.ReadWrite.All User.Read", cfg.Ms, "onedrive")
        : new("https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token",
              "https://www.googleapis.com/auth/drive openid email", cfg.Google, "google");

    public bool IsConfigured(ProviderKind k) => For(k).Creds is not null;
    public static string Slug(ProviderKind k) => k == ProviderKind.OneDrive ? "onedrive" : "google";
    string Redirect(P p) => $"{cfg.PublicUrl}/auth/{p.Slug}/callback";

    public static (string Verifier, string Challenge, string State) NewPkce()
    {
        var verifier = Devices.Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Devices.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge, Devices.Base64Url(RandomNumberGenerator.GetBytes(16)));
    }

    public string AuthUrl(ProviderKind k, string state, string challenge)
    {
        var p = For(k);
        var q = new Dictionary<string, string?>
        {
            ["client_id"] = p.Creds!.Id, ["response_type"] = "code", ["redirect_uri"] = Redirect(p),
            ["scope"] = p.Scope, ["state"] = state, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        };
        if (k == ProviderKind.GoogleDrive) { q["access_type"] = "offline"; q["prompt"] = "consent"; }
        else q["prompt"] = "select_account"; // lets the admin pick a second Microsoft account
        return QueryHelpers.AddQueryString(p.Auth, q);
    }

    public Task<OAuthTokens> ExchangeAsync(ProviderKind k, string code, string verifier, CancellationToken ct = default)
    {
        var p = For(k);
        return PostToken(p, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Redirect(p), ["code_verifier"] = verifier,
        }, ct);
    }

    public async Task<OAuthTokens> RefreshAsync(ProviderKind k, string refreshToken, CancellationToken ct = default)
    {
        var p = For(k);
        try
        {
            var form = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken };
            if (k == ProviderKind.OneDrive) form["scope"] = p.Scope; // Microsoft wants scope on refresh; Google doesn't
            return await PostToken(p, form, ct);
        }
        catch (OAuthException e) when (e.Message.EndsWith("invalid_grant")) { throw new ReauthRequiredException(); }
    }

    async Task<OAuthTokens> PostToken(P p, Dictionary<string, string> form, CancellationToken ct)
    {
        form["client_id"] = p.Creds!.Id;
        form["client_secret"] = p.Creds.Secret;
        using var resp = await http.PostAsync(p.Token, new FormUrlEncodedContent(form), ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (!resp.IsSuccessStatusCode)
            throw new OAuthException(root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                ? e.GetString()! : $"http_{(int)resp.StatusCode}");
        return new(root.GetProperty("access_token").GetString()!,
            root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null,
            root.TryGetProperty("expires_in", out var ex) ? ex.GetInt32() : 3600);
    }

    public async Task<Profile> ProfileAsync(ProviderKind k, string accessToken, CancellationToken ct = default)
    {
        var url = k == ProviderKind.OneDrive ? "https://graph.microsoft.com/v1.0/me" : "https://openidconnect.googleapis.com/v1/userinfo";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var r = doc.RootElement;
        string? S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var email = (k == ProviderKind.OneDrive ? S("mail") ?? S("userPrincipalName") : S("email"))
            ?? throw new InvalidOperationException("Provider returned no email address.");
        return new(email, (k == ProviderKind.OneDrive ? S("displayName") : S("name")) ?? email);
    }
}
