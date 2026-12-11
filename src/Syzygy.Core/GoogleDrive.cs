using System.Net;
using System.Text.Json;

namespace Syzygy.Core;

public sealed class GoogleDrive(IAccessTokenSource tokens, HttpClient http) : ICloudDrive
{
    const string Base = "https://www.googleapis.com/drive/v3";
    const string UploadBase = "https://www.googleapis.com/upload/drive/v3";
    const string FolderMime = "application/vnd.google-apps.folder";
    const string Fields = "id,name,mimeType,parents,size,modifiedTime,createdTime,version,md5Checksum,webViewLink,trashed";
    const long ChunkSize = 8 * 1024 * 1024; // multiple of 256 KiB

    readonly ApiClient api = new(http, tokens);
    string? rootId;

    public ProviderKind Kind => ProviderKind.GoogleDrive;

    static string Esc(string s) => Uri.EscapeDataString(s);

    static CloudItem Parse(JsonElement e)
    {
        var mime = DriveUtil.Str(e, "mimeType");
        bool folder = mime == FolderMime;
        bool native = !folder && mime?.StartsWith("application/vnd.google-apps.") == true;
        var parent = e.TryGetProperty("parents", out var ps) && ps.GetArrayLength() > 0 ? ps[0].GetString() : null;
        return new(e.GetProperty("id").GetString()!, parent, DriveUtil.Str(e, "name") ?? "", folder,
            native ? 0 : DriveUtil.Long(e, "size"), DriveUtil.Date(e, "createdTime"), DriveUtil.Date(e, "modifiedTime"),
            DriveUtil.Str(e, "version"), native, DriveUtil.Str(e, "webViewLink"));
    }

    public async Task<CloudItem> GetRootAsync(CancellationToken ct)
    {
        var root = Parse(await api.GetJsonAsync($"{Base}/files/root?fields={Fields}", ct));
        rootId = root.Id;
        return root with { ParentId = null };
    }

    public Task<ChangeSet> GetChangesAsync(string? cursor, CancellationToken ct) => GetChangesAsync(cursor, null, ct);

    /// <param name="onPage">Called after each page with the number of changes received so far.</param>
    public async Task<ChangeSet> GetChangesAsync(string? cursor, Action<int>? onPage, CancellationToken ct)
    {
        var upserts = new Dictionary<string, CloudItem>();
        var deleted = new HashSet<string>();
        string newCursor;
        if (cursor is null)
        {
            // Token first: changes made while we list are then replayed rather than lost.
            newCursor = DriveUtil.Str(await api.GetJsonAsync($"{Base}/changes/startPageToken", ct), "startPageToken")!;
            string? page = null;
            do
            {
                var res = await api.GetJsonAsync($"{Base}/files?q={Esc("trashed=false")}&pageSize=1000&fields={Esc($"nextPageToken,files({Fields})")}"
                    + (page is null ? "" : $"&pageToken={Esc(page)}"), ct);
                foreach (var f in res.GetProperty("files").EnumerateArray().Select(Parse)) upserts[f.Id] = f;
                onPage?.Invoke(upserts.Count);
                page = DriveUtil.Str(res, "nextPageToken");
            } while (page != null);
        }
        else
        {
            var root = rootId ?? (await GetRootAsync(ct)).Id;
            string? page = cursor;
            newCursor = cursor;
            while (page != null)
            {
                var res = await api.GetJsonAsync($"{Base}/changes?pageToken={Esc(page)}&includeRemoved=true&restrictToMyDrive=true&pageSize=1000"
                    + $"&fields={Esc($"nextPageToken,newStartPageToken,changes(fileId,removed,file({Fields}))")}", ct);
                foreach (var c in res.GetProperty("changes").EnumerateArray())
                {
                    var id = c.GetProperty("fileId").GetString()!;
                    if (id == root) continue;
                    if (c.TryGetProperty("removed", out var rm) && rm.GetBoolean()
                        || !c.TryGetProperty("file", out var f)
                        || f.TryGetProperty("trashed", out var t) && t.GetBoolean())
                    {
                        upserts.Remove(id);
                        deleted.Add(id);
                    }
                    else
                    {
                        var item = Parse(f);
                        deleted.Remove(id);
                        upserts[id] = item;
                    }
                }
                onPage?.Invoke(upserts.Count + deleted.Count);
                newCursor = DriveUtil.Str(res, "newStartPageToken") ?? newCursor;
                page = DriveUtil.Str(res, "nextPageToken");
            }
        }
        // "Shared with me" files have no parent in My Drive; they are not part of the tree.
        var list = upserts.Values.Where(i => i.ParentId is not null).ToList();
        return new(DriveUtil.ParentsFirst(list), [.. deleted], newCursor, cursor is null);
    }

    public async Task<string> GetLatestCursorAsync(CancellationToken ct) =>
        DriveUtil.Str(await api.GetJsonAsync($"{Base}/changes/startPageToken", ct), "startPageToken")!;

    public async Task<IReadOnlyList<CloudItem>> ListChildrenAsync(string folderId, CancellationToken ct)
    {
        var items = new List<CloudItem>();
        string? page = null;
        do
        {
            var res = await api.GetJsonAsync($"{Base}/files?q={Esc($"'{folderId.Replace("\\", "\\\\").Replace("'", "\\'")}' in parents and trashed=false")}&pageSize=1000"
                + $"&fields={Esc($"nextPageToken,files({Fields})")}" + (page is null ? "" : $"&pageToken={Esc(page)}"), ct);
            items.AddRange(res.GetProperty("files").EnumerateArray().Select(Parse));
            page = DriveUtil.Str(res, "nextPageToken");
        } while (page != null);
        return items;
    }

    public async Task<Stream> DownloadAsync(string id, long offset, long? length, CancellationToken ct)
    {
        var resp = await api.SendAsync(() =>
        {
            var r = new HttpRequestMessage(HttpMethod.Get, $"{Base}/files/{Esc(id)}?alt=media");
            ApiClient.SetRange(r, offset, length);
            return r;
        }, ct);
        if (resp.StatusCode == HttpStatusCode.Forbidden && (await ApiClient.ReadErrorBodyAsync(resp, ct)).Contains("fileNotDownloadable"))
        {
            resp.Dispose();
            throw new InvalidOperationException($"Google native doc {id} has no downloadable bytes");
        }
        await ApiClient.EnsureSuccessAsync(resp, ct);
        return await resp.Content.ReadAsStreamAsync(ct);
    }

    public async Task<CloudItem> UploadAsync(string parentId, string name, Stream content, long length, string? existingId, string? ifMatch, CancellationToken ct)
    {
        if (existingId != null && ifMatch != null)
        {
            // shortcut: Drive has no If-Match on media upload, so check-then-upload leaves a small race.
            var current = await api.GetJsonAsync($"{Base}/files/{Esc(existingId)}?fields=version", ct);
            if (DriveUtil.Str(current, "version") != ifMatch) throw new CloudConflictException(existingId);
        }
        using var init = await api.SendAsync(() =>
        {
            var r = existingId is null
                ? ApiClient.Json(HttpMethod.Post, $"{UploadBase}/files?uploadType=resumable&fields={Esc(Fields)}", new { name, parents = new[] { parentId } })
                : ApiClient.Json(HttpMethod.Patch, $"{UploadBase}/files/{Esc(existingId)}?uploadType=resumable&fields={Esc(Fields)}", new { });
            r.Headers.TryAddWithoutValidation("X-Upload-Content-Length", length.ToString());
            return r;
        }, ct);
        await ApiClient.EnsureSuccessAsync(init, ct);
        var session = init.Headers.Location;
        // The session URL authenticates itself, so chunks go without our token; it must still point at Google.
        if (!ApiClient.IsTrustedHost(session)) throw new InvalidDataException("Google returned an upload session URL outside googleapis.com");

        for (long pos = 0; ;)
        {
            long start = pos, n = Math.Min(ChunkSize, length - pos);
            var buf = await DriveUtil.ReadChunkAsync(content, n, ct);
            using var resp = await api.SendAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ByteArrayContent(buf) };
                r.Content.Headers.ContentRange = n == 0 ? new(length) : new(start, start + n - 1, length);
                return r;
            }, ct, auth: false);
            pos += n;
            if (resp.StatusCode == (HttpStatusCode)308 && pos < length) continue; // chunk accepted, more to send
            await ApiClient.EnsureSuccessAsync(resp, ct);
            return Parse(await ApiClient.ReadJsonAsync(resp, ct));
        }
    }

    public async Task<CloudItem> CreateFolderAsync(string parentId, string name, CancellationToken ct) =>
        Parse(await api.SendJsonAsync(() => ApiClient.Json(HttpMethod.Post, $"{Base}/files?fields={Esc(Fields)}",
            new { name, mimeType = FolderMime, parents = new[] { parentId } }), ct));

    public async Task<CloudItem> MoveAsync(string id, string? newParentId, string? newName, CancellationToken ct)
    {
        var url = $"{Base}/files/{Esc(id)}?fields={Esc(Fields)}";
        if (newParentId != null)
        {
            var old = await api.GetJsonAsync($"{Base}/files/{Esc(id)}?fields=parents", ct);
            var oldParents = old.TryGetProperty("parents", out var ps) ? string.Join(",", ps.EnumerateArray().Select(p => p.GetString())) : "";
            url += $"&addParents={Esc(newParentId)}&removeParents={Esc(oldParents)}";
        }
        var body = new Dictionary<string, object>();
        if (newName != null) body["name"] = newName;
        return Parse(await api.SendJsonAsync(() => ApiClient.Json(HttpMethod.Patch, url, body), ct));
    }

    public async Task DeleteAsync(string id, CancellationToken ct) =>
        await api.SendJsonAsync(() => ApiClient.Json(HttpMethod.Patch, $"{Base}/files/{Esc(id)}?fields=id", new { trashed = true }), ct);
}
