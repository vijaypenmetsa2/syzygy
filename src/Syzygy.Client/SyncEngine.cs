using System.Collections.Concurrent;
using Syzygy.Core;

namespace Syzygy.Client;

/// <summary>Owns the sync root connection and one <see cref="AccountSync"/> per server account.</summary>
public sealed class SyncEngine
{
    public Settings Settings { get; }
    public StateDb Db { get; } = new();
    public volatile bool Paused;
    public string Status { get; private set; } = "Starting";

    readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan }; // downloads are cancelled via tokens instead
    readonly ConcurrentDictionary<string, AccountSync> _accounts = new();
    CancellationTokenSource _cts = new();
    Task _main = Task.CompletedTask;

    public SyncEngine(Settings settings) => Settings = settings;

    public AccountSync? FindAccount(string accountId) => _accounts.GetValueOrDefault(accountId);

    /// <summary>At most this many write-path operations (uploads, moves, deletes) run at once across all accounts.</summary>
    public readonly SemaphoreSlim WriteGate = new(4);

    /// <summary>The account whose top-level folder contains <paramref name="rel"/>.</summary>
    public AccountSync? FindAccountByPath(string rel)
    {
        var top = rel.Split('\\', 2)[0];
        return _accounts.Values.FirstOrDefault(a => a.FolderName.Equals(top, StringComparison.OrdinalIgnoreCase));
    }

    public int PendingUploads => _accounts.Values.Sum(a => a.Write.PendingUploads);
    public string UploadSummary => PendingUploads is var n and > 0 ? $"Uploading {n} file{(n == 1 ? "" : "s")}" : "Up to date";

    // ---- Cloud Files callbacks for placeholders the user renamed / deleted (called on the platform's thread: stay quick) ----

    public void OnPlaceholderRenamed(byte[] identity, string srcNormalized, string dstNormalized)
    {
        if (Cf.ParseIdentity(identity) is not var (accountId, cloudId) || FindAccount(accountId) is not { } acct) return;
        var src = WriteRules.RelUnder(Settings.SyncRootPath, srcNormalized);
        if (src is null) return;
        acct.Write.OnRenamed(cloudId, src, WriteRules.RelUnder(Settings.SyncRootPath, dstNormalized));
    }

    public void OnPlaceholderDeleted(byte[] identity, string normalizedPath)
    {
        if (Cf.ParseIdentity(identity) is not var (accountId, cloudId) || FindAccount(accountId) is not { } acct) return;
        if (WriteRules.RelUnder(Settings.SyncRootPath, normalizedPath) is { } rel) acct.Write.OnDeleted(cloudId, rel);
    }

    public IReadOnlyList<(string Name, string Status)> AccountStatuses() =>
        [.. _accounts.Values.OrderBy(a => a.FolderName).Select(a => (a.FolderName, a.Status))];

    public void Start()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _main = Task.Run(() => MainAsync(ct));
    }

    /// <summary>Stops all loops, then starts again (after pairing or a server change).</summary>
    public async Task RestartAsync()
    {
        _cts.Cancel();
        await Task.WhenAny(_main, Task.Delay(10_000));
        _accounts.Clear();
        Start();
    }

    public void Stop()
    {
        _cts.Cancel();
        try { _main.Wait(5000); } catch { }
        CloudFilesHost.Disconnect();
    }

    async Task MainAsync(CancellationToken ct)
    {
        var children = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!Settings.IsPaired) { Status = "Not paired: enter the server URL and a pairing code"; await Task.Delay(1000, ct); continue; }
                    CloudFilesHost.RegisterAndConnect(Settings.SyncRootPath, this);
                    var api = new ServerApi(_http, Settings.ServerUrl, Settings.DeviceToken);
                    foreach (var a in await api.GetAccountsAsync(ct))
                    {
                        if (_accounts.ContainsKey(a.Id)) continue;
                        var drive = CloudDriveFactory.Create(a.Kind, new ServerTokenSource(api, a.Id), _http);
                        var acct = new AccountSync(this, a, drive);
                        _accounts[a.Id] = acct;
                        children.Add(Task.Run(() => acct.RunAsync(ct)));
                        Log.Activity($"Account added: {acct.FolderName}");
                    }
                    Status = Paused ? "Paused" : _accounts.IsEmpty ? "Paired; no accounts on the server yet" : "Running";
                    await Task.Delay(TimeSpan.FromSeconds(60), ct); // pick up accounts added on the server
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Status = $"Error: {ex.Message}";
                    Log.Error("Engine loop failed", ex);
                    await Task.Delay(TimeSpan.FromSeconds(15), ct).ContinueWith(_ => { });
                }
            }
        }
        finally { await Task.WhenAll(children).ContinueWith(_ => { }); }
    }
}
