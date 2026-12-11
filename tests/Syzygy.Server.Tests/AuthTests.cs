using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Syzygy.Core;
using Syzygy.Server;

namespace Syzygy.Server.Tests;

public class AuthTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "syzygy-auth-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    sealed class Fake(Func<HttpRequestMessage, string?, (HttpStatusCode, string)> reply) : HttpMessageHandler
    {
        public List<(string Url, string Body)> Requests = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var body = r.Content is null ? null : await r.Content.ReadAsStringAsync(ct);
            Requests.Add((r.RequestUri!.ToString(), body ?? ""));
            var (s, b) = reply(r, body);
            return new(s) { Content = new StringContent(b) };
        }
    }

    static IConfiguration Env(params (string, string)[] kv) =>
        new ConfigurationBuilder().AddInMemoryCollection(kv.ToDictionary(x => x.Item1, x => (string?)x.Item2)).Build();

    [Fact]
    public void Config_OnlyAdminPasswordRequired()
    {
        var c = Config.Load(Env(("SYZYGY_ADMIN_PASSWORD", "pw")));
        Assert.Null(c.MsClientId);
        Assert.Null(c.Google);
        Assert.Equal("/data", c.DataDir);
        Assert.Throws<InvalidOperationException>(() => Config.Load(Env(("MS_CLIENT_ID", "x"))));
    }

    [Fact]
    public void Config_GoogleNeedsIdAndSecret()
    {
        Assert.Null(Config.Load(Env(("SYZYGY_ADMIN_PASSWORD", "pw"), ("GOOGLE_CLIENT_ID", "i"))).Google);
        Assert.NotNull(Config.Load(Env(("SYZYGY_ADMIN_PASSWORD", "pw"), ("GOOGLE_CLIENT_ID", "i"), ("GOOGLE_CLIENT_SECRET", "s"))).Google);
    }

    // ---- Microsoft device-code state machine ----

    (DeviceFlows, DeviceFlow, Accounts, List<TimeSpan>) Flow(IEnumerable<(HttpStatusCode, string)> pollReplies)
    {
        var polls = new Queue<(HttpStatusCode, string)>(pollReplies);
        var http = new Fake((r, _) => r.RequestUri!.AbsolutePath.EndsWith("/token") ? polls.Dequeue()
            : (HttpStatusCode.OK, """{"mail":"a@b.c","displayName":"A"}"""));
        var accounts = new Accounts(new Db(_dir), DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_dir, "keys"))));
        var oauth = new OAuthClient(new Config("pw", "ms-id", null, _dir), new HttpClient(http));
        var delays = new List<TimeSpan>();
        var flows = new DeviceFlows(oauth, accounts, new TokenService(accounts, oauth), null, (d, _) => { delays.Add(d); return Task.CompletedTask; });
        return (flows, new DeviceFlow(new("dev", "ABC123", "https://microsoft.com/devicelogin", 900, 5)), accounts, delays);
    }

    static (HttpStatusCode, string) Err(string e, string? d = null) =>
        (HttpStatusCode.BadRequest, $$"""{"error":"{{e}}","error_description":"{{d}}"}""");

    [Fact]
    public async Task DeviceFlow_Pending_SlowDown_Success_AddsAccount()
    {
        var (flows, flow, accounts, delays) = Flow([Err("authorization_pending"), Err("slow_down"),
            (HttpStatusCode.OK, """{"access_token":"at","refresh_token":"rt","expires_in":3600}""")]);
        await flows.RunAsync(flow);
        Assert.Equal("done", flow.Status);
        Assert.Equal([5.0, 5.0, 10.0], delays.Select(d => d.TotalSeconds));
        var a = Assert.Single(accounts.List());
        Assert.Equal("a@b.c", a.Email);
        Assert.Equal("rt", accounts.GetRefreshToken(a.Id));
    }

    [Theory]
    [InlineData("expired_token", "expired")]
    [InlineData("access_denied", "declined")]
    [InlineData("authorization_declined", "declined")]
    public async Task DeviceFlow_TerminalErrors_Fail(string error, string word)
    {
        var (flows, flow, accounts, _) = Flow([Err("authorization_pending"), Err(error)]);
        await flows.RunAsync(flow);
        Assert.Equal("failed", flow.Status);
        Assert.Contains(word, flow.Error);
        Assert.Empty(accounts.List());
    }

    [Fact]
    public async Task DeviceFlow_ConsentError_ExplainsAdminApproval()
    {
        var (flows, flow, _, _) = Flow([Err("invalid_grant", "AADSTS65001: The user or administrator has not consented")]);
        await flows.RunAsync(flow);
        Assert.Contains("admin to approve", flow.Error);
        Assert.Contains("AADSTS65001", flow.Error);
    }

    [Fact]
    public async Task MicrosoftRefresh_HasNoClientSecret_GoogleDoes()
    {
        var http = new Fake((_, _) => (HttpStatusCode.OK, """{"access_token":"a","expires_in":10}"""));
        var oauth = new OAuthClient(new Config("pw", "ms-id", new Creds("g-id", "g-secret"), _dir), new HttpClient(http));
        await oauth.RefreshAsync(ProviderKind.OneDrive, "rt");
        await oauth.RefreshAsync(ProviderKind.GoogleDrive, "rt");
        var ms = http.Requests[0].Body;
        Assert.Contains("client_id=ms-id", ms);
        Assert.Contains("scope=", ms);
        Assert.DoesNotContain("client_secret", ms);
        Assert.Contains("client_secret=g-secret", http.Requests[1].Body);
    }

    // ---- Google pasted input ----

    const string Url = "http://127.0.0.1:53682/?state=S1&code=4%2F0AbC&scope=email";

    [Theory]
    [InlineData(Url)]
    [InlineData("  \n" + Url + "  \r\n")]
    [InlineData("http://127.0.0.1:53682/?state=S1&\ncode=4%2F0AbC")]
    [InlineData("4/0AbC")]
    public void Google_AcceptsUrlOrRawCode(string input) =>
        Assert.Equal("4/0AbC", OAuthClient.ResolvePasted(input, "S1", out var err)); // err checked below

    [Fact]
    public void Google_AccessDenied_GivesMessage()
    {
        Assert.Null(OAuthClient.ResolvePasted("http://127.0.0.1:53682/?error=access_denied&state=S1", "S1", out var err));
        Assert.Contains("cancelled", err);
    }

    [Fact]
    public void Google_OrgPolicyError_MentionsAdmin()
    {
        Assert.Null(OAuthClient.ResolvePasted("http://127.0.0.1:53682/?error=admin_policy_enforced&state=S1", "S1", out var err));
        Assert.Contains("admin", err);
    }

    [Fact]
    public void Google_WrongState_Rejected()
    {
        Assert.Null(OAuthClient.ResolvePasted(Url, "OTHER", out var err));
        Assert.NotNull(err);
    }

    [Fact]
    public void Google_EmptyOrCodeless_Rejected()
    {
        Assert.Null(OAuthClient.ResolvePasted("   ", "S1", out var e1));
        Assert.Null(OAuthClient.ResolvePasted("http://127.0.0.1:53682/?state=S1", "S1", out var e2));
        Assert.NotNull(e1);
        Assert.NotNull(e2);
    }
}
