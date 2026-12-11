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
