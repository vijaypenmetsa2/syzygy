using System.Collections.Concurrent;
using System.Globalization;

namespace Syzygy.Server;

/// <summary>Immutable point-in-time progress of one running mirror job. Holds no credentials or paths, only the current file name.</summary>
public sealed record ProgressSnapshot(string Phase, long FilesDone = 0, long FilesTotal = 0, long BytesDone = 0, long BytesTotal = 0,
    long Deletes = 0, string? Current = null, DateTime? TransferStartUtc = null);

/// <summary>What the page and /mirror/progress show: already formatted, so the browser only sets text.</summary>
public sealed record ProgressView(string AccountId, string Phase, long Value, long Max, string Counts, string Current, string Rate, string Text);

/// <summary>In-memory registry of running jobs, keyed by account id.</summary>
public sealed class MirrorProgress
{
    readonly ConcurrentDictionary<string, ProgressSnapshot> _s = new();

    public ProgressReporter Start(string accountId)
    {
        var r = new ProgressReporter(s => _s[accountId] = s);
        r.Phase("Listing changes\u2026");
        return r;
    }

    public void End(string accountId) => _s.TryRemove(accountId, out _);
    public IReadOnlyDictionary<string, ProgressSnapshot> Running() => _s.ToDictionary(kv => kv.Key, kv => kv.Value);
    public bool IsRunning(string accountId) => _s.ContainsKey(accountId);
}

/// <summary>Collects progress from one <see cref="Mirror.RunAsync"/> and publishes snapshots, at most 4 per second for byte updates.</summary>
public sealed class ProgressReporter(Action<ProgressSnapshot> publish)
{
    readonly object _l = new();
    ProgressSnapshot _s = new("");
    long _fileBase, _last = long.MinValue / 2;
    bool _inFile;

    public ProgressSnapshot Snapshot() { lock (_l) return _s; }

    void Set(ProgressSnapshot s, bool force)
    {
        lock (_l)
        {
            _s = s;
            var now = Environment.TickCount64;
            if (!force && now - _last < 250) return;
            _last = now;
            publish(s);
        }
    }

    public void Phase(string phase) { lock (_l) Set(_s with { Phase = phase }, true); }

    /// <summary>Totals known once the change set is planned; switches to the copy phase.</summary>
    public void Plan(string phase, long files, long bytes, long deletes) { lock (_l) Set(_s with { Phase = phase, FilesTotal = files, BytesTotal = bytes, Deletes = deletes }, true); }

    /// <summary>Called each time the file's stream is opened; a retry of the same file rewinds its byte count.</summary>
    public void BeginFile(string name)
    {
        lock (_l)
        {
            if (!_inFile || _s.Current != name) _fileBase = _s.BytesDone;
            _inFile = true;
            Set(_s with { Current = name, BytesDone = _fileBase, TransferStartUtc = _s.TransferStartUtc ?? DateTime.UtcNow }, true);
        }
    }

    public void AddBytes(long n) { lock (_l) Set(_s with { BytesDone = _s.BytesDone + n }, false); }

    public void FileDone() { lock (_l) { _inFile = false; Set(_s with { FilesDone = _s.FilesDone + 1 }, false); } }
}

/// <summary>Counts bytes read from the inner stream, so any target (local or FTPS) reports progress without knowing about it.</summary>
sealed class CountingStream(Stream inner, Action<long> onRead) : Stream
{
    int C(int n) { if (n > 0) onRead(n); return n; }
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override int Read(byte[] b, int o, int c) => C(inner.Read(b, o, c));
    public override int Read(Span<byte> b) => C(inner.Read(b));
    public override async Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) => C(await inner.ReadAsync(b.AsMemory(o, c), ct));
    public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => C(await inner.ReadAsync(b, ct));
    public override long Seek(long o, SeekOrigin origin) => inner.Seek(o, origin);
    public override void Flush() { }
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    public override ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>Pure formatting and arithmetic for progress display.</summary>
public static class ProgressMath
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const double MinSeconds = 3; // below this the speed is too noisy to show

    /// <summary>0..1, by bytes when the byte total is known, else by files; null while nothing is known (indeterminate).</summary>
    public static double? Fraction(ProgressSnapshot s) =>
        s.BytesTotal > 0 ? Math.Min(1.0, (double)s.BytesDone / s.BytesTotal)
        : s.FilesTotal > 0 ? Math.Min(1.0, (double)s.FilesDone / s.FilesTotal) : null;

    public static string Bytes(long n) =>
        n < 1000 ? $"{n} B" : n < 1_000_000 ? $"{n / 1e3:0.0} KB" : n < 1_000_000_000 ? $"{n / 1e6:0.0} MB" : $"{n / 1e9:0.0} GB";

    public static string Eta(double seconds)
    {
        var s = (long)Math.Ceiling(seconds);
        return s < 60 ? $"~{Math.Max(s, 1)} s left" : s < 3600 ? $"~{(s + 59) / 60} min left" : $"~{s / 3600} h {s % 3600 / 60:00} min left";
    }

    public static double? BytesPerSecond(ProgressSnapshot s, DateTime now) =>
        s.TransferStartUtc is { } t && (now - t).TotalSeconds >= MinSeconds && s.BytesDone > 0 ? s.BytesDone / (now - t).TotalSeconds : null;

    public static double? EtaSeconds(ProgressSnapshot s, DateTime now)
    {
        if (s.TransferStartUtc is not { } t || (now - t).TotalSeconds < MinSeconds) return null;
        if (s.BytesTotal > 0) return BytesPerSecond(s, now) is { } v ? Math.Max(0, s.BytesTotal - s.BytesDone) / v : null;
        return s.FilesDone > 0 && s.FilesTotal > 0 ? Math.Max(0, s.FilesTotal - s.FilesDone) * (now - t).TotalSeconds / s.FilesDone : null;
    }

    public static string Truncate(string? name, int max = 60) =>
        name is null ? "" : name.Length <= max ? name : name[..(max - 1)] + "\u2026";

    public static ProgressView View(string accountId, ProgressSnapshot s, DateTime now)
    {
        var byBytes = s.BytesTotal > 0;
        var max = byBytes ? s.BytesTotal : s.FilesTotal;
        var value = Math.Min(byBytes ? s.BytesDone : s.FilesDone, max);
        var counts = s.FilesTotal > 0 ? $"{Math.Min(s.FilesDone, s.FilesTotal).ToString("N0", Inv)} of {s.FilesTotal.ToString("N0", Inv)} files" : "";
        if (byBytes) counts += $" \u00b7 {Bytes(s.BytesDone)} of {Bytes(s.BytesTotal)}";
        if (s.Deletes > 0) counts += (counts == "" ? "" : " \u00b7 ") + $"{s.Deletes.ToString("N0", Inv)} to delete";
        var rate = new List<string>();
        if (BytesPerSecond(s, now) is { } v) rate.Add(Bytes((long)v) + "/s");
        if (EtaSeconds(s, now) is { } e) rate.Add(Eta(e));
        var pct = Fraction(s) is { } f ? $", {(int)(f * 100)} percent" : "";
        return new(accountId, s.Phase, value, max, counts, Truncate(s.Current), string.Join(" \u00b7 ", rate), $"{s.Phase} {counts}{pct}".Trim());
    }
}
