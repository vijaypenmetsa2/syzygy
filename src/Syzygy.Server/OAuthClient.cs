using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Syzygy.Core;

namespace Syzygy.Server;

public sealed record OAuthTokens(string AccessToken, string? RefreshToken, int ExpiresIn);
public sealed record Profile(string Email, string DisplayName);
public sealed record DeviceCode(string Code, string UserCode, string VerificationUri, int ExpiresIn, int Interval);
/// <summary>What the admin pasted back after Google's redirect: a full URL or a bare code.</summary>
public sealed record Pasted(string? Code, string? State, string? Error, string? ErrorDescription);
public sealed class ReauthRequiredException : Exception;
public sealed class OAuthException(string error, string? description = null) : Exception($"OAuth error: {error}")
{
    public string Error { get; } = error;
    public string? Description { get; } = description;
}

public sealed partial class OAuthClient(Config cfg, HttpClient http)
{
    const string MsBase = "https://login.microsoftonline.com/common/oauth2/v2.0/";
    const string MsScope = "offline_access Files.ReadWrite.All User.Read";
    const string GoogleAuth = "https://accounts.google.com/o/oauth2/v2/auth";
    const string GoogleToken = "https://oauth2.googleapis.com/token";
    const string GoogleScope = "https://www.googleapis.com/auth/drive openid email";
    // Google accepts any loopback port for Desktop clients; nothing listens here, the admin copies the URL from the failed page.
    public const string GoogleRedirect = "http://127.0.0.1:53682/";

    public bool IsConfigured(ProviderKind k) => k == ProviderKind.OneDrive ? cfg.MsClientId is not null : cfg.Google is not null;
    public static string Slug(ProviderKind k) => k == ProviderKind.OneDrive ? "onedrive" : "google";

    // ---------- Microsoft: device code, public client, no secret ----------

    public async Task<DeviceCode> StartDeviceCodeAsync(CancellationToken ct = default)
    {
        var r = await PostForm(MsBase + "devicecode", new() { ["client_id"] = cfg.MsClientId!, ["scope"] = MsScope }, ct);
        return new(r.GetProperty("device_code").GetString()!, r.GetProperty("user_code").GetString()!,
            r.GetProperty("verification_uri").GetString()!, r.GetProperty("expires_in").GetInt32(),
            r.TryGetProperty("interval", out var i) ? i.GetInt32() : 5);
    }

    /// <summary>Throws OAuthException("authorization_pending" | "slow_down" | ...) until the user finishes.</summary>
    public async Task<OAuthTokens> PollDeviceCodeAsync(string deviceCode, CancellationToken ct = default) =>
        ParseTokens(await PostForm(MsBase + "token", new()
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = cfg.MsClientId!, ["device_code"] = deviceCode,
        }, ct));

    // ---------- Google: desktop client, loopback redirect, paste-back ----------

    public static (string Verifier, string Challenge, string State) NewPkce()
    {
        var verifier = Devices.Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Devices.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge, Devices.Base64Url(RandomNumberGenerator.GetBytes(16)));
    }

    public string GoogleAuthUrl(string state, string challenge) => QueryHelpers.AddQueryString(GoogleAuth, new Dictionary<string, string?>
    {
        ["client_id"] = cfg.Google!.Id, ["response_type"] = "code", ["redirect_uri"] = GoogleRedirect, ["scope"] = GoogleScope,
        ["state"] = state, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        ["access_type"] = "offline", ["prompt"] = "consent",
    });

    public Task<OAuthTokens> ExchangeGoogleAsync(string code, string verifier, CancellationToken ct = default) =>
        PostTokens(GoogleToken, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = GoogleRedirect,
            ["client_id"] = cfg.Google!.Id, ["client_secret"] = cfg.Google.Secret, ["code_verifier"] = verifier,
        }, ct);

    /// <summary>Accepts the full address-bar URL (whitespace/line breaks tolerated) or a raw code.</summary>
    public static Pasted ParsePasted(string? input)
    {
        var s = WhitespaceRx().Replace(input ?? "", "");
        if (s.Length == 0) return new(null, null, null, null);
        if (!s.Contains('?') && !s.Contains("code=") && !s.Contains("error=")) return new(s, null, null, null);
        var rest = s.Contains('?') ? s[(s.IndexOf('?') + 1)..] : s;
        var q = QueryHelpers.ParseQuery(rest.Split('#')[0]);
        string? Q(string k) => q.TryGetValue(k, out var v) && v.Count > 0 && v[0]!.Length > 0 ? v[0] : null;
        return new(Q("code"), Q("state"), Q("error"), Q("error_description"));
    }

    /// <summary>Returns the code to exchange, or null with a user-facing error.</summary>
    public static string? ResolvePasted(string? input, string expectedState, out string? error)
    {
        var p = ParsePasted(input);
        error = null;
        if (p.Error is not null) error = Explain(p.Error, p.ErrorDescription);
        // A pasted URL carries state and must match; a bare code is accepted because a pending flow exists for this session.
        else if (p.State is not null && !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(p.State), Encoding.UTF8.GetBytes(expectedState)))
            error = "That address belongs to a different sign-in attempt. Start again and paste the new address.";
        else if (p.Code is null) error = "Could not find a code in what you pasted. Paste the whole address from the address bar.";
        return error is null ? p.Code : null;
    }

    /// <summary>Plain-language message for provider errors, with the provider's own description appended.</summary>
    public static string Explain(string error, string? description)
    {
        var d = description ?? "";
        var msg = error switch
        {
            "access_denied" or "authorization_declined" => "Sign-in was cancelled or declined.",
            "expired_token" => "The sign-in code expired before it was used. Start again.",
            "admin_policy_enforced" or "org_internal" => "Your school or organization admin has blocked this app. Ask them to allow it.",
            _ when error == "consent_required" || d.Contains("AADSTS65001") || d.Contains("AADSTS90094") || d.Contains("AADSTS900941") =>
                "Your organization requires an admin to approve this app.",
            _ => "The provider reported an error: " + error + ".",
        };
        return d.Length == 0 ? msg : $"{msg} Provider said: {d}";
    }

    [GeneratedRegex(@"\s+")] private static partial Regex WhitespaceRx();

    // ---------- Shared ----------

    public async Task<OAuthTokens> RefreshAsync(ProviderKind k, string refreshToken, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken };
        string url;
        if (k == ProviderKind.OneDrive)
        {
            url = MsBase + "token";
            form["client_id"] = cfg.MsClientId!;
            form["scope"] = MsScope; // Microsoft wants scope on refresh; Google doesn't. No client_secret: public client.
        }
        else
        {
            url = GoogleToken;
            form["client_id"] = cfg.Google!.Id;
            form["client_secret"] = cfg.Google.Secret;
        }
        try { return await PostTokens(url, form, ct); }
        catch (OAuthException e) when (e.Error == "invalid_grant") { throw new ReauthRequiredException(); }
    }

    async Task<OAuthTokens> PostTokens(string url, Dictionary<string, string> form, CancellationToken ct) =>
        ParseTokens(await PostForm(url, form, ct));

    static OAuthTokens ParseTokens(JsonElement root) =>
        new(root.GetProperty("access_token").GetString()!,
            root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null,
            root.TryGetProperty("expires_in", out var ex) ? ex.GetInt32() : 3600);

    async Task<JsonElement> PostForm(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var resp = await http.PostAsync(url, new FormUrlEncodedContent(form), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        JsonElement root;
        try { using var doc = JsonDocument.Parse(body); root = doc.RootElement.Clone(); }
        catch (JsonException) { throw new OAuthException($"http_{(int)resp.StatusCode}"); }
        if (resp.IsSuccessStatusCode) return root;
        string? S(string n) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        throw new OAuthException(S("error") ?? $"http_{(int)resp.StatusCode}", S("error_description"));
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
