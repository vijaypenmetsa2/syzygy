using System.Collections.Concurrent;
using Syzygy.Core;

namespace Syzygy.Client;

/// <summary>
/// Per-account read-path sync: owns the account's item state, polls the cloud for changes and applies them to the
/// placeholder tree. The write path (uploads, local rename/delete to cloud, conflicts) is meant to be a separate class
/// that shares <see cref="GetItem"/>/<see cref="Drive"/> and the state db.
/// </summary>
public sealed class AccountSync(SyncEngine engine, AccountInfo info, ICloudDrive drive)
{
    public AccountInfo Info { get; } = info;
    public ICloudDrive Drive { get; } = drive;
    public string Status { get; private set; } = "Starting";

    // Mutated only by the poll thread; read by hydration callbacks (hence concurrent collections).
    readonly ConcurrentDictionary<string, ItemRow> _items = new();
    readonly ConcurrentDictionary<string, string> _idByPath = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (CloudItem Item, int Attempts)> _retry = [];
    static readonly SemaphoreSlim HydrateGate = new(4);

    public string FolderName => Pure.SanitizeName($"{(Info.Kind == ProviderKind.OneDrive ? "OneDrive" : "Google Drive")} - {Info.Email}");
    string SyncRoot => engine.Settings.SyncRootPath;
    string Full(string rel) => Path.Combine(SyncRoot, rel);
    string Provider => Info.Kind == ProviderKind.OneDrive ? "OneDrive" : "Google Drive";
    string Label => $"{Info.Kind} {Info.Email}";

    WriteSync? _write;
    public WriteSync Write => LazyInitializer.EnsureInitialized(ref _write, () => new WriteSync(engine, this));

    // Files whose hydration hit "deleted in the cloud" since the last poll; they also cut the poll delay short.
    int _skippedDeleted;
    readonly SemaphoreSlim _wake = new(0, 1);

    public void NoteDeletedInCloud()
    {
        Interlocked.Increment(ref _skippedDeleted);
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    public ItemRow? GetItem(string cloudId) => _items.GetValueOrDefault(cloudId);
    public ItemRow? FindByPath(string rel) => _idByPath.TryGetValue(rel, out var id) ? _items.GetValueOrDefault(id) : null;

    // ---- row updates for the write path (in memory + db; the poll thread uses Put/Commit itself) ----

    public void SaveRow(ItemRow row)
    {
        Put(row, null);
        engine.Db.Commit(Info.Id, [row], [], null);
    }

    /// <summary>Removes the row and, for folders, everything below it. Never touches a path another row has since taken over.</summary>
    public void RemoveRow(string cloudId)
    {
        if (!_items.TryGetValue(cloudId, out var row)) return;
        var gone = new List<ItemRow> { row };
        if (row.IsFolder)
        {
            var prefix = row.RelPath + "\\";
            gone.AddRange(_items.Values.Where(r => r.RelPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
        }
        foreach (var r in gone)
        {
            _items.TryRemove(r.CloudId, out _);
            _idByPath.TryRemove(new KeyValuePair<string, string>(r.RelPath, r.CloudId));
        }
        engine.Db.Commit(Info.Id, [], gone.Select(r => r.CloudId), null);
    }

    /// <summary>Records a cloud move/rename done by the write path, rewriting the paths of everything below a folder.</summary>
    public void ApplyMove(ItemRow to)
    {
        var changed = new List<ItemRow> { to };
        if (_items.TryGetValue(to.CloudId, out var from) && from.IsFolder)
        {
            var prefix = from.RelPath + "\\";
            changed.AddRange(_items.Values.Where(r => r.RelPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(r => r with { RelPath = to.RelPath + "\\" + r.RelPath[prefix.Length..] }));
        }
        foreach (var r in changed) Put(r, null);
        engine.Db.Commit(Info.Id, changed, [], null);
    }

    /// <summary>Makes the next poll do a full listing, which restores any item whose local copy was moved away (conflicts).</summary>
    public void RequestResync() => engine.Db.ClearCursor(Info.Id);
    ItemRow? Root => _items.Values.FirstOrDefault(r => r.ParentId is null);

    // ---------------------------------------------------------------- loop

    public async Task RunAsync(CancellationToken ct)
    {
        Reload();
        _ = Task.Run(() => Write.RunAsync(ct));
        var failures = 0;
        var pollStart = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (engine.Paused) { Status = "Paused"; await Task.Delay(500, ct); continue; }
                while (_wake.CurrentCount > 0) _wake.Wait(0);
                pollStart = DateTime.UtcNow;
                Status = Feedback.Checking(0);
                await PollOnceAsync(ct);
                failures = 0;
                Status = $"Up to date ({DateTime.Now:HH:mm:ss})";
                if (Interlocked.Exchange(ref _skippedDeleted, 0) is > 0 and var skipped)
                    Log.Activity($"{Label}: {Feedback.SkippedDeleted(skipped, Provider)}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ReauthRequiredException ex)
            {
                Status = "Sign-in needed: re-authorize this account in the server web UI";
                Log.Warn($"{Label}: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(30), ct).ContinueWith(_ => { });
                continue;
            }
            catch (Exception ex)
            {
                failures++;
                Status = $"Error: {ex.Message}";
                Log.Error($"{Label}: sync failed", ex);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, Math.Min(failures, 4)))), ct).ContinueWith(_ => { });
                continue;
            }
            try
            {
                // A wake-up (placeholder deleted in the cloud) ends the wait early, but never sooner than 5 s after the poll began.
                if (await _wake.WaitAsync(TimeSpan.FromSeconds(engine.Settings.PollIntervalSeconds), ct))
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, 5 - (DateTime.UtcNow - pollStart).TotalSeconds)), ct);
            }
            catch (OperationCanceledException) { }
        }
    }

    async Task PollOnceAsync(CancellationToken ct)
    {
        await EnsureRootAsync(ct);
        var cursor = engine.Db.GetCursor(Info.Id);
        // The first listing can take long on big drives; individual requests have their own timeouts.
        if (cursor is null) cursor = await FirstSyncAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        Action<int> onPage = n => Status = Feedback.Checking(n);
        var cs = Drive switch
        {
            OneDriveDrive d => await d.GetChangesAsync(cursor, onPage, timeout.Token),
            GoogleDrive g => await g.GetChangesAsync(cursor, onPage, timeout.Token),
            _ => await Drive.GetChangesAsync(cursor, timeout.Token),
        };
        if (cs.FullResync || cs.Upserts.Count > 0 || cs.DeletedIds.Count > 0 || _retry.Count > 0 || cs.Cursor != cursor)
        {
            var total = cs.Upserts.Count + cs.DeletedIds.Count;
            if (total >= 1000) Log.Activity($"{Label}: {Feedback.LargeChangeSet(total, Provider)}");
            Status = Feedback.Applying(0, total);
            try { Apply(cs, cs.Cursor, new ApplyProgress(s => Status = s, total).Report); }
            catch { Reload(); throw; } // memory may be ahead of the db: rebuild from the committed state
        }
    }

    void Reload()
    {
        _items.Clear();
        _idByPath.Clear();
        foreach (var r in engine.Db.LoadItems(Info.Id)) { _items[r.CloudId] = r; _idByPath[r.RelPath] = r.CloudId; }
    }

    async Task EnsureRootAsync(CancellationToken ct)
    {
        var root = Root;
        if (root is not null && Directory.Exists(Full(root.RelPath))) return;
        if (root is null)
        {
            var ci = await Drive.GetRootAsync(ct);
            root = new ItemRow(Info.Id, ci.Id, null, FolderName, FolderName, null, 0, true);
        }
        var hr = Cf.CreatePlaceholders(SyncRoot, [new Cf.NewItem(root.RelPath, true, 0, DateTimeOffset.Now, DateTimeOffset.Now,
            $"{Info.Id}|{root.CloudId}", false)])[0];
        if (hr.Failed && (int)hr != unchecked((int)0x800700B7)) throw new InvalidOperationException($"Could not create account folder: 0x{(int)hr:X8}");
        Put(root, null);
        engine.Db.Commit(Info.Id, [root], [], null);
    }

    // ---------------------------------------------------------------- applying changes

    sealed record Work(CloudItem Item, ItemRow Row, bool IsCreate)
    {
        public string ParentRel => Row.RelPath[..Math.Max(0, Row.RelPath.LastIndexOf('\\'))];
        public int Depth => Row.RelPath.Count(c => c == '\\');
    }

    /// <summary>
    /// First sync: take a "from now" cursor, then walk the tree top-down creating each folder's placeholders as soon as it is listed.
    /// The cursor is saved only when the walk completes; changes made during the walk arrive via the normal delta.
    /// </summary>
    async Task<string> FirstSyncAsync(CancellationToken ct)
    {
        var cursor0 = await Drive.GetLatestCursorAsync(ct);
        var rootId = Root!.CloudId;
        var seen = new HashSet<string> { rootId };
        var found = 0;
        Status = "Listing files… 0 found";
        await Pure.WalkTreeAsync(rootId, Drive.ListChildrenAsync, (folderId, kids) =>
        {
            var items = kids.Select(k => k with { ParentId = folderId }).ToList();
            try { Apply(new ChangeSet(items, [], "", false), null); }
            catch { Reload(); throw; }
            foreach (var k in items) seen.Add(k.Id);
            var before = found;
            found += items.Count;
            Status = $"Listing files… {found:N0} found";
            if (found / 5000 != before / 5000) Log.Activity($"{Label}: listing… {found:N0} items");
        }, 4, ct);

        // Anything we knew about that the walk did not see is gone from the cloud (unsynced local edits survive in Apply).
        var gone = _items.Values.Where(r => r.ParentId is not null && !seen.Contains(r.CloudId)).Select(r => r.CloudId).ToList();
        try { Apply(new ChangeSet([], gone, cursor0, false), cursor0); }
        catch { Reload(); throw; }
        Log.Activity($"{Label}: listing complete, {found:N0} items");
        return cursor0;
    }

    void Apply(ChangeSet cs, string? cursorToSave, Action<int>? progress = null)
    {
        var done = 0;
        var dirty = new Dictionary<string, ItemRow>();
        var removed = new HashSet<string>();
        int created = 0, updated = 0, moved = 0, deleted = 0;

        // 1. deletes (deepest first). Full listings also drop everything that is no longer in the cloud.
        var toDelete = new HashSet<string>(cs.DeletedIds);
        if (cs.FullResync)
        {
            var keep = cs.Upserts.Select(i => i.Id).ToHashSet();
            foreach (var r in _items.Values) if (r.ParentId is not null && !keep.Contains(r.CloudId)) toDelete.Add(r.CloudId);
        }
        // Index children once: DeleteSubtree used to scan every row per deleted item (quadratic on big deletes).
        var kids = (toDelete.Count == 0 ? [] : _items.Values.Where(r => r.ParentId is not null)).ToLookup(r => r.ParentId!);
        foreach (var id in toDelete.Where(_items.ContainsKey).OrderByDescending(id => _items[id].RelPath.Length).ToList())
        {
            if (_items.TryGetValue(id, out var row) && row.ParentId is not null) deleted += DeleteSubtree(row, kids, dirty, removed);
            progress?.Invoke(++done);
        }

        // 2. plan upserts (parents first, as the contract guarantees), newest data per id wins
        var incoming = new Dictionary<string, CloudItem>();
        foreach (var (item, _) in _retry.Values) incoming[item.Id] = item;
        foreach (var item in cs.Upserts) incoming[item.Id] = item;
        _retry.Clear();

        var rootId = Root?.CloudId;
        var planned = new Dictionary<string, ItemRow>();
        var plannedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var work = new List<Work>();
        foreach (var item in incoming.Values)
        {
            if (item.Id == rootId || item.ParentId is null) continue;
            var parent = planned.GetValueOrDefault(item.ParentId) ?? _items.GetValueOrDefault(item.ParentId);
            if (parent is null) { Log.Warn($"{Label}: parent {item.ParentId} of '{item.Name}' unknown; skipped"); continue; }
            var row = BuildRow(item, parent, plannedPaths);
            planned[item.Id] = row;
            var existing = _items.GetValueOrDefault(item.Id);
            work.Add(new Work(item, row, existing is null || !Exists(existing)));
        }

        // 3. execute: shallow first, same-parent creates adjacent so they go in one CfCreatePlaceholders call
        var batch = new List<Work>();
        void Flush()
        {
            if (batch.Count == 0) return;
            created += CreateBatch(batch, dirty);
            done += batch.Count;
            progress?.Invoke(done);
            batch.Clear();
        }
        foreach (var w in work.OrderBy(w => w.Depth).ThenBy(w => w.ParentRel, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.IsCreate))
        {
            if (w.IsCreate)
            {
                if (batch.Count > 0 && !string.Equals(batch[0].ParentRel, w.ParentRel, StringComparison.OrdinalIgnoreCase)) Flush();
                batch.Add(w);
                continue;
            }
            Flush();
            progress?.Invoke(++done);
            var (didMove, didUpdate) = ApplyExisting(w, dirty);
            if (didMove) moved++;
            if (didUpdate) updated++;
        }
        Flush();

        engine.Db.Commit(Info.Id, dirty.Values, removed, cursorToSave);
        if (created + updated + moved + deleted > 0)
            Log.Activity($"{Label}: {created} new, {updated} updated, {moved} moved, {deleted} removed");
    }

    ItemRow BuildRow(CloudItem item, ItemRow parent, HashSet<string> plannedPaths)
    {
        var name = Pure.UniqueName(Pure.LocalName(item.Name, item.IsNativeDoc), cand =>
        {
            var rel = parent.RelPath + "\\" + cand;
            return plannedPaths.Contains(rel) || (_idByPath.TryGetValue(rel, out var other) && other != item.Id);
        });
        var relPath = parent.RelPath + "\\" + name;
        plannedPaths.Add(relPath);
        var native = item.IsNativeDoc && !item.IsFolder;
        return new ItemRow(Info.Id, item.Id, parent.CloudId, relPath, item.Name,
            native ? null : item.Version, // shortcut content only depends on the URL, not the doc's revision
            native ? Pure.ShortcutContent(item.WebUrl ?? "").Length : item.Size,
            item.IsFolder, native, item.WebUrl);
    }

    bool Exists(ItemRow r) => r.IsFolder ? Directory.Exists(Full(r.RelPath)) : File.Exists(Full(r.RelPath));

    void Put(ItemRow row, Dictionary<string, ItemRow>? dirty)
    {
        if (_items.TryGetValue(row.CloudId, out var old) && old.RelPath != row.RelPath) _idByPath.TryRemove(old.RelPath, out _);
        _items[row.CloudId] = row;
        _idByPath[row.RelPath] = row.CloudId;
        if (dirty is not null) dirty[row.CloudId] = row;
    }

    void Retry(CloudItem item, string why)
    {
        var attempts = _retry.TryGetValue(item.Id, out var r) ? r.Attempts + 1 : 1;
        // Giving up is safe for local edits: their upload carries the old version as If-Match and turns into a conflict copy.
        if (attempts > 5) { Log.Warn($"{Label}: giving up on '{item.Name}' ({why})"); return; }
        Log.Warn($"{Label}: '{item.Name}' not applied ({why}); will retry");
        _retry[item.Id] = (item, attempts);
    }

    int CreateBatch(List<Work> batch, Dictionary<string, ItemRow> dirty)
    {
        var parentRel = batch[0].ParentRel;
        var parentPath = Full(parentRel);
        var pinnedParent = Cf.IsPinned(parentPath);
        var items = batch.Select(w => new Cf.NewItem(w.Row.LocalName, w.Row.IsFolder, w.Row.Size, w.Item.Created, w.Item.Modified,
            $"{Info.Id}|{w.Row.CloudId}", w.Row.IsNative)).ToList();
        var results = Cf.CreatePlaceholders(parentPath, items);
        var ok = 0;
        for (var i = 0; i < batch.Count; i++)
        {
            var w = batch[i];
            if (results[i].Succeeded) ok++;
            else if ((int)results[i] != unchecked((int)0x800700B7)) // ALREADY_EXISTS: adopt what is there
            {
                Retry(w.Item, $"create failed 0x{(int)results[i]:X8}");
                continue;
            }
            // An existing row at a different path (missing on disk, or moved while absent) is replaced.
            Put(w.Row, dirty);
            if (pinnedParent) PinAndHydrate(Full(w.Row.RelPath), w.Row.IsFolder);
        }
        return ok;
    }

    (bool Moved, bool Updated) ApplyExisting(Work w, Dictionary<string, ItemRow> dirty)
    {
        var ex = _items[w.Row.CloudId];
        var row = w.Row;
        var change = Pure.Plan(ex, row);
        bool moved = false, updated = false;
        // Never touch content (dehydrate/overwrite) while a local change to this item is queued or uploading.
        if (change.HasFlag(Change.Content) && Write.IsBusy(row.CloudId, ex.RelPath))
        {
            change &= ~Change.Content;
            row = row with { Version = ex.Version, Size = ex.Size };
            Retry(w.Item, "local change pending upload");
        }

        if (change.HasFlag(Change.Move))
        {
            if (!MoveLocal(ex, row, dirty)) { Retry(w.Item, "move failed"); return (false, false); }
            moved = true;
        }
        if (change.HasFlag(Change.Content))
        {
            if (UpdateContent(Full(row.RelPath), row, w.Item)) updated = true;
            else
            {
                row = row with { Version = ex.Version, Size = ex.Size }; // keep the version we actually have locally
                Retry(w.Item, "content update failed (file open or has local changes)");
            }
        }
        if (row != _items[row.CloudId]) Put(row, dirty);
        return (moved, updated);
    }

    bool UpdateContent(string path, ItemRow row, CloudItem item)
    {
        try
        {
            var pinned = Cf.IsPinned(path);
            Cf.UpdateAndDehydrate(path, row.Size, item.Created, item.Modified);
            if (pinned) HydrateInBackground(path);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"{Label}: update of {path} failed: {ex.Message}");
            return false;
        }
    }

    bool MoveLocal(ItemRow from, ItemRow to, Dictionary<string, ItemRow> dirty)
    {
        var src = Full(from.RelPath);
        var dst = Full(to.RelPath);
        if (Pure.PathHasLink(SyncRoot, src) || Pure.PathHasLink(SyncRoot, dst))
        {
            Log.Warn($"{Label}: not moving {src} (symlink or junction on the path)");
            return false;
        }
        try
        {
            using (CloudFilesHost.OwnOperation(src, dst))
            {
                if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase)) // case-only rename
                {
                    var tmp = src + ".syzygy-tmp";
                    Move(src, tmp, from.IsFolder);
                    Move(tmp, dst, from.IsFolder);
                }
                else Move(src, dst, from.IsFolder);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"{Label}: move {src} -> {dst} failed: {ex.Message}");
            return false;
        }
        // Children moved with the folder: rewrite their paths.
        var prefix = from.RelPath + "\\";
        foreach (var r in _items.Values.Where(r => r.RelPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            Put(r with { RelPath = to.RelPath + "\\" + r.RelPath[prefix.Length..] }, dirty);
        return true;
    }

    static void Move(string src, string dst, bool isFolder)
    {
        if (isFolder) Directory.Move(src, dst); else File.Move(src, dst);
    }

    /// <summary>Deletes the item and everything below it locally. Unsynced local files and non-empty folders are kept.</summary>
    int DeleteSubtree(ItemRow root, ILookup<string, ItemRow> kids, Dictionary<string, ItemRow> dirty, HashSet<string> removed)
    {
        var victims = new List<ItemRow>();
        var stack = new Stack<ItemRow>([root]);
        while (stack.TryPop(out var r))
        {
            victims.Add(r);
            if (r.IsFolder) foreach (var k in kids[r.CloudId]) if (_items.ContainsKey(k.CloudId)) stack.Push(k);
        }
        victims.Sort((a, b) => b.RelPath.Length.CompareTo(a.RelPath.Length));
        var n = 0;
        foreach (var v in victims)
        {
            if (!TryDeleteLocal(v)) continue;
            _items.TryRemove(v.CloudId, out _);
            _idByPath.TryRemove(v.RelPath, out _);
            dirty.Remove(v.CloudId);
            removed.Add(v.CloudId);
            n++;
        }
        return n;
    }

    bool TryDeleteLocal(ItemRow r)
    {
        var path = Full(r.RelPath);
        if (Pure.PathHasLink(SyncRoot, path))
        {
            Log.Warn($"{Label}: not deleting {path} (symlink or junction on the path)");
            return true; // forget the row, leave the disk alone
        }
        try
        {
            using (CloudFilesHost.OwnOperation(path))
            {
                if (r.IsFolder)
                {
                    if (Directory.Exists(path)) Directory.Delete(path, recursive: false);
                }
                else if (File.Exists(path))
                {
                    // Deleted in the cloud but edited locally: keep it and upload it as a new file (the row is dropped once that succeeds).
                    if (!Cf.IsInSync(path))
                    {
                        Log.Warn($"{Label}: kept {path} (local changes, deleted in cloud)");
                        Write.QueueUpload(r.RelPath, TimeSpan.Zero, r.CloudId, asNew: true);
                        return false;
                    }
                    var attrs = File.GetAttributes(path);
                    if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly); // .url placeholders are read-only
                    File.Delete(path);
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"{Label}: could not delete {path}: {ex.Message}");
            return false;
        }
    }

    // ---------------------------------------------------------------- pinned ("always keep on this device")

    void PinAndHydrate(string path, bool isFolder)
    {
        try
        {
            Cf.Pin(path);
            if (!isFolder) HydrateInBackground(path);
        }
        catch (Exception ex) { Log.Warn($"{Label}: pin {path} failed: {ex.Message}"); }
    }

    void HydrateInBackground(string path) => _ = Task.Run(async () =>
    {
        await HydrateGate.WaitAsync();
        try { Cf.Hydrate(path); }
        catch (Exception ex) { Log.Warn($"{Label}: hydrate {path} failed: {ex.Message}"); }
        finally { HydrateGate.Release(); }
    });
}
