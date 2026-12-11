using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Syzygy.Core;
using Syzygy.Server;

var builder = WebApplication.CreateBuilder(args);

Config cfg;
try { cfg = Config.Load(builder.Configuration); }
catch (InvalidOperationException e)
{
    Console.Error.WriteLine("Syzygy cannot start. " + e.Message);
    return 1;
}

if (builder.Configuration["ASPNETCORE_URLS"] is null) builder.WebHost.UseUrls("http://0.0.0.0:8080");

var db = new Db(cfg.DataDir);
builder.Services.AddSingleton(cfg).AddSingleton(db);
builder.Services.AddDataProtection()
    .SetApplicationName("Syzygy")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(cfg.DataDir, "keys")));
builder.Services.AddSingleton<Accounts>().AddSingleton<Devices>().AddSingleton<MirrorJobs>();
builder.Services.AddSingleton(sp => new OAuthClient(cfg, new HttpClient()));
builder.Services.AddSingleton<TokenService>().AddSingleton<Mirror>().AddHostedService<MirrorWorker>();
builder.Services.AddSingleton(new FailureLimiter(5, TimeSpan.FromMinutes(10))); // keys are prefixed per use (login:/pair:) so they do not block each other
builder.Services.AddAntiforgery();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.LoginPath = "/login";
    o.Cookie.Name = "syzygy_admin";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Lax; // Lax so the provider's redirect back to the callback carries the cookie
    o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    o.ExpireTimeSpan = TimeSpan.FromDays(7);
});
builder.Services.AddAuthorization();
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    // Trusting any proxy is fine here: the port is only reachable via tailscale serve / the tailnet.
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();
app.UseForwardedHeaders();
app.UseAuthentication();
app.UseAuthorization();

var accounts = app.Services.GetRequiredService<Accounts>();
var devices = app.Services.GetRequiredService<Devices>();
var jobs = app.Services.GetRequiredService<MirrorJobs>();
var oauth = app.Services.GetRequiredService<OAuthClient>();
var tokens = app.Services.GetRequiredService<TokenService>();
var limiter = app.Services.GetRequiredService<FailureLimiter>();
var oauthState = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("Syzygy.OAuthState");
var adminHash = SHA256.HashData(Encoding.UTF8.GetBytes(cfg.AdminPassword));

static string Ip(HttpContext c) => c.Connection.RemoteIpAddress?.ToString() ?? "?";
static IResult Html(string body, int status = 200) => Results.Content(body, "text/html; charset=utf-8", Encoding.UTF8, status);
static string Csrf(HttpContext c)
{
    var t = c.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(c);
    return $"""<input type="hidden" name="{Ui.H(t.FormFieldName)}" value="{Ui.H(t.RequestToken)}">""";
}
static bool TryKind(string slug, out ProviderKind k)
{
    k = slug == "google" ? ProviderKind.GoogleDrive : ProviderKind.OneDrive;
    return slug is "onedrive" or "google";
}

// ---------- Device API (bearer token) ----------

app.MapGet("/healthz", () => Results.Text("ok"));

app.MapPost("/api/pair", (PairRequest? req, HttpContext ctx) =>
{
    var ip = "pair:" + Ip(ctx);
    if (limiter.Blocked(ip)) return Results.Json(new ErrorResponse("too_many_attempts"), statusCode: 429);
    if (req is null || string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.DeviceName))
        return Results.BadRequest(new ErrorResponse("bad_request"));
    var name = req.DeviceName.Trim();
    var token = devices.Pair(req.Code, name.Length > 100 ? name[..100] : name);
    if (token is null) { limiter.Fail(ip); return Results.Json(new ErrorResponse("invalid_code"), statusCode: 400); }
    return Results.Ok(new PairResponse(token));
});

var dev = app.MapGroup("/api").AddEndpointFilter(async (c, next) =>
{
    var h = c.HttpContext.Request.Headers.Authorization.ToString();
    if (h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && devices.Authenticate(h[7..].Trim()) is not null)
        return await next(c);
    c.HttpContext.Response.Headers.WWWAuthenticate = "Bearer";
    return Results.Json(new ErrorResponse("unauthorized"), statusCode: 401);
});

dev.MapGet("/accounts", () => accounts.List().Select(a => new AccountInfo(a.Id, a.Kind, a.DisplayName, a.Email)));

dev.MapPost("/accounts/{id}/token", async (string id, ILogger<Program> log, CancellationToken ct) =>
{
    try
    {
        return await tokens.GetAsync(id, ct) is { } t ? Results.Ok(t) : Results.NotFound(new ErrorResponse("not_found"));
    }
    catch (ReauthRequiredException) { return Results.Conflict(new ErrorResponse("reauth_required")); }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        log.LogWarning("Token refresh failed for account {Id}: {Message}", id, e.Message);
        return Results.Json(new ErrorResponse("upstream_error"), statusCode: 502);
    }
});

// ---------- Admin UI ----------

var ui = app.MapGroup("").AddEndpointFilter(async (c, next) =>
{
    var ctx = c.HttpContext;
    if (HttpMethods.IsPost(ctx.Request.Method))
    {
        try { await ctx.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(ctx); }
        catch (AntiforgeryValidationException) { return Html(Ui.Error("Invalid or missing form token. Reload the page and try again."), 400); }
    }
    return await next(c);
});
var admin = ui.MapGroup("").RequireAuthorization();

ui.MapGet("/login", (HttpContext c) => Html(Ui.Login(Csrf(c), null)));

ui.MapPost("/login", async (HttpContext c) =>
{
    var ip = "login:" + Ip(c);
    if (limiter.Blocked(ip)) return Html(Ui.Login(Csrf(c), "Too many failed attempts. Try again in a few minutes."), 429);
    var pw = (string?)c.Request.Form["password"] ?? "";
    // Compare hashes so the comparison is constant-time regardless of length.
    if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(pw)), adminHash))
    {
        limiter.Fail(ip);
        return Html(Ui.Login(Csrf(c), "Wrong password."), 401);
    }
    limiter.Reset(ip);
    await c.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], CookieAuthenticationDefaults.AuthenticationScheme)));
    return Results.Redirect("/");
});

ui.MapPost("/logout", async (HttpContext c) => { await c.SignOutAsync(); return Results.Redirect("/login"); });

IResult Home(HttpContext c, string? newCode = null, string? msg = null) =>
    Html(Ui.Home(Csrf(c), cfg, oauth, accounts.List(), devices.List(), jobs.List(), newCode, msg));

admin.MapGet("/", (HttpContext c) => Home(c));

admin.MapPost("/accounts/remove", (HttpContext c) =>
{
    var id = (string?)c.Request.Form["id"] ?? "";
    accounts.Remove(id);
    tokens.Forget(id);
    return Results.Redirect("/");
});

admin.MapPost("/devices/code", (HttpContext c) => Home(c, newCode: devices.CreateCode()));

admin.MapPost("/devices/revoke", (HttpContext c) =>
{
    devices.Revoke((string?)c.Request.Form["id"] ?? "");
    return Results.Redirect("/");
});

admin.MapPost("/mirror/save", (HttpContext c) =>
{
    var f = c.Request.Form;
    var id = (string?)f["accountId"] ?? "";
    var path = ((string?)f["targetPath"] ?? "").Trim();
    var enabled = f["enabled"] == "1";
    if (accounts.Get(id) is null) return Results.NotFound();
    if (!int.TryParse(f["intervalMinutes"], out var minutes) || minutes < 1)
        return Home(c, msg: "Interval must be a whole number of minutes, 1 or more.");
    if (path.Length == 0 || !Path.IsPathRooted(path))
        return Home(c, msg: "Target path must be an absolute path on the server.");
    jobs.Save(id, path, minutes, enabled);
    return Home(c, msg: "Mirror job saved.");
});

admin.MapPost("/mirror/run", (HttpContext c) =>
{
    jobs.RunNow((string?)c.Request.Form["accountId"] ?? "");
    return Home(c, msg: "Run requested.");
});

// ---------- OAuth ----------

const string StateCookie = "syzygy_oauth";

admin.MapPost("/auth/{provider}/start", (string provider, HttpContext c) =>
{
    if (!TryKind(provider, out var kind)) return Results.NotFound();
    if (!oauth.IsConfigured(kind)) return Html(Ui.Error("This provider is not configured on the server."), 400);
    var (verifier, challenge, state) = OAuthClient.NewPkce();
    c.Response.Cookies.Append(StateCookie, oauthState.Protect($"{state}|{verifier}|{kind}"), new CookieOptions
    {
        HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = c.Request.IsHttps, MaxAge = TimeSpan.FromMinutes(10),
    });
    return Results.Redirect(oauth.AuthUrl(kind, state, challenge));
});

admin.MapGet("/auth/{provider}/callback", async (string provider, HttpContext c, ILogger<Program> log) =>
{
    if (!TryKind(provider, out var kind)) return Results.NotFound();
    string[]? st = null;
    try { st = oauthState.Unprotect(c.Request.Cookies[StateCookie] ?? "").Split('|'); } catch (CryptographicException) { }
    c.Response.Cookies.Delete(StateCookie);
    var q = c.Request.Query;
    if (st is not { Length: 3 } || st[2] != kind.ToString() ||
        !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(st[0]), Encoding.UTF8.GetBytes((string?)q["state"] ?? "")))
        return Html(Ui.Error("Sign-in session expired or did not match. Please start again."), 400);
    if (q.ContainsKey("error")) return Html(Ui.Error("The provider reported an error: " + q["error"]), 400);
    var code = (string?)q["code"];
    if (string.IsNullOrEmpty(code)) return Html(Ui.Error("No authorization code received."), 400);
    try
    {
        var t = await oauth.ExchangeAsync(kind, code, st[1], c.RequestAborted);
        if (t.RefreshToken is null) return Html(Ui.Error("The provider did not return a refresh token. Remove Syzygy's access in your account settings and try again."), 400);
        var p = await oauth.ProfileAsync(kind, t.AccessToken, c.RequestAborted);
        tokens.Forget(accounts.Upsert(kind, p.Email, p.DisplayName, t.RefreshToken));
        return Results.Redirect("/");
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        log.LogWarning("OAuth callback failed for {Kind}: {Message}", kind, e.Message);
        return Html(Ui.Error("Could not complete sign-in. Check the server log and try again."), 502);
    }
});

app.Run();
return 0;

public partial class Program;
