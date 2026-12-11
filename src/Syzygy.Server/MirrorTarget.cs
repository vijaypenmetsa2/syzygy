namespace Syzygy.Server;

public sealed record TargetEntry(string Name, bool IsDir, bool IsLink);

/// <summary>
/// Where a mirror writes. All paths are relative to the target root, use '/' and never start with '/'; "" is the root.
/// Implementations must never touch anything outside their root. Failures are thrown as <see cref="IOException"/>.
/// </summary>
public interface IMirrorTarget : IAsyncDisposable
{
    /// <summary>"downloaded" / "uploaded", for the status line.</summary>
    string CopyVerb { get; }
    /// <summary>Creates the root if missing and takes it over: it must be empty or already carry this account's marker.</summary>
    Task PrepareAsync(string accountId, CancellationToken ct);
    Task EnsureDirAsync(string rel, bool replaceFile, CancellationToken ct);
    Task<bool> FileExistsAsync(string rel, CancellationToken ct);
    /// <summary>Writes to a temp name, then renames over <paramref name="rel"/> (replacing a folder if one is there). <paramref name="open"/> may be called again when a transient failure is retried.</summary>
    Task WriteFileAsync(string rel, Func<CancellationToken, Task<Stream>> open, DateTimeOffset modified, CancellationToken ct);
    /// <summary>Renames a file (overwriting) or folder; silently does nothing when the source is missing.</summary>
    Task MoveAsync(string srcRel, string destRel, bool isFolder, CancellationToken ct);
    /// <summary>Deletes a file or a folder tree; does nothing when missing.</summary>
    Task DeleteAsync(string rel, CancellationToken ct);
    Task<IReadOnlyList<TargetEntry>> ListAsync(string rel, CancellationToken ct);
    /// <summary>Removes an entry found by ListAsync that should not exist; a link is removed itself, never followed.</summary>
    Task RemoveStrayAsync(string rel, TargetEntry entry, CancellationToken ct);
    /// <summary>Removes scratch data after a run (success or not).</summary>
    Task CleanupAsync();
}

/// <summary>A folder on the server's disk (the /mirror volume). Every access goes through <see cref="Resolve"/>, so a symlink planted inside the target can never redirect it.</summary>
public sealed class LocalTarget : IMirrorTarget
{
    readonly string _root;
    static readonly StringComparison Cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public LocalTarget(string path) =>
        _root = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public string CopyVerb => "downloaded";
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task PrepareAsync(string accountId, CancellationToken ct)
    {
        try { Directory.CreateDirectory(_root); }
        catch (Exception e) { throw new IOException($"Cannot create target folder: {e.Message}", e); }
        if (IsLink(_root)) throw new IOException("Target folder is a symlink or reparse point; refusing to follow it.");

        // Mirroring deletes anything not in the cloud, so only ever take over an empty folder or one this account already owns.
        var marker = Path.Combine(_root, Mirror.MarkerFile);
        if (File.Exists(marker) ? File.ReadAllText(marker).Trim() != accountId : Directory.EnumerateFileSystemEntries(_root).Any())
            throw new IOException("Target folder is not empty and was not created by this mirror job. Choose an empty folder.");
        File.WriteAllText(marker, accountId);
        return Task.CompletedTask;
    }

    string Resolve(string rel, bool checkLast = true)
    {
        var full = Path.GetFullPath(Path.Combine(_root, rel));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, Cmp)) throw new IOException($"Path escapes target: {rel}");
        var cur = _root;
        var parts = full[(_root.Length + 1)..].Split(Path.DirectorySeparatorChar);
        for (var i = 0; i < parts.Length - (checkLast ? 0 : 1); i++)
        {
            cur = Path.Combine(cur, parts[i]);
            if (IsLink(cur)) throw new IOException($"Refusing to follow symlink or reparse point: {rel}");
        }
        return full;
    }

    string Dir(string rel) => rel == "" ? _root : Resolve(rel);

    public Task EnsureDirAsync(string rel, bool replaceFile, CancellationToken ct)
    {
        var p = Dir(rel);
        if (replaceFile && File.Exists(p)) File.Delete(p);
        Directory.CreateDirectory(p);
        return Task.CompletedTask;
    }

    public Task<bool> FileExistsAsync(string rel, CancellationToken ct) => Task.FromResult(File.Exists(Resolve(rel)));

    public async Task WriteFileAsync(string rel, Func<CancellationToken, Task<Stream>> open, DateTimeOffset modified, CancellationToken ct)
    {
        var dest = Resolve(rel);
        var tmpDir = Resolve(Mirror.TmpDir);
        Directory.CreateDirectory(tmpDir);
        var tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N"));
        try
        {
            await using (var s = await open(ct))
            await using (var f = File.Create(tmp))
                await s.CopyToAsync(f, ct);
            File.SetLastWriteTimeUtc(tmp, modified.UtcDateTime);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
            File.Move(tmp, dest, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    public Task MoveAsync(string srcRel, string destRel, bool isFolder, CancellationToken ct)
    {
        var src = Resolve(srcRel);
        var dest = Resolve(destRel);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (isFolder && Directory.Exists(src)) Directory.Move(src, dest);
        else if (!isFolder && File.Exists(src)) File.Move(src, dest, overwrite: true);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string rel, CancellationToken ct)
    {
        var p = Resolve(rel);
        if (Directory.Exists(p)) Directory.Delete(p, true);
        else if (File.Exists(p)) File.Delete(p);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TargetEntry>> ListAsync(string rel, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TargetEntry>>([.. Directory.EnumerateFileSystemEntries(Dir(rel)).Select(p =>
            new TargetEntry(Path.GetFileName(p), Directory.Exists(p), new FileInfo(p).Attributes.HasFlag(FileAttributes.ReparsePoint)))]);

    public Task RemoveStrayAsync(string rel, TargetEntry e, CancellationToken ct)
    {
        var p = Resolve(rel, checkLast: false);
        if (e.IsDir && !e.IsLink) Directory.Delete(p, true);
        else if (e.IsDir) Directory.Delete(p);
        else File.Delete(p);
        return Task.CompletedTask;
    }

    public Task CleanupAsync()
    {
        try { Directory.Delete(Resolve(Mirror.TmpDir), true); } catch { }
        return Task.CompletedTask;
    }

    // Attributes is -1 for a missing path, so check it before testing the flag.
    static bool IsLink(string path)
    {
        var i = new FileInfo(path);
        return i.LinkTarget is not null || (int)i.Attributes != -1 && i.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }
}
