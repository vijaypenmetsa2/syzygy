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
    string Label => $"{Info.Kind} {Info.Email}";

    public ItemRow? GetItem(string cloudId) => _items.GetValueOrDefault(cloudId);
    ItemRow? Root => _items.Values.FirstOrDefault(r => r.ParentId is null);

    // ---------------------------------------------------------------- loop

    public async Task RunAsync(CancellationToken ct)
    {
        Reload();
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (engine.Paused) { Status = "Paused"; await Task.Delay(500, ct); continue; }
                await PollOnceAsync(ct);
                failures = 0;
                Status = $"Up to date ({DateTime.Now:HH:mm:ss})";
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
            await Task.Delay(TimeSpan.FromSeconds(engine.Settings.PollIntervalSeconds), ct).ContinueWith(_ => { });
        }
    }

    async Task PollOnceAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        await EnsureRootAsync(timeout.Token);
        var cursor = engine.Db.GetCursor(Info.Id);
        var cs = await Drive.GetChangesAsync(cursor, timeout.Token);
        if (cs.FullResync || cs.Upserts.Count > 0 || cs.DeletedIds.Count > 0 || _retry.Count > 0 || cs.Cursor != cursor)
        {
            Status = cs.FullResync ? "Syncing (full listing)" : "Syncing";
            try { Apply(cs); }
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

    void Apply(ChangeSet cs)
    {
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
        foreach (var id in toDelete.Where(_items.ContainsKey).OrderByDescending(id => _items[id].RelPath.Length).ToList())
            if (_items.TryGetValue(id, out var row) && row.ParentId is not null) deleted += DeleteSubtree(row, dirty, removed);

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
            var (didMove, didUpdate) = ApplyExisting(w, dirty);
            if (didMove) moved++;
            if (didUpdate) updated++;
        }
        Flush();

        engine.Db.Commit(Info.Id, dirty.Values, removed, cs.Cursor);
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
        if (attempts > 5) { Log.Warn($"{Label}: giving up on '{item.Name}' ({why})"); return; } // write path: unsynced local edit -> conflict handling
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
    int DeleteSubtree(ItemRow root, Dictionary<string, ItemRow> dirty, HashSet<string> removed)
    {
        var prefix = root.RelPath + "\\";
        var victims = _items.Values
            .Where(r => r.CloudId == root.CloudId || r.RelPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.RelPath.Length).ToList();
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
                    // write path: a not-in-sync file deleted remotely is a conflict (upload it as a new file instead).
                    if (!Cf.IsInSync(path)) { Log.Warn($"{Label}: kept {path} (local changes, deleted in cloud)"); return false; }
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
