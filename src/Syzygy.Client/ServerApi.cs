using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Syzygy.Core;

namespace Syzygy.Client;

public sealed class ReauthRequiredException() : Exception("The server needs this account to be signed in again (open the server web UI).");

/// <summary>Talks to the Syzygy server's device API.</summary>
public sealed class ServerApi(HttpClient http, string baseUrl, string deviceToken)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    HttpRequestMessage Req(HttpMethod m, string path, object? body = null)
    {
        var r = new HttpRequestMessage(m, baseUrl.TrimEnd('/') + path);
        if (deviceToken.Length > 0) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
        if (body is not null) r.Content = JsonContent.Create(body, options: Json);
        return r;
    }

    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    // The shared HttpClient has no timeout of its own (downloads), so every server call carries one. Bodies are buffered inside it.
    static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage req, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        return await http.SendAsync(req, cts.Token);
    }

    /// <summary>Exchanges a pairing code for a device token. Static: used before we have a token.</summary>
    public static async Task<string> PairAsync(HttpClient http, string serverUrl, string code, CancellationToken ct)
    {
        var api = new ServerApi(http, serverUrl, "");
        using var resp = await SendAsync(http, api.Req(HttpMethod.Post, "/api/pair", new PairRequest(code.Trim(), Environment.MachineName)), ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Pairing failed ({(int)resp.StatusCode}). Check the code and that it has not expired.");
        var pr = await resp.Content.ReadFromJsonAsync<PairResponse>(Json, ct);
        return pr?.DeviceToken is { Length: > 0 } t ? t : throw new InvalidOperationException("Server returned no device token.");
    }

    public async Task<AccountInfo[]> GetAccountsAsync(CancellationToken ct)
    {
        using var resp = await SendAsync(http, Req(HttpMethod.Get, "/api/accounts"), ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<AccountInfo[]>(Json, ct) ?? [];
    }

    public async Task<TokenResponse> GetTokenAsync(string accountId, CancellationToken ct)
    {
        using var resp = await SendAsync(http, Req(HttpMethod.Post, $"/api/accounts/{Uri.EscapeDataString(accountId)}/token"), ct);
        if (resp.StatusCode == HttpStatusCode.Conflict) throw new ReauthRequiredException();
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<TokenResponse>(Json, ct) ?? throw new InvalidOperationException("Empty token response.");
    }
}

/// <summary>Per-account access token provider backed by the server; caches until 2 minutes before expiry.</summary>
public sealed class ServerTokenSource(ServerApi server, string accountId) : IAccessTokenSource
{
    readonly SemaphoreSlim _lock = new(1, 1);
    string? _token;
    DateTimeOffset _expires;

    public async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _token is not null && DateTimeOffset.UtcNow < _expires - TimeSpan.FromMinutes(2)) return _token;
            var t = await server.GetTokenAsync(accountId, ct);
            _token = t.AccessToken;
            _expires = t.ExpiresUtc;
            return _token;
        }
        finally { _lock.Release(); }
    }
}
