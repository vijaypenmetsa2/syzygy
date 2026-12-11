using System.Collections.Concurrent;
using System.Security.Cryptography;
using Syzygy.Core;

namespace Syzygy.Server;

public sealed class DeviceFlow(DeviceCode code)
{
    public string Id { get; } = Devices.Base64Url(RandomNumberGenerator.GetBytes(16));
    public DeviceCode Code { get; } = code;
    public DateTime ExpiresUtc { get; } = DateTime.UtcNow.AddSeconds(code.ExpiresIn);
    public volatile string Status = "pending"; // pending | done | failed
    public volatile string? Error;
}

/// <summary>Pending Microsoft device-code sign-ins, in memory, polled in the background until done or expired.</summary>
public sealed class DeviceFlows(OAuthClient oauth, Accounts accounts, TokenService tokens, ILogger<DeviceFlows>? log = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    readonly ConcurrentDictionary<string, DeviceFlow> _flows = new();
    readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public DeviceFlow? Get(string id) => _flows.TryGetValue(id, out var f) ? f : null;

    public async Task<DeviceFlow> StartAsync(CancellationToken ct)
    {
        foreach (var (id, old) in _flows)
            if (old.ExpiresUtc < DateTime.UtcNow.AddMinutes(-10)) _flows.TryRemove(id, out _);
        var flow = new DeviceFlow(await oauth.StartDeviceCodeAsync(ct));
        _flows[flow.Id] = flow;
        _ = Task.Run(() => RunAsync(flow));
        return flow;
    }

    /// <summary>The polling state machine. Public so tests can drive it with a fake delay.</summary>
    public async Task RunAsync(DeviceFlow flow, CancellationToken ct = default)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(flow.Code.Interval, 1));
        try
        {
            while (true)
            {
                if (DateTime.UtcNow >= flow.ExpiresUtc) { Fail(flow, OAuthClient.Explain("expired_token", null)); return; }
                await _delay(interval, ct);
                OAuthTokens t;
                try { t = await oauth.PollDeviceCodeAsync(flow.Code.Code, ct); }
                catch (OAuthException e) when (e.Error == "authorization_pending") { continue; }
                catch (OAuthException e) when (e.Error == "slow_down") { interval += TimeSpan.FromSeconds(5); continue; }
                catch (OAuthException e) { Fail(flow, OAuthClient.Explain(e.Error, e.Description)); return; }

                if (t.RefreshToken is null) { Fail(flow, "Microsoft did not return a refresh token. Try again."); return; }
                var p = await oauth.ProfileAsync(ProviderKind.OneDrive, t.AccessToken, ct);
                tokens.Forget(accounts.Upsert(ProviderKind.OneDrive, p.Email, p.DisplayName, t.RefreshToken));
                flow.Status = "done";
                return;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log?.LogWarning("Device sign-in failed: {Message}", e.Message);
            Fail(flow, "Could not complete sign-in. Check the server log and try again.");
        }
    }

    static void Fail(DeviceFlow f, string message) { f.Error = message; f.Status = "failed"; }
}
