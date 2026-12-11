using System.Collections.Concurrent;
using System.Globalization;
using Syzygy.Core;

namespace Syzygy.Server;

public sealed class MirrorWorker(MirrorJobs jobs, Mirror mirror, MirrorProgress progress, Accounts accounts, TokenService tokens, Config cfg, ILogger<MirrorWorker> log) : BackgroundService
{
    readonly SemaphoreSlim _slots = new(2);
    readonly ConcurrentDictionary<string, byte> _busy = new(); // one job per account at a time
    readonly List<Task> _tasks = [];
    readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan }; // downloads can be long

    sealed class TokenSource(TokenService tokens, string accountId) : IAccessTokenSource
    {
        public async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
        {
            if (forceRefresh) tokens.Forget(accountId);
            return (await tokens.GetAsync(accountId, ct) ?? throw new InvalidOperationException("Account no longer exists")).AccessToken;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try { do Tick(ct); while (await timer.WaitForNextTickAsync(ct)); }
        catch (OperationCanceledException) { }
        Task[] pending;
        lock (_tasks) pending = [.. _tasks];
        await Task.WhenAll(pending);
    }

    static bool IsDue(MirrorJob j) =>
        j.Due || j.Enabled && (j.LastRunUtc is null ||
            DateTime.Parse(j.LastRunUtc, null, DateTimeStyles.RoundtripKind).AddMinutes(Math.Max(1, j.IntervalMinutes)) <= DateTime.UtcNow);

    void Tick(CancellationToken ct)
    {
        foreach (var job in jobs.List().Where(IsDue))
        {
            if (!_busy.TryAdd(job.AccountId, 0)) continue;
            jobs.ClearDue(job.AccountId);
            var t = Task.Run(() => Run(job, ct), CancellationToken.None);
            lock (_tasks) { _tasks.RemoveAll(x => x.IsCompleted); _tasks.Add(t); }
        }
    }

    IMirrorTarget NewLocal(MirrorJob job)
    {
        // Also checked at run time: jobs saved before the mirror root existed must not escape it.
        if (!cfg.IsUnderMirrorRoot(job.TargetPath)) throw new InvalidOperationException($"Target must be under {cfg.MirrorRoot}; edit the job");
        return new LocalTarget(job.TargetPath);
    }

    IMirrorTarget NewFtps(MirrorJob job) =>
        new FtpsTarget(job.Ftps ?? throw new InvalidOperationException("FTPS settings are missing; edit the job"),
            jobs.GetFtpPassword(job.AccountId) ?? throw new InvalidOperationException("FTPS password is not set; edit the job"));

    async Task Run(MirrorJob job, CancellationToken ct)
    {
        string status;
        try
        {
            await _slots.WaitAsync(ct);
            try
            {
                var acc = accounts.Get(job.AccountId) ?? throw new InvalidOperationException("Account no longer exists");
                await using IMirrorTarget target = job.IsFtps ? NewFtps(job) : NewLocal(job);
                var drive = CloudDriveFactory.Create(acc.Kind, new TokenSource(tokens, acc.Id), _http);
                status = await mirror.RunAsync(acc.Id, target, drive, ct, confirmed: job.Due, progress.Start(acc.Id));
            }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { progress.End(job.AccountId); _busy.TryRemove(job.AccountId, out _); return; }
        catch (ReauthRequiredException) { status = "Failed: account needs re-authentication"; }
        catch (Exception e)
        {
            log.LogWarning("Mirror {Account} failed: {Message}", job.AccountId, e.Message);
            var m = e.Message.ReplaceLineEndings(" ");
            status = "Failed: " + (m.Length > 200 ? m[..200] : m);
        }
        jobs.Finish(job.AccountId, status);
        progress.End(job.AccountId);
        _busy.TryRemove(job.AccountId, out _);
    }
}
