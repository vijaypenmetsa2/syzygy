using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Vanara.PInvoke;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Provider;
using static Vanara.PInvoke.CldApi;

namespace Syzygy.Client;

/// <summary>
/// Sync root registration, the CfConnectSyncRoot callbacks (FETCH_DATA, CANCEL_FETCH_DATA, NOTIFY_DELETE, NOTIFY_RENAME)
/// and the hydration data pump. Static because the platform calls back into unmanaged-visible delegates that must stay rooted.
/// </summary>
public static class CloudFilesHost
{
    static SyncEngine? _engine;
    static CF_CONNECTION_KEY _key;
    static bool _connected;

    // Rooted for the process lifetime so the GC never collects the thunks handed to the platform.
    static readonly CF_CALLBACK FetchDataCb = OnFetchData;
    static readonly CF_CALLBACK CancelFetchCb = OnCancelFetch;
    static readonly CF_CALLBACK DeleteCb = OnDelete;
    static readonly CF_CALLBACK RenameCb = OnRename;
    static readonly CF_CALLBACK_REGISTRATION[] Table =
    [
        new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = FetchDataCb },
        new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA, Callback = CancelFetchCb },
        new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DELETE, Callback = DeleteCb },
        new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_RENAME, Callback = RenameCb },
        new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE }, // terminator
    ];

    public static string SyncRootId => $"Syzygy!{WindowsIdentity.GetCurrent().User!.Value}!Default";

    // ---- registration / connection ----

    public static void RegisterAndConnect(string path, SyncEngine engine)
    {
        _engine = engine;
        if (_connected) return;
        Directory.CreateDirectory(path);
        Register(path);
        CfConnectSyncRoot(path, Table, IntPtr.Zero,
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH, out _key).ThrowIfFailed();
        _connected = true;
        Log.Info($"Connected sync root {path}");
    }

    static void Register(string path)
    {
        var folder = StorageFolder.GetFolderFromPathAsync(path).AsTask().GetAwaiter().GetResult();
        var info = new StorageProviderSyncRootInfo
        {
            Id = SyncRootId,
            Path = folder,
            DisplayNameResource = "Syzygy",
            IconResource = $"{Environment.ProcessPath},0",
            HydrationPolicy = StorageProviderHydrationPolicy.Full,
            HydrationPolicyModifier = StorageProviderHydrationPolicyModifier.None,
            PopulationPolicy = StorageProviderPopulationPolicy.AlwaysFull,
            InSyncPolicy = StorageProviderInSyncPolicy.Default,
            HardlinkPolicy = StorageProviderHardlinkPolicy.None,
            Version = "1.0.0",
            ShowSiblingsAsGroup = false,
            Context = CryptographicBuffer.ConvertStringToBinary(SyncRootId, BinaryStringEncoding.Utf8),
        };
        StorageProviderSyncRootManager.Register(info); // idempotent: updates an existing registration with the same id
    }

    public static void Disconnect()
    {
        if (!_connected) return;
        CfDisconnectSyncRoot(_key);
        _connected = false;
    }

    /// <summary>Disconnects (if connected in this process) and removes the sync root registration. Leaves files on disk.</summary>
    public static void Unregister()
    {
        Disconnect();
        StorageProviderSyncRootManager.Unregister(SyncRootId);
        Log.Info("Sync root unregistered");
    }

    // ---- provider-initiated operation suppression ----
    // Renames/deletes we do ourselves (applying cloud changes) must not be treated as user actions by the write path.

    static readonly ConcurrentDictionary<string, int> OwnPaths = new();

    static string Norm(string p)
    {
        p = p.Replace('/', '\\');
        if (p.Length > 1 && p[1] == ':') p = p[2..];
        return p.TrimEnd('\\').ToUpperInvariant();
    }

    public static IDisposable OwnOperation(params string[] fullPaths) => new Own(fullPaths.Select(Norm).ToArray());

    sealed class Own : IDisposable
    {
        readonly string[] _paths;
        public Own(string[] paths) { _paths = paths; foreach (var p in paths) OwnPaths.AddOrUpdate(p, 1, (_, n) => n + 1); }
        public void Dispose()
        {
            foreach (var p in _paths)
                if (OwnPaths.AddOrUpdate(p, 0, (_, n) => n - 1) <= 0) OwnPaths.TryRemove(p, out _);
        }
    }

    static bool IsOwn(string normalizedPath) => OwnPaths.ContainsKey(Norm(normalizedPath));

    // ---- callbacks (must never throw) ----

    static void Ack(in CF_CALLBACK_INFO info, CF_OPERATION_TYPE type, CF_OPERATION_PARAMETERS prm)
    {
        var op = new CF_OPERATION_INFO
        {
            StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
            Type = type,
            ConnectionKey = info.ConnectionKey,
            TransferKey = info.TransferKey,
            RequestKey = info.RequestKey,
        };
        var hr = CfExecute(op, ref prm);
        if (hr.Failed) Log.Warn($"CfExecute({type}) failed: 0x{(int)hr:X8}");
    }

    static byte[] Identity(in CF_CALLBACK_INFO info)
    {
        var id = new byte[info.FileIdentityLength];
        if (id.Length > 0) Marshal.Copy(info.FileIdentity, id, 0, id.Length);
        return id;
    }

    static void OnDelete(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS p)
    {
        try
        {
            var own = IsOwn(info.NormalizedPath);
            if (!own) _engine?.OnPlaceholderDeleted(Identity(info), info.NormalizedPath); // only queues; the cloud call happens later
            Log.Info($"NOTIFY_DELETE {(own ? "(provider) " : "")}{info.NormalizedPath}");
            Ack(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_DELETE,
                CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.ACKDELETE { CompletionStatus = 0 }));
        }
        catch (Exception ex) { Log.Error("OnDelete", ex); }
    }

    static void OnRename(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS p)
    {
        try
        {
            var target = p.Rename.TargetPath;
            var own = IsOwn(info.NormalizedPath) || IsOwn(target);
            if (!own) _engine?.OnPlaceholderRenamed(Identity(info), info.NormalizedPath, target);
            Log.Info($"NOTIFY_RENAME {(own ? "(provider) " : "")}{info.NormalizedPath} -> {target}");
            Ack(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_RENAME,
                CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.ACKRENAME { CompletionStatus = 0 }));
        }
        catch (Exception ex) { Log.Error("OnRename", ex); }
    }

    // ---- hydration ----

    sealed class ActiveFetch(long fileId, long offset, long length, CancellationTokenSource cts)
    {
        public readonly long FileId = fileId, Offset = offset, Length = length;
        public readonly CancellationTokenSource Cts = cts;
    }

    static readonly ConcurrentDictionary<ActiveFetch, byte> Active = new();
    static readonly SemaphoreSlim FetchGate = new(8);

    // Everything the worker needs, copied out of the callback structs (they are invalid once the callback returns).
    sealed record FetchRequest(CF_CONNECTION_KEY Conn, CF_TRANSFER_KEY Transfer, CF_REQUEST_KEY Request,
        byte[] Identity, long FileId, long FileSize, long Offset, long Length, string Path);

    static void OnFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS p)
    {
        try
        {
            var fd = p.FetchData;
            var identity = new byte[info.FileIdentityLength];
            if (identity.Length > 0) Marshal.Copy(info.FileIdentity, identity, 0, identity.Length);
            var req = new FetchRequest(info.ConnectionKey, info.TransferKey, info.RequestKey, identity,
                info.FileId, info.FileSize, fd.RequiredFileOffset, fd.RequiredLength, info.NormalizedPath);
            var cts = new CancellationTokenSource();
            var af = new ActiveFetch(info.FileId, fd.RequiredFileOffset, fd.RequiredLength, cts);
            Active[af] = 0;
            // Return from the callback immediately; data is pushed from the worker with CfExecute.
            _ = Task.Run(() => RunFetch(req, af));
        }
        catch (Exception ex) { Log.Error("OnFetchData", ex); }
    }

    static void OnCancelFetch(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS p)
    {
        try
        {
            var c = p.Cancel.FetchData;
            foreach (var af in Active.Keys)
                if (af.FileId == info.FileId && af.Offset < c.FileOffset + c.Length && c.FileOffset < af.Offset + af.Length)
                    af.Cts.Cancel();
        }
        catch (Exception ex) { Log.Error("OnCancelFetch", ex); }
    }

    static async Task RunFetch(FetchRequest req, ActiveFetch af)
    {
        var chunks = Pure.Chunks(req.Offset, req.Length, req.FileSize).ToList();
        var next = chunks.Count > 0 ? chunks[0].Offset : 0;
        var end = chunks.Count > 0 ? chunks[^1].Offset + chunks[^1].Length : 0;
        GCHandle pin = default;
        var gated = false;
        AccountSync? account = null;
        try
        {
            if (chunks.Count == 0) return;
            var ct = af.Cts.Token;
            await FetchGate.WaitAsync(ct); // bounds the 4 MiB buffers when many files hydrate at once
            gated = true;
            var buffer = new byte[Pure.MaxChunk];
            pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            var (accountId, cloudId) = Cf.ParseIdentity(req.Identity) ?? throw new InvalidOperationException("Unknown file identity");
            account = _engine?.FindAccount(accountId) ?? throw new InvalidOperationException($"Account {accountId} not active");
            var item = account.GetItem(cloudId) ?? throw new InvalidOperationException("Item not in state db");

            Stream src;
            if (item.IsNative)
            {
                var bytes = Pure.ShortcutContent(item.WebUrl ?? "");
                if (bytes.Length != req.FileSize) throw new InvalidOperationException("Shortcut size changed; will be refreshed by sync");
                src = new MemoryStream(bytes, (int)next, (int)(end - next), writable: false);
            }
            else
            {
                src = await account.Drive.DownloadAsync(cloudId, next, end - next, ct);
            }
            await using (src)
            {
                foreach (var (off, len) in chunks)
                {
                    await src.ReadExactlyAsync(buffer.AsMemory(0, (int)len), ct);
                    Transfer(req, off, len, pin.AddrOfPinnedObject(), 0);
                    next = off + len;
                    CfReportProviderProgress(req.Conn, req.Transfer, req.FileSize, next);
                }
            }
        }
        catch (OperationCanceledException) when (af.Cts.IsCancellationRequested)
        {
            Log.Info($"Fetch cancelled: {req.Path}");
        }
        catch (Exception ex)
        {
            if (Feedback.IsNotFound(ex) && account is not null)
            {
                // Deleted in the cloud: the next poll removes the placeholder, so don't call it a download failure.
                Log.Warn($"Hydration skipped, deleted in cloud: {req.Path}");
                account.NoteDeletedInCloud();
            }
            else
            {
                Log.Error($"Hydration failed for {req.Path}", ex);
                Log.ActivityLimited($"Download failed: {Path.GetFileName(req.Path)}", "download-failed");
            }
            try { Transfer(req, next, end - next, IntPtr.Zero, unchecked((int)0xC0000001) /* STATUS_UNSUCCESSFUL */); }
            catch (Exception ex2) { Log.Error("Failed to report hydration error", ex2); }
        }
        finally
        {
            if (pin.IsAllocated) pin.Free();
            if (gated) FetchGate.Release();
            Active.TryRemove(af, out _);
            af.Cts.Dispose();
        }
    }

    static void Transfer(FetchRequest req, long offset, long length, IntPtr buffer, NTStatus status)
    {
        var op = new CF_OPERATION_INFO
        {
            StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
            ConnectionKey = req.Conn,
            TransferKey = req.Transfer,
            RequestKey = req.Request,
        };
        var prm = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERDATA
        {
            Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
            CompletionStatus = status,
            Buffer = buffer,
            Offset = offset,
            Length = length,
        });
        CfExecute(op, ref prm).ThrowIfFailed();
    }
}
