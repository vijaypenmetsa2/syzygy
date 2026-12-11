using System.Text;
using Syzygy.Core;

namespace Syzygy.Server;

/// <summary>Applies one change set from a cloud drive to a target (local folder or FTPS server) so that it becomes an exact copy.</summary>
public sealed class Mirror(Db db)
{
    public const string TmpDir = ".syzygy-tmp";
    public const string MarkerFile = ".syzygy-mirror";
    sealed record Entry(string Rel, string? Version, bool IsFolder);

    /// <summary>Local-folder convenience overload.</summary>
    public async Task<string> RunAsync(string accountId, string target, ICloudDrive drive, CancellationToken ct, bool confirmed = false, ProgressReporter? progress = null)
    {
        await using var t = new LocalTarget(target);
        return await RunAsync(accountId, t, drive, ct, confirmed, progress);
    }

    /// <summary>Returns a status line. <paramref name="confirmed"/> (Run now) allows a mass delete. Throws on failure; the cursor is then left untouched so the next run retries.</summary>
    public async Task<string> RunAsync(string accountId, IMirrorTarget target, ICloudDrive drive, CancellationToken ct, bool confirmed = false, ProgressReporter? progress = null)
    {
        await target.PrepareAsync(accountId, ct);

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
        Task DeleteLocal(string rel) => target.DeleteAsync(rel, ct);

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
            await target.WriteFileAsync(dest,
                async c =>
                {
                    progress?.BeginFile(u.Name);
                    if (u.IsNativeDoc) return new MemoryStream(Encoding.UTF8.GetBytes($"[InternetShortcut]\r\nURL={u.WebUrl}\r\n"));
                    var s = await drive.DownloadAsync(u.Id, 0, null, c);
                    return progress is null ? s : new CountingStream(s, progress.AddBytes);
                },
                u.Modified, ct);
            progress?.FileDone();
        }

        var deletedIds = cs.DeletedIds.ToHashSet();
        var upserted = cs.Upserts.Select(u => u.Id).ToHashSet();
        if (cs.FullResync && items.Count > 0 && upserted.All(i => i == rootId))
            return "Refused: cloud returned an empty listing";
        var gone = items.Keys.Where(k => deletedIds.Contains(k) || cs.FullResync && !upserted.Contains(k)).ToHashSet();
        foreach (var k in gone.ToList()) if (items[k].IsFolder) gone.UnionWith(Descendants(items[k].Rel));
        if (!confirmed && items.Count >= 100 && gone.Count * 2 > items.Count)
            return $"Refused: would delete {gone.Count} of {items.Count} items \u2014 click Run now to confirm";

        if (progress is not null)
        {
            // Estimate of what the loop below will transfer (it also re-copies files missing from the target, which this cannot know yet).
            long nFiles = 0, nBytes = 0;
            foreach (var u in cs.Upserts)
            {
                if (u.IsFolder || u.Id == rootId) continue;
                if (!(u.ParentId is null || u.ParentId == rootId || items.ContainsKey(u.ParentId) || upserted.Contains(u.ParentId))) continue;
                if (items.TryGetValue(u.Id, out var o) && u.Version is not null && u.Version == o.Version) continue;
                nFiles++;
                if (!u.IsNativeDoc) nBytes += u.Size;
            }
            progress.Plan(target.CopyVerb == "uploaded" ? "Uploading" : "Copying", nFiles, nBytes, gone.Count);
        }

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
                    await DeleteLocal(old.Rel);
                    foreach (var d in Descendants(old.Rel)) items.Remove(d);
                    items.Remove(u.Id);
                    old = null;
                }

                var rel = Unique(parentRel, Clean(u.IsNativeDoc && !u.IsFolder ? u.Name + ".url" : u.Name), u.IsFolder, u.Id, deletedIds);
                var dest = rel;

                if (old is not null && old.Rel != rel)
                {
                    await target.EnsureDirAsync(ParentOf(rel), false, ct);
                    await target.MoveAsync(old.Rel, rel, u.IsFolder, ct);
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
                    await target.EnsureDirAsync(dest, true, ct);
                }
                else if (old is null || u.Version is null || u.Version != old.Version || !await target.FileExistsAsync(dest, ct))
                {
                    await Download(u, dest);
                    downloaded++;
                    bytes += u.IsNativeDoc ? 0 : u.Size;
                }

                items[u.Id] = new Entry(rel, u.Version, u.IsFolder);
                byPath[rel] = u.Id;
            }

            if (gone.Count > 0) progress?.Phase("Deleting");
            foreach (var id in cs.DeletedIds)
            {
                if (!items.TryGetValue(id, out var e)) continue;
                items.Remove(id);
                // If another item already took over this path, leave the disk alone.
                if (byPath.TryGetValue(e.Rel, out var owner) && owner != id) continue;
                byPath.Remove(e.Rel);
                await DeleteLocal(e.Rel);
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
                deleted += await Sweep(target, "", byPath, ct);
            }
        }
        finally { try { await target.CleanupAsync(); } catch { } }

        progress?.Phase("Finishing");
        db.Transaction(Persist(accountId, items, cs.Cursor));
        var size = bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0} GB" : $"{bytes / 1e6:0.0} MB";
        return $"OK \u2014 {downloaded} {target.CopyVerb}, {deleted} deleted, {size}";
    }

    IEnumerable<(string, (string, object?)[])> Persist(string accountId, Dictionary<string, Entry> items, string cursor)
    {
        yield return ("DELETE FROM mirror_items WHERE account_id=$a", [("$a", accountId)]);
        foreach (var (id, e) in items)
            yield return ("INSERT INTO mirror_items(account_id, cloud_id, rel_path, version, is_folder) VALUES($a,$c,$r,$v,$f)",
                [("$a", accountId), ("$c", id), ("$r", e.Rel), ("$v", e.Version), ("$f", e.IsFolder ? 1 : 0)]);
        yield return ("UPDATE mirror_jobs SET cursor=$c WHERE account_id=$a", [("$c", cursor), ("$a", accountId)]);
    }

    static string ParentOf(string rel) { var i = rel.LastIndexOf('/'); return i < 0 ? "" : rel[..i]; }

    // Deletes everything on the target that is not an expected path; returns how many top-level entries were removed.
    static async Task<int> Sweep(IMirrorTarget t, string rel, Dictionary<string, string> expected, CancellationToken ct)
    {
        var removed = 0;
        foreach (var e in await t.ListAsync(rel, ct))
        {
            var childRel = (rel == "" ? "" : rel + "/") + e.Name;
            if (rel == "" && childRel is TmpDir or MarkerFile) continue;
            if (!expected.ContainsKey(childRel)) { await t.RemoveStrayAsync(childRel, e, ct); removed++; }
            else if (e.IsDir && !e.IsLink) removed += await Sweep(t, childRel, expected, ct);
        }
        return removed;
    }

    static bool Reserved(string name) =>
        name.Equals(TmpDir, StringComparison.OrdinalIgnoreCase) || name.Equals(MarkerFile, StringComparison.OrdinalIgnoreCase);

    /// <summary>Makes a cloud name safe as one path segment on Linux and Windows/SMB.</summary>
    public static string Clean(string name)
    {
        var s = new string(name.Select(c => c < 32 || "/\\<>:\"|?*".Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        return s.Length == 0 ? "_" : s;
    }
}
