using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Syzygy.Core;
using Syzygy.Server;

namespace Syzygy.Server.Tests;

public class ServerTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "syzygy-test-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    Db NewDb() => new(_dir);

    [Fact]
    public void PairingCode_IsSingleUse_AndAcceptsLooseFormatting()
    {
        var d = new Devices(NewDb());
        var code = d.CreateCode();
        Assert.Matches("^[A-Z0-9]{4}-[A-Z0-9]{4}$", code);
        Assert.NotNull(d.Pair(code.Replace("-", "").ToLowerInvariant(), "pc"));
        Assert.Null(d.Pair(code, "pc"));
    }

    [Fact]
    public void PairingCode_Expired_IsRejected()
    {
        var db = NewDb();
        db.Exec("INSERT INTO pairing_codes(code, expires_utc) VALUES('AAAA-BBBB', $e)", ("$e", DateTime.UtcNow.AddMinutes(-1).ToString("o")));
        Assert.Null(new Devices(db).Pair("AAAA-BBBB", "pc"));
    }

    [Fact]
    public async Task DeviceApi_RejectsBadToken_AcceptsPairedToken()
    {
        Environment.SetEnvironmentVariable("SYZYGY_ADMIN_PASSWORD", "test-password-123");
        Environment.SetEnvironmentVariable("SYZYGY_DATA", _dir);
        await using var f = new WebApplicationFactory<Program>();
        var http = f.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/accounts")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "nope");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/accounts")).StatusCode);

        var code = f.Services.GetRequiredService<Devices>().CreateCode();
        var resp = await http.PostAsJsonAsync("/api/pair", new PairRequest(code, "pc"));
        var token = (await resp.Content.ReadFromJsonAsync<PairResponse>())!.DeviceToken;
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/accounts")).StatusCode);
    }

    sealed class FakeIdp(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(100, ct);
            return new(status) { Content = new StringContent(body) };
        }
    }

    (TokenService, Accounts, string, FakeIdp) Tokens(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        var accounts = new Accounts(NewDb(), DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_dir, "keys"))));
        var idp = new FakeIdp(body, status);
        var cfg = new Config("test-password-123", "ms-id", null, _dir);
        var id = accounts.Upsert(ProviderKind.OneDrive, "a@b.c", "A", "refresh1");
        return (new TokenService(accounts, new OAuthClient(cfg, new HttpClient(idp))), accounts, id, idp);
    }

    [Fact]
    public async Task ConcurrentTokenRequests_RefreshOnce_AndPersistRotatedToken()
    {
        var (svc, accounts, id, idp) = Tokens("""{"access_token":"at","refresh_token":"refresh2","expires_in":3600}""");
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => svc.GetAsync(id, default)));
        Assert.All(results, r => Assert.Equal("at", r!.AccessToken));
        Assert.Equal(1, idp.Calls);
        Assert.Equal("refresh2", accounts.GetRefreshToken(id));
    }

    [Fact]
    public async Task InvalidGrant_MarksAccountReauthRequired()
    {
        var (svc, accounts, id, _) = Tokens("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest);
        await Assert.ThrowsAsync<ReauthRequiredException>(() => svc.GetAsync(id, default));
        Assert.True(accounts.Get(id)!.ReauthRequired);
    }

    [Theory]
    [InlineData("evil.example", HttpStatusCode.BadRequest)]
    [InlineData("127.0.0.1:8080", HttpStatusCode.OK)]
    [InlineData("[::1]:8080", HttpStatusCode.OK)]
    [InlineData("localhost", HttpStatusCode.OK)]
    [InlineData("box.tail1234.ts.net", HttpStatusCode.OK)]
    [InlineData("allowed.example:80", HttpStatusCode.OK)]
    public async Task HostHeader_IsChecked(string host, HttpStatusCode expected)
    {
        Environment.SetEnvironmentVariable("SYZYGY_ADMIN_PASSWORD", "test-password-123");
        Environment.SetEnvironmentVariable("SYZYGY_DATA", _dir);
        Environment.SetEnvironmentVariable("SYZYGY_ALLOWED_HOSTS", "allowed.example");
        try
        {
            await using var f = new WebApplicationFactory<Program>();
            var req = new HttpRequestMessage(HttpMethod.Get, "/healthz");
            req.Headers.Host = host;
            Assert.Equal(expected, (await f.CreateClient().SendAsync(req)).StatusCode);
        }
        finally { Environment.SetEnvironmentVariable("SYZYGY_ALLOWED_HOSTS", null); }
    }

    [Fact]
    public async Task LoginPage_HasSecurityHeaders_AndNoInlineHandlers()
    {
        Environment.SetEnvironmentVariable("SYZYGY_ADMIN_PASSWORD", "test-password-123");
        Environment.SetEnvironmentVariable("SYZYGY_DATA", _dir);
        await using var f = new WebApplicationFactory<Program>();
        var r = await f.CreateClient().GetAsync("/login");
        Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", r.Headers.GetValues("Referrer-Policy").Single());
        Assert.StartsWith("default-src 'none'", r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.DoesNotContain("onfocus", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PairRejectsOverlongCode_AndLimiterUsesRemoteIp_NotForwardedHeader()
    {
        Environment.SetEnvironmentVariable("SYZYGY_ADMIN_PASSWORD", "test-password-123");
        Environment.SetEnvironmentVariable("SYZYGY_DATA", _dir);
        await using var f = new WebApplicationFactory<Program>();
        var http = f.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/pair", new PairRequest(new string('A', 33), "pc"))).StatusCode);
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 7; i++)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/pair") { Content = JsonContent.Create(new PairRequest("AAAA-BBBB", "pc")) };
            req.Headers.Add("X-Forwarded-For", "10.0.0." + i);
            codes.Add((await http.SendAsync(req)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, codes[5]);
        Assert.Equal(HttpStatusCode.TooManyRequests, codes[6]);
    }
}
