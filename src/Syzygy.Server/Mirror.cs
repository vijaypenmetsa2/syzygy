using Syzygy.Core;

namespace Syzygy.Server;

/// <summary>Applies one change set from a cloud drive to a local folder so that folder becomes an exact copy.</summary>
public sealed class Mirror(Db db)
{
    const string TmpDir = ".syzygy-tmp";
    const string MarkerFile = ".syzygy-mirror";
    sealed record Entry(string Rel, string? Version, bool IsFolder);

    /// <summary>Returns a status line. <paramref name="confirmed"/> (Run now) allows a mass delete. Throws on failure; the cursor is then left untouched so the next run retries.</summary>
    public async Task<string> RunAsync(string accountId, string target, ICloudDrive drive, CancellationToken ct, bool confirmed = false)
    {
        var root = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try { Directory.CreateDirectory(root); }
        catch (Exception e) { throw new IOException($"Cannot create target folder: {e.Message}", e); }
        if (IsLink(root)) throw new IOException("Target folder is a symlink or reparse point; refusing to follow it.");

        // Mirroring deletes anything not in the cloud, so only ever take over an empty folder or one this account already owns.
        var marker = Path.Combine(root, MarkerFile);
        if (File.Exists(marker) ? File.ReadAllText(marker).Trim() != accountId : Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException("Target folder is not empty and was not created by this mirror job. Choose an empty folder.");
        File.WriteAllText(marker, accountId);

        var cursor = db.Query("SELECT cursor FROM mirror_jobs WHERE account_id=$a",
            r => r.IsDBNull(0) ? null : r.GetString(0), ("$a", accountId)).FirstOrDefault();
        var rootId = (await drive.GetRootAsync(ct)).Id;
        var cs = await drive.GetChangesAsync(cursor, ct);

        var items = db.Query("SELECT cloud_id, rel_path, version, is_folder FROM mirror_items WHERE account_id=$a",
            r => (Id: r.GetString(0), E: new Entry(r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3) != 0)),
            ("$a", accountId)).ToDictionary(x => x.Id, x => x.E);
        // Case-insensitive so names that differ only by case cannot collide on a Windows/SMB target.
        var byPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, e) in items) byPath[e.Rel] = id;

        int downloaded = 0, deleted = 0;
        long bytes = 0;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        // Every write/move/delete goes through here, so a symlink planted inside the target can never redirect it.
        string Resolve(string rel)
        {
            var full = Path.GetFullPath(Path.Combine(root, rel));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, cmp)) throw new IOException($"Path escapes target: {rel}");
            var cur = root;
            foreach (var part in full[(root.Length + 1)..].Split(Path.DirectorySeparatorChar))
            {
                cur = Path.Combine(cur, part);
                if (IsLink(cur)) throw new IOException($"Refusing to follow symlink or reparse point: {rel}");
            }
            return full;
        }

        void DeleteLocal(string rel)
        {
            var p = Resolve(rel);
            if (Directory.Exists(p)) Directory.Delete(p, true);
            else if (File.Exists(p)) File.Delete(p);
        }

        List<string> Descendants(string rel) =>
            items.Where(kv => kv.Value.Rel.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList();

        string Unique(string parentRel, string name, bool folder, string id, HashSet<string> deletedIds)
        {
            if (parentRel == "" && Reserved(name)) name = "_" + name;
            var ext = folder ? "" : Path.GetExtension(name);
            var stem = name[..^ext.Length];
            for (var n = 1; ; n++)
            {
                var candidate = (parentRel == "" ? "" : parentRel + "/") + (n == 1 ? name : $"{stem} ({n}){ext}");
                if (!byPath.TryGetValue(candidate, out var other) || other == id || deletedIds.Contains(other)) return candidate;
            }
        }

        async Task Download(CloudItem u, string dest)
        {
            var tmpDir = Resolve(TmpDir);
            Directory.CreateDirectory(tmpDir);
            var tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N"));
            try
            {
                if (u.IsNativeDoc) await File.WriteAllTextAsync(tmp, $"[InternetShortcut]\r\nURL={u.WebUrl}\r\n", ct);
                else
                {
                    await using var s = await drive.DownloadAsync(u.Id, 0, null, ct);
                    await using var f = File.Create(tmp);
                    await s.CopyToAsync(f, ct);
                }
                File.SetLastWriteTimeUtc(tmp, u.Modified.UtcDateTime);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (Directory.Exists(dest)) Directory.Delete(dest, true);
                File.Move(tmp, dest, overwrite: true);
            }
            finally { File.Delete(tmp); }
        }

        var deletedIds = cs.DeletedIds.ToHashSet();
        var upserted = cs.Upserts.Select(u => u.Id).ToHashSet();
        if (cs.FullResync && items.Count > 0 && upserted.All(i => i == rootId))
            return "Refused: cloud returned an empty listing";
        var gone = items.Keys.Where(k => deletedIds.Contains(k) || cs.FullResync && !upserted.Contains(k)).ToHashSet();
        foreach (var k in gone.ToList()) if (items[k].IsFolder) gone.UnionWith(Descendants(items[k].Rel));
        if (!confirmed && items.Count >= 100 && gone.Count * 2 > items.Count)
            return $"Refused: would delete {gone.Count} of {items.Count} items \u2014 click Run now to confirm";

        try
        {
            var seen = new HashSet<string>();

            // Upserts first so a folder's children can be moved out before the folder itself is deleted.
            foreach (var u in cs.Upserts)
            {
                ct.ThrowIfCancellationRequested();
                if (u.Id == rootId) continue;
                string parentRel;
                if (u.ParentId is null || u.ParentId == rootId) parentRel = "";
                else if (items.TryGetValue(u.ParentId, out var p) && p.IsFolder) parentRel = p.Rel;
                else continue; // parent outside this drive's tree
                seen.Add(u.Id);

                items.TryGetValue(u.Id, out var old);
                if (old is not null && old.IsFolder != u.IsFolder)
                {
                    DeleteLocal(old.Rel);
                    foreach (var d in Descendants(old.Rel)) items.Remove(d);
                    items.Remove(u.Id);
                    old = null;
                }

                var rel = Unique(parentRel, Clean(u.IsNativeDoc && !u.IsFolder ? u.Name + ".url" : u.Name), u.IsFolder, u.Id, deletedIds);
                var dest = Resolve(rel);

                if (old is not null && old.Rel != rel)
                {
                    var src = Resolve(old.Rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    if (u.IsFolder && Directory.Exists(src)) Directory.Move(src, dest);
                    else if (!u.IsFolder && File.Exists(src)) File.Move(src, dest, overwrite: true);
                    if (byPath.TryGetValue(old.Rel, out var o) && o == u.Id) byPath.Remove(old.Rel);
                    if (u.IsFolder)
                        foreach (var d in Descendants(old.Rel))
                        {
                            byPath.Remove(items[d].Rel);
                            items[d] = items[d] with { Rel = rel + items[d].Rel[old.Rel.Length..] };
                            byPath[items[d].Rel] = d;
                        }
                }

                if (u.IsFolder)
                {
                    if (File.Exists(dest)) File.Delete(dest);
                    Directory.CreateDirectory(dest);
                }
                else if (old is null || u.Version is null || u.Version != old.Version || !File.Exists(dest))
                {
                    await Download(u, dest);
                    downloaded++;
                    bytes += u.IsNativeDoc ? 0 : u.Size;
                }

                items[u.Id] = new Entry(rel, u.Version, u.IsFolder);
                byPath[rel] = u.Id;
            }

            foreach (var id in cs.DeletedIds)
            {
                if (!items.TryGetValue(id, out var e)) continue;
                items.Remove(id);
                // If another item already took over this path, leave the disk alone.
                if (byPath.TryGetValue(e.Rel, out var owner) && owner != id) continue;
                byPath.Remove(e.Rel);
                DeleteLocal(e.Rel);
                foreach (var d in Descendants(e.Rel)) { byPath.Remove(items[d].Rel); items.Remove(d); }
                deleted++;
            }

            if (cs.FullResync)
            {
                foreach (var id in items.Keys.Where(k => !seen.Contains(k)).ToList())
                {
                    if (byPath.TryGetValue(items[id].Rel, out var o) && o == id) byPath.Remove(items[id].Rel);
                    items.Remove(id);
                }
                deleted += Sweep(root, "", byPath);
            }
        }
        finally { try { Directory.Delete(Resolve(TmpDir), true); } catch { } }

        db.Transaction(Persist(accountId, items, cs.Cursor));
        var size = bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0} GB" : $"{bytes / 1e6:0.0} MB";
        return $"OK \u2014 {downloaded} downloaded, {deleted} deleted, {size}";
    }

    IEnumerable<(string, (string, object?)[])> Persist(string accountId, Dictionary<string, Entry> items, string cursor)
    {
        yield return ("DELETE FROM mirror_items WHERE account_id=$a", [("$a", accountId)]);
        foreach (var (id, e) in items)
            yield return ("INSERT INTO mirror_items(account_id, cloud_id, rel_path, version, is_folder) VALUES($a,$c,$r,$v,$f)",
                [("$a", accountId), ("$c", id), ("$r", e.Rel), ("$v", e.Version), ("$f", e.IsFolder ? 1 : 0)]);
        yield return ("UPDATE mirror_jobs SET cursor=$c WHERE account_id=$a", [("$c", cursor), ("$a", accountId)]);
    }

    // Deletes everything on disk that is not an expected path; returns how many top-level entries were removed.
    static int Sweep(string dir, string rel, Dictionary<string, string> expected)
    {
        var removed = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(dir))
        {
            var childRel = (rel == "" ? "" : rel + "/") + Path.GetFileName(path);
            if (rel == "" && childRel is TmpDir or MarkerFile) continue;
            var isDir = Directory.Exists(path);
            var isLink = new FileInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (!expected.ContainsKey(childRel))
            {
                if (isDir && !isLink) Directory.Delete(path, true);
                else if (isDir) Directory.Delete(path);
                else File.Delete(path);
                removed++;
            }
            else if (isDir && !isLink) removed += Sweep(path, childRel, expected);
        }
        return removed;
    }

    static bool Reserved(string name) =>
        name.Equals(TmpDir, StringComparison.OrdinalIgnoreCase) || name.Equals(MarkerFile, StringComparison.OrdinalIgnoreCase);

    // Attributes is -1 for a missing path, so check it before testing the flag.
    static bool IsLink(string path)
    {
        var i = new FileInfo(path);
        return i.LinkTarget is not null || (int)i.Attributes != -1 && i.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>Makes a cloud name safe as one path segment on Linux and Windows/SMB.</summary>
    public static string Clean(string name)
    {
        var s = new string(name.Select(c => c < 32 || "/\\<>:\"|?*".Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        return s.Length == 0 ? "_" : s;
    }
}
