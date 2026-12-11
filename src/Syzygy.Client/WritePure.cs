namespace Syzygy.Client;

public enum OpKind { Upload, Move, Delete }

/// <summary>One queued write-path operation. Mutated only under WriteSync's lock (except while Running, by its own worker).</summary>
public sealed class Op(long id, OpKind kind, string relPath)
{
    public long Id { get; } = id;
    public OpKind Kind { get; } = kind;
    public string RelPath { get; } = relPath;
    public string? CloudId { get; set; }
    public string? NewRel { get; set; }
    /// <summary>Upload as a brand new cloud item even though a row (CloudId) exists: the cloud item was deleted remotely.</summary>
    public bool AsNew { get; set; }
    public int Attempts { get; set; }
    public DateTime Due { get; set; }
    public bool Running { get; set; }
    public bool Persisted { get; set; }
    public DateTime? BusySince { get; set; }
    /// <summary>Set once the bytes are in the cloud, so a failed finalize step does not upload again.</summary>
    public (ItemRow Row, long Size, DateTime Mtime)? Uploaded { get; set; }
}

public static class WriteRules
{
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(750);
    public static readonly TimeSpan BusyRetry = TimeSpan.FromMilliseconds(500);
    /// <summary>A file still held open for writing after this long (Excel keeps workbooks open) is uploaded anyway.</summary>
    public static readonly TimeSpan BusyGrace = TimeSpan.FromSeconds(20);

    public static bool IsIgnored(string name, FileAttributes attrs = 0) =>
        name.StartsWith("~$") || name.StartsWith(".~lock.") || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
        || (attrs & (FileAttributes.Hidden | FileAttributes.Temporary)) == (FileAttributes.Hidden | FileAttributes.Temporary);

    public static bool IsIgnoredPath(string rel) => rel.Split('\\').Any(s => IsIgnored(s));

    /// <summary>Is renaming <paramref name="orig"/> to <paramref name="renamed"/> plausibly the first step of an atomic save (Word: ~WRL0001.tmp, Excel: 8 hex chars without extension)?</summary>
    public static bool LooksLikeSaveTemp(string orig, string renamed) =>
        IsIgnored(renamed) || (Path.GetExtension(renamed).Length == 0 && Path.GetExtension(orig).Length > 0);

    public static string ConflictName(string name, string machine, Func<string, bool> isTaken)
    {
        var ext = Path.GetExtension(name);
        return Pure.UniqueName($"{name[..^ext.Length]} ({machine} conflict){ext}", isTaken);
    }

    /// <summary>Delay before retry number <paramref name="attempts"/> (1-based): 1 s, 2 s, 5 s, 15 s, 60 s, then 5 min.</summary>
    public static TimeSpan Backoff(int attempts) => attempts switch
    {
        <= 1 => TimeSpan.FromSeconds(1),
        2 => TimeSpan.FromSeconds(2),
        3 => TimeSpan.FromSeconds(5),
        4 => TimeSpan.FromSeconds(15),
        5 => TimeSpan.FromSeconds(60),
        _ => TimeSpan.FromMinutes(5),
    };

    /// <summary>Path relative to <paramref name="root"/>, or null when outside. Accepts full paths and drive-less "normalized" paths (\Users\...).</summary>
    public static string? RelUnder(string root, string path)
    {
        static string Strip(string p)
        {
            p = p.Replace('/', '\\');
            if (p.StartsWith(@"\\?\")) p = p[4..];
            if (p.Length > 1 && p[1] == ':') p = p[2..];
            return p.TrimEnd('\\');
        }
        var r = Strip(root);
        var s = Strip(path);
        return s.Length > r.Length && s.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase) ? s[(r.Length + 1)..] : null;
    }

    public static string ParentRel(string rel) { var i = rel.LastIndexOf('\\'); return i < 0 ? "" : rel[..i]; }
}

public enum DeleteVerdict { Apply, Defer, Ignore }
public sealed record SaveEntry(string AccountId, string CloudId, string OrigRel, string TempRel, DateTime At, bool Deleted);

/// <summary>
/// Detects "save by rename" patterns (Word, Excel, ReplaceFile): a placeholder renamed away, then a new file appearing at its
/// original path within <see cref="Window"/>. Pure state machine; callers feed it events and act on the verdicts.
/// </summary>
public sealed class SaveTracker
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);
    readonly object _gate = new();
    readonly List<SaveEntry> _pending = [];
    readonly List<(SaveEntry Entry, DateTime At)> _claimed = [];

    public bool Tracks(string cloudId) { lock (_gate) return _pending.Any(e => e.CloudId == cloudId); }

    /// <summary>Returns true when the rename is held back (not applied to the cloud yet).</summary>
    public bool NoteRename(string accountId, string cloudId, string srcRel, string dstRel, DateTime now, bool looksLikeTemp)
    {
        lock (_gate)
        {
            var i = _pending.FindIndex(e => e.CloudId == cloudId);
            if (i >= 0) { _pending[i] = _pending[i] with { TempRel = dstRel }; return true; }
            if (!looksLikeTemp) return false;
            _pending.Add(new SaveEntry(accountId, cloudId, srcRel, dstRel, now, false));
            return true;
        }
    }

    /// <summary>A new file appeared at <paramref name="rel"/>: returns the cloud id it is an edit of, if any.</summary>
    public SaveEntry? TryClaim(string accountId, string rel, DateTime now)
    {
        lock (_gate)
        {
            var i = _pending.FindIndex(e => e.AccountId == accountId && now - e.At <= Window && e.OrigRel.Equals(rel, StringComparison.OrdinalIgnoreCase));
            if (i < 0) return null;
            var e = _pending[i];
            _pending.RemoveAt(i);
            _claimed.Add((e, now));
            return e;
        }
    }

    public DeleteVerdict NoteDelete(string accountId, string cloudId, string rel, DateTime now)
    {
        lock (_gate)
        {
            if (_claimed.Any(c => c.Entry.AccountId == accountId && c.Entry.CloudId == cloudId
                    && c.Entry.TempRel.Equals(rel, StringComparison.OrdinalIgnoreCase) && now - c.At <= Window * 2)) return DeleteVerdict.Ignore;
            var i = _pending.FindIndex(e => e.CloudId == cloudId && e.TempRel.Equals(rel, StringComparison.OrdinalIgnoreCase));
            if (i < 0) return DeleteVerdict.Apply;
            _pending[i] = _pending[i] with { Deleted = true };
            return DeleteVerdict.Defer;
        }
    }

    /// <summary>Entries whose window passed without a new file: the caller applies what really happened (rename, or delete if Deleted).</summary>
    public List<SaveEntry> Expire(DateTime now)
    {
        lock (_gate)
        {
            _claimed.RemoveAll(c => now - c.At > Window * 2);
            var due = _pending.Where(e => now - e.At > Window).ToList();
            _pending.RemoveAll(due.Contains);
            return due;
        }
    }
}

/// <summary>
/// Ordering rule: an op waits for earlier ops on the same cloud item and for earlier ops on its own path or any ancestor folder
/// (and likewise for a move's target path), so a child never runs before its parent folder exists. Not thread-safe; callers lock.
/// </summary>
public sealed class OpIndex
{
    readonly Dictionary<string, List<long>> _byPath = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<long>> _byId = new();

    static IEnumerable<string> Paths(Op op) => new[] { op.RelPath, op.NewRel }.Where(p => !string.IsNullOrEmpty(p))!;

    public void Add(Op op)
    {
        foreach (var p in Paths(op)) Slot(_byPath, p).Add(op.Id);
        if (op.CloudId is not null) Slot(_byId, op.CloudId).Add(op.Id);
    }

    public void Remove(Op op)
    {
        foreach (var p in Paths(op)) Drop(_byPath, p, op.Id);
        if (op.CloudId is not null) Drop(_byId, op.CloudId, op.Id);
    }

    public bool Contains(string? rel, string? cloudId) =>
        (rel is not null && _byPath.ContainsKey(rel)) || (cloudId is not null && _byId.ContainsKey(cloudId));

    public bool IsBlocked(Op op)
    {
        if (op.CloudId is not null && Earlier(_byId, op.CloudId, op.Id)) return true;
        foreach (var start in Paths(op))
            for (var p = start; p.Length > 0; p = WriteRules.ParentRel(p))
                if (Earlier(_byPath, p, op.Id)) return true;
        return false;
    }

    static bool Earlier(Dictionary<string, List<long>> map, string key, long id) => map.TryGetValue(key, out var l) && l.Any(x => x < id);
    static List<long> Slot(Dictionary<string, List<long>> map, string key) => map.TryGetValue(key, out var l) ? l : map[key] = [];
    static void Drop(Dictionary<string, List<long>> map, string key, long id)
    {
        if (!map.TryGetValue(key, out var l)) return;
        l.Remove(id);
        if (l.Count == 0) map.Remove(key);
    }
}
