using System.Net;
using System.Text.Json;
using Syzygy.Core;

namespace Syzygy.Client;

/// <summary>
/// Per-account write path: watches the account folder, queues uploads/moves/deletes and runs them (up to engine.WriteGate at a time).
/// Ops are idempotent "make the cloud match this path" actions that look at the local state when they run, so duplicate or
/// stale events are harmless. Moves, deletes and re-uploads are persisted in pending_ops; plain uploads are rediscovered by the
/// startup scan instead of being journaled per event.
/// </summary>
public sealed class WriteSync(SyncEngine engine, AccountSync acct)
{
    readonly object _gate = new();
    readonly SortedDictionary<long, Op> _ops = [];
    readonly OpIndex _index = new();
    readonly Dictionary<string, Op> _uploads = new(StringComparer.OrdinalIgnoreCase); // queued (not running) upload per path: coalescing
    readonly SaveTracker _saves = new();
    readonly SemaphoreSlim _wake = new(0);
    FileSystemWatcher? _watcher;
    CancellationToken _ct;

    AccountInfo Info => acct.Info;
    string SyncRoot => engine.Settings.SyncRootPath;
    string Full(string rel) => Path.Combine(SyncRoot, rel);
    string Label => $"{Info.Kind} {Info.Email}";

    public int PendingUploads { get { lock (_gate) return _ops.Values.Count(o => o.Kind == OpKind.Upload); } }
    public bool IsBusy(string cloudId, string rel) { lock (_gate) return _index.Contains(rel, cloudId) || _saves.Tracks(cloudId); }

    // ---------------------------------------------------------------- lifecycle

    public async Task RunAsync(CancellationToken ct)
    {
        _ct = ct;
        try
        {
            // Wait for the first complete sync: until then local files cannot be told apart from not-yet-downloaded cloud items.
            while (!ct.IsCancellationRequested && !(acct.FindByPath(acct.FolderName) is not null && engine.Db.GetCursor(Info.Id) is not null
                       && Directory.Exists(Full(acct.FolderName))))
                await Task.Delay(1000, ct);
            LoadPersisted();
            StartWatcher();
            _ = Task.Run(Reconcile, ct);
            while (!ct.IsCancellationRequested)
            {
                var wait = Dispatch();
                await _wake.WaitAsync(wait, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error($"{Label}: write path stopped", ex); }
        finally { _watcher?.Dispose(); }
    }

    void Wake() { if (_wake.CurrentCount == 0) _wake.Release(); }

    void LoadPersisted()
    {
        foreach (var r in engine.Db.LoadOps(Info.Id))
        {
            if (r.RelPath is null || !Enum.TryParse<OpKind>(r.Kind, out var kind)) { engine.Db.DeleteOp(r.Id); continue; }
            string? newRel = null; var asNew = false;
            if (r.Payload is not null)
                using (var d = JsonDocument.Parse(r.Payload))
                {
                    newRel = d.RootElement.TryGetProperty("newRel", out var n) ? n.GetString() : null;
                    asNew = d.RootElement.TryGetProperty("asNew", out var a) && a.GetBoolean();
                }
            if (!Pure.IsSafeRel(SyncRoot, acct.FolderName, r.RelPath) || newRel is not null && !Pure.IsSafeRel(SyncRoot, acct.FolderName, newRel))
            {
                Log.Warn($"{Label}: dropped pending {r.Kind} op with an unsafe path");
                engine.Db.DeleteOp(r.Id);
                continue;
            }
            var op = new Op(r.Id, kind, r.RelPath) { CloudId = r.CloudId, NewRel = newRel, AsNew = asNew, Attempts = r.Attempts, Due = r.NextAttemptUtc, Persisted = true };
            lock (_gate) { _ops[op.Id] = op; _index.Add(op); }
        }
    }

    // ---------------------------------------------------------------- detection

    void StartWatcher()
    {
        _watcher = new FileSystemWatcher(Full(acct.FolderName))
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 1 << 20,
            // No Attributes filter: our own in-sync/hydration bookkeeping must not look like edits.
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
        };
        _watcher.Created += (_, e) => Touch(e.FullPath, e.ChangeType);
        _watcher.Changed += (_, e) => Touch(e.FullPath, e.ChangeType);
        _watcher.Renamed += (_, e) => Touch(e.FullPath, e.ChangeType);
        _watcher.Error += (_, e) =>
        {
            Log.Warn($"{Label}: file watcher overflow ({e.GetException().Message}); rescanning");
            _ = Task.Run(Reconcile);
        };
        _watcher.EnableRaisingEvents = true;
    }

    void Touch(string full, WatcherChangeTypes type)
    {
        try
        {
            var rel = WriteRules.RelUnder(SyncRoot, full);
            if (rel is null || WriteRules.IsIgnoredPath(rel)) return;
            FileAttributes a;
            try { a = File.GetAttributes(full); } catch { return; } // already gone
            var isDir = (a & FileAttributes.Directory) != 0;
            if (WriteRules.IsIgnored(Path.GetFileName(rel), a)) return;
            if ((a & FileAttributes.ReparsePoint) != 0 && IsLinked(full)) return;
            if (Cf.IsPlaceholder(full, a))
            {
                // Only a write to a hydrated placeholder can be a local edit; creates/renames of placeholders are our own or arrive as callbacks.
                if (type == WatcherChangeTypes.Changed && !isDir && !Cf.IsDehydrated(a)) QueueUpload(rel, WriteRules.Debounce);
                return;
            }
            if (isDir && type == WatcherChangeTypes.Changed) return;
            var claim = isDir ? null : _saves.TryClaim(Info.Id, rel, DateTime.UtcNow)?.CloudId;
            QueueUpload(rel, WriteRules.Debounce, claim);
        }
        catch (Exception ex) { Log.Error("file watcher event", ex); }
    }

    /// <summary>Queues everything that is not in sync: plain files/folders and edited placeholders (startup, watcher overflow).</summary>
    void Reconcile()
    {
        try
        {
            void Walk(string dir, string rel)
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(dir))
                {
                    var name = Path.GetFileName(path);
                    var childRel = rel + "\\" + name;
                    FileAttributes a;
                    try { a = File.GetAttributes(path); } catch { continue; }
                    if (WriteRules.IsIgnored(name, a)) continue;
                    if ((a & FileAttributes.ReparsePoint) != 0 && IsLinked(path)) continue; // never recurse into a junction
                    var isDir = (a & FileAttributes.Directory) != 0;
                    var ph = Cf.IsPlaceholder(path, a);
                    if (isDir && ph) Walk(path, childRel);
                    else if (!ph) QueueUpload(childRel, TimeSpan.Zero); // a plain folder's own op queues its children
                    else if (!isDir && !Cf.IsDehydrated(a) && !Cf.IsInSync(path)) QueueUpload(childRel, TimeSpan.Zero);
                }
            }
            Walk(Full(acct.FolderName), acct.FolderName);
        }
        catch (Exception ex) { Log.Error($"{Label}: scan failed", ex); }
    }

    // ---- Cloud Files callbacks (via SyncEngine); they only queue work ----

    public void OnRenamed(string cloudId, string srcRel, string? dstRel)
    {
        var row = acct.GetItem(cloudId);
        if (row is null || row.ParentId is null) return;
        if (dstRel is null) { QueueDelete(cloudId, srcRel); return; } // left the sync root (also the Recycle Bin)
        var target = engine.FindAccountByPath(dstRel);
        if (target is null) { Log.Warn($"{Label}: '{dstRel}' is outside any account folder; not synced"); return; }
        if (target != acct)
        {
            target.Write.QueueUpload(dstRel, TimeSpan.Zero); // uploads as a new item there, then removes the old one here
            return;
        }
        var looksTemp = !row.IsFolder && WriteRules.LooksLikeSaveTemp(Path.GetFileName(srcRel), Path.GetFileName(dstRel));
        if (_saves.NoteRename(Info.Id, cloudId, srcRel, dstRel, DateTime.UtcNow, looksTemp)) { Wake(); return; }
        QueueMove(cloudId, srcRel, dstRel);
    }

    public void OnDeleted(string cloudId, string rel)
    {
        if (acct.GetItem(cloudId) is null) return;
        if (_saves.NoteDelete(Info.Id, cloudId, rel, DateTime.UtcNow) == DeleteVerdict.Apply) QueueDelete(cloudId, rel);
        else Wake();
    }

    // ---------------------------------------------------------------- queue

    public void QueueUpload(string rel, TimeSpan delay, string? cloudId = null, bool asNew = false) => Add(OpKind.Upload, rel, cloudId, null, delay, asNew);
    public void QueueDelete(string cloudId, string rel) => Add(OpKind.Delete, rel, cloudId, null, TimeSpan.Zero, false);
    void QueueMove(string cloudId, string rel, string newRel) => Add(OpKind.Move, rel, cloudId, newRel, TimeSpan.Zero, false);

    void Add(OpKind kind, string rel, string? cloudId, string? newRel, TimeSpan delay, bool asNew)
    {
        var due = DateTime.UtcNow + delay;
        lock (_gate)
        {
            if (kind == OpKind.Upload && !asNew && _uploads.TryGetValue(rel, out var existing))
            {
                existing.Due = due; // debounce restarts with every event
                if (existing.CloudId is null && cloudId is not null) { _index.Remove(existing); existing.CloudId = cloudId; _index.Add(existing); }
                return;
            }
            var op = new Op(engine.Db.NextOpId(), kind, rel) { CloudId = cloudId, NewRel = newRel, AsNew = asNew, Due = due, Persisted = kind != OpKind.Upload || asNew };
            if (op.Persisted) engine.Db.SaveOp(Info.Id, ToRow(op));
            _ops[op.Id] = op;
            _index.Add(op);
            if (kind == OpKind.Upload && !asNew) _uploads[rel] = op;
        }
        Wake();
    }

    StateDb.OpRow ToRow(Op o) => new(o.Id, o.Kind.ToString(), o.RelPath, o.CloudId,
        JsonSerializer.Serialize(new { newRel = o.NewRel, asNew = o.AsNew }), o.Attempts, o.Due);

    /// <summary>Starts every ready, unblocked op (while gate slots remain) and returns how long to sleep.</summary>
    TimeSpan Dispatch()
    {
        if (engine.Paused) return TimeSpan.FromMilliseconds(500);
        var now = DateTime.UtcNow;
        foreach (var e in _saves.Expire(now))
        {
            if (e.Deleted) QueueDelete(e.CloudId, e.TempRel);
            else QueueMove(e.CloudId, e.OrigRel, e.TempRel);
        }
        var start = new List<Op>();
        var next = TimeSpan.FromSeconds(1);
        lock (_gate)
        {
            var scanned = 0;
            foreach (var op in _ops.Values)
            {
                if (op.Running) continue;
                if (++scanned > 5000) break;
                if (op.Due > now) { var d = op.Due - now; if (d < next) next = d; continue; }
                if (_index.IsBlocked(op)) continue;
                if (!engine.WriteGate.Wait(0)) break;
                op.Running = true;
                if (_uploads.GetValueOrDefault(op.RelPath) == op) _uploads.Remove(op.RelPath);
                start.Add(op);
            }
        }
        foreach (var op in start) _ = Task.Run(() => RunOpAsync(op));
        return next < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10) : next;
    }

    async Task RunOpAsync(Op op)
    {
        TimeSpan? retry;
        try { retry = await ExecuteAsync(op); }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { engine.WriteGate.Release(); return; }
        catch (Exception ex)
        {
            op.Attempts++;
            retry = WriteRules.Backoff(op.Attempts);
            Log.Warn($"{Label}: {op.Kind} '{op.RelPath}' failed (attempt {op.Attempts}, retry in {retry.Value.TotalSeconds:0}s): {ex.Message}");
            if (op.Attempts == 3) Log.Activity($"Sync problem with {Path.GetFileName(op.RelPath)}: {ex.Message}");
            if (op.Persisted) engine.Db.UpdateOp(op.Id, op.Attempts, DateTime.UtcNow + retry.Value);
        }
        engine.WriteGate.Release();
        lock (_gate)
        {
            op.Running = false;
            if (retry is null)
            {
                _ops.Remove(op.Id);
                _index.Remove(op);
                if (op.Persisted) engine.Db.DeleteOp(op.Id);
            }
            else
            {
                op.Due = DateTime.UtcNow + retry.Value;
                if (op.Kind == OpKind.Upload && !op.AsNew) _uploads.TryAdd(op.RelPath, op);
            }
        }
        Wake();
    }

    /// <summary>Returns null when done, or a delay after which the op should run again without counting as a failure.</summary>
    Task<TimeSpan?> ExecuteAsync(Op op) => op.Kind switch
    {
        OpKind.Upload => UploadPathAsync(op),
        OpKind.Move => MoveAsync(op),
        _ => DeleteAsync(op),
    };

    // ---------------------------------------------------------------- delete / move

    async Task<TimeSpan?> DeleteAsync(Op op)
    {
        var row = acct.GetItem(op.CloudId!);
        if (row is null || row.ParentId is null) return null;
        // A delete that arrives for a renamed-away temp copy while the item itself lives on at its own path (atomic save): not a real delete.
        if (!row.RelPath.Equals(op.RelPath, StringComparison.OrdinalIgnoreCase)
            && Cf.ReadIdentity(Full(row.RelPath)) is { } id && id.AccountId == Info.Id && id.CloudId == row.CloudId) return null;
        try { await acct.Drive.DeleteAsync(row.CloudId, _ct); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { } // already gone
        acct.RemoveRow(row.CloudId);
        Log.Activity($"Deleted {row.LocalName}");
        return null;
    }

    async Task<TimeSpan?> MoveAsync(Op op)
    {
        var row = acct.GetItem(op.CloudId!);
        var newRel = op.NewRel!;
        if (row is null || row.RelPath.Equals(newRel, StringComparison.Ordinal)) return null;
        var parent = acct.FindByPath(WriteRules.ParentRel(newRel));
        if (parent is not { IsFolder: true }) throw new InvalidOperationException("destination folder is not synced yet");
        var name = Path.GetFileName(newRel);
        var cloudName = row.IsNative && name.EndsWith(".url", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        var item = await acct.Drive.MoveAsync(row.CloudId, parent.CloudId != row.ParentId ? parent.CloudId : null,
            cloudName != row.Name ? cloudName : null, _ct);
        acct.ApplyMove(row with { RelPath = newRel, ParentId = parent.CloudId, Name = item.Name, Version = item.Version ?? row.Version });
        var sameDir = WriteRules.ParentRel(row.RelPath).Equals(WriteRules.ParentRel(newRel), StringComparison.OrdinalIgnoreCase);
        Log.Activity(sameDir ? $"Renamed {row.LocalName} to {name}" : $"Moved {row.LocalName} to {WriteRules.ParentRel(newRel)}");
        return null;
    }

    // ---------------------------------------------------------------- upload

    async Task<TimeSpan?> UploadPathAsync(Op op)
    {
        var rel = op.RelPath;
        if (WriteRules.IsIgnoredPath(rel)) return null;
        var full = Full(rel);
        if (IsLinked(full)) return null;
        if (Directory.Exists(full)) return await UploadFolderAsync(op, rel, full);
        return File.Exists(full) ? await UploadFileAsync(op, rel, full) : null;
    }

    async Task<TimeSpan?> UploadFolderAsync(Op op, string rel, string full)
    {
        var ph = Cf.IsPlaceholder(full, File.GetAttributes(full));
        if (ph && !op.AsNew && Cf.ReadIdentity(full) is { } id && id.AccountId == Info.Id
            && acct.GetItem(id.CloudId) is { IsFolder: true } known && known.RelPath.Equals(rel, StringComparison.OrdinalIgnoreCase))
            return null; // an ordinary synced folder: its changes arrive as events for the items inside
        if (ph) Cf.Revert(full); // a folder dragged in from another account: becomes a new folder here

        var row = acct.FindByPath(rel) is { IsFolder: true } r ? r : null;
        if (row is null)
        {
            var parent = acct.FindByPath(WriteRules.ParentRel(rel));
            if (parent is not { IsFolder: true }) throw new InvalidOperationException("parent folder is not synced yet");
            var name = Path.GetFileName(rel);
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
            CloudItem item;
            while (true)
            {
                try { item = await acct.Drive.CreateFolderAsync(parent.CloudId, name, _ct); break; }
                catch (IOException ex) when (ex.InnerException is HttpRequestException && tried.Count < 20)
                {
                    // A cloud folder with this name exists that we have not synced yet: keep both.
                    name = Pure.UniqueName(name, tried.Contains);
                    tried.Add(name);
                    var newFull = Path.Combine(Path.GetDirectoryName(full)!, name);
                    Directory.Move(full, newFull);
                    full = newFull;
                    rel = WriteRules.ParentRel(rel) + "\\" + name;
                }
            }
            row = new ItemRow(Info.Id, item.Id, parent.CloudId, rel, item.Name, null, 0, true);
            acct.SaveRow(row);
        }
        Cf.ConvertToPlaceholder(full, Info.Id, row.CloudId, inSync: true);
        Log.Activity($"Created folder {row.LocalName}");
        foreach (var child in Directory.EnumerateFileSystemEntries(full))
            if (!WriteRules.IsIgnored(Path.GetFileName(child), File.GetAttributes(child))) QueueUpload(rel + "\\" + Path.GetFileName(child), TimeSpan.Zero);
        return null;
    }

    static bool IsClosed(string full)
    {
        try { using var _ = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read); return true; }
        catch (IOException) { return false; }
    }

    async Task<TimeSpan?> UploadFileAsync(Op op, string rel, string full)
    {
        var attrs = File.GetAttributes(full);
        var ph = Cf.IsPlaceholder(full, attrs);
        ItemRow? target = null; // the cloud item this file is an edit of; null = new item
        (string AccountId, string CloudId)? stray = null; // identity of a placeholder that does not belong at this path
        var revert = false;

        if (op.AsNew) revert = ph;
        else if (op.CloudId is not null && acct.GetItem(op.CloudId) is { IsFolder: false } claimed)
        {
            target = claimed; // save-over: the file that replaced the original
            if (ph) revert = Cf.ReadIdentity(full) is not { } own || own.AccountId != Info.Id || own.CloudId != claimed.CloudId;
        }
        else if (ph)
        {
            var id = Cf.ReadIdentity(full);
            var row = id is { } i && i.AccountId == Info.Id ? acct.GetItem(i.CloudId) : null;
            if (row is { IsFolder: false } && row.RelPath.Equals(rel, StringComparison.OrdinalIgnoreCase))
            {
                if (row.IsNative || Cf.IsDehydrated(attrs) || Cf.IsInSync(full)) return null; // nothing local to upload
                target = row;
            }
            else { revert = true; stray = id; } // moved in from another account, or a conflict copy
        }
        else if (acct.FindByPath(rel) is { IsFolder: false } byPath) target = byPath; // a file replaced at a known path

        if (target?.IsNative == true) return null; // .url shortcuts of Google docs are read-only here

        if (!IsClosed(full))
        {
            op.BusySince ??= DateTime.UtcNow;
            if (DateTime.UtcNow - op.BusySince < WriteRules.BusyGrace) return WriteRules.BusyRetry;
        }
        op.BusySince = null;

        var fi = new FileInfo(full);
        var size = fi.Length;
        var mtime = fi.LastWriteTimeUtc;
        var name = Path.GetFileName(rel);
        ItemRow saved;

        if (op.Uploaded is { } up && up.Size == size && up.Mtime == mtime) saved = up.Row; // upload done earlier, only finalizing failed
        else
        {
            CloudItem item;
            try
            {
                if (target is not null)
                {
                    await using var fs = OpenForUpload(full);
                    item = await acct.Drive.UploadAsync(target.ParentId!, target.Name, fs, size, target.CloudId, target.Version, _ct);
                    saved = target with { Version = item.Version, Size = item.Size };
                }
                else
                {
                    var parent = acct.FindByPath(WriteRules.ParentRel(rel));
                    if (parent is not { IsFolder: true }) throw new InvalidOperationException("parent folder is not synced yet");
                    var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
                    while (true)
                    {
                        try
                        {
                            await using var fs = OpenForUpload(full);
                            item = await acct.Drive.UploadAsync(parent.CloudId, name, fs, size, null, null, _ct);
                            break;
                        }
                        catch (IOException ex) when (ex.InnerException is HttpRequestException && tried.Count < 20)
                        {
                            // The cloud has an item of that name we do not know about yet: keep both under a new name.
                            name = Pure.UniqueName(name, tried.Contains);
                            tried.Add(name);
                            var newFull = Path.Combine(Path.GetDirectoryName(full)!, name);
                            using (CloudFilesHost.OwnOperation(full, newFull)) File.Move(full, newFull);
                            full = newFull;
                            rel = WriteRules.ParentRel(rel) + "\\" + name;
                        }
                    }
                    saved = new ItemRow(Info.Id, item.Id, parent.CloudId, rel, item.Name, item.Version, item.Size, false);
                }
            }
            catch (CloudConflictException)
            {
                KeepBoth(rel, full);
                return null;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound && target is not null)
            {
                QueueUpload(rel, TimeSpan.Zero, target.CloudId, asNew: true); // the cloud item is gone: recreate it from the local file
                return null;
            }
            op.Uploaded = (saved, size, mtime);
        }

        acct.SaveRow(saved with { RelPath = rel }); // row first: a failed finalize below then retries without re-uploading
        var changed = File.GetLastWriteTimeUtc(full) != mtime || new FileInfo(full).Length != size;
        if (revert) Cf.Revert(full);
        if (ph && !revert) Cf.SetInSync(full, !changed);
        else Cf.ConvertToPlaceholder(full, Info.Id, saved.CloudId, inSync: !changed);
        op.Uploaded = null;
        Log.Activity($"Uploaded {Path.GetFileName(rel)}");

        if (stray is { } s && s.AccountId != Info.Id) engine.FindAccount(s.AccountId)?.Write.QueueDelete(s.CloudId, rel); // moved here from another account
        if (op.AsNew && op.CloudId is not null && op.CloudId != saved.CloudId) acct.RemoveRow(op.CloudId);
        if (changed) QueueUpload(rel, WriteRules.Debounce); // edited again while uploading
        return null;
    }

    FileStream OpenForUpload(string full) =>
        IsLinked(full) ? throw new IOException($"{full} is a symlink or junction")
        : new(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);

    readonly HashSet<string> _linksLogged = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True (logged once per path) when the item or a folder above it is a symlink/junction: links are never followed.</summary>
    bool IsLinked(string full)
    {
        if (!Pure.PathHasLink(SyncRoot, full)) return false;
        lock (_linksLogged) if (_linksLogged.Add(full)) Log.Warn($"{Label}: skipping {full} (symlink or junction)");
        return true;
    }

    /// <summary>
    /// The cloud copy changed since our version: keep the local file as "name (PC conflict).ext" (uploaded as a new item by a
    /// normal upload op) and let the next poll, forced to a full listing, put the cloud version back at the original path.
    /// </summary>
    void KeepBoth(string rel, string full)
    {
        var dirRel = WriteRules.ParentRel(rel);
        var dirFull = Path.GetDirectoryName(full)!;
        var conflict = WriteRules.ConflictName(Path.GetFileName(rel), Environment.MachineName,
            n => File.Exists(Path.Combine(dirFull, n)) || acct.FindByPath(dirRel + "\\" + n) is not null);
        var conflictFull = Path.Combine(dirFull, conflict);
        using (CloudFilesHost.OwnOperation(full, conflictFull)) File.Move(full, conflictFull); // own: must not look like a user rename
        QueueUpload(dirRel + "\\" + conflict, TimeSpan.Zero); // a stray placeholder is reverted and uploaded as new
        acct.RequestResync();
        Log.Activity($"Conflict: kept both copies of {Path.GetFileName(rel)}");
    }
}
