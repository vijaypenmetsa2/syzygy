using System.Net;
using System.Text.Json;

namespace Syzygy.Core;

public sealed class OneDriveDrive(IAccessTokenSource tokens, HttpClient http) : ICloudDrive
{
    const string Base = "https://graph.microsoft.com/v1.0/me/drive";
    const long SimpleMax = 4 * 1024 * 1024;
    const long ChunkSize = 10 * 1024 * 1024; // multiple of 320 KiB

    readonly ApiClient api = new(http, tokens);

    public ProviderKind Kind => ProviderKind.OneDrive;

    static string Esc(string s) => Uri.EscapeDataString(s);

    // Version is cTag (content tag) for files; folders only have eTag.
    static CloudItem Parse(JsonElement e)
    {
        bool folder = e.TryGetProperty("folder", out _);
        string? parent = e.TryGetProperty("root", out _) ? null
            : e.TryGetProperty("parentReference", out var p) ? DriveUtil.Str(p, "id") : null;
        return new(e.GetProperty("id").GetString()!, parent, DriveUtil.Str(e, "name") ?? "", folder,
            DriveUtil.Long(e, "size"), DriveUtil.Date(e, "createdDateTime"), DriveUtil.Date(e, "lastModifiedDateTime"),
            DriveUtil.Str(e, folder ? "eTag" : "cTag"));
    }

    public async Task<CloudItem> GetRootAsync(CancellationToken ct) => Parse(await api.GetJsonAsync($"{Base}/root", ct));

    public Task<ChangeSet> GetChangesAsync(string? cursor, CancellationToken ct) => GetChangesAsync(cursor, null, ct);

    /// <param name="onPage">Called after each page with the number of changes received so far.</param>
    public async Task<ChangeSet> GetChangesAsync(string? cursor, Action<int>? onPage, CancellationToken ct)
    {
        try { return await DeltaAsync(cursor ?? $"{Base}/root/delta", cursor is null, onPage, ct); }
        catch (HttpRequestException ex) when (cursor is not null && ex.StatusCode == HttpStatusCode.Gone)
        {
            return await DeltaAsync($"{Base}/root/delta", true, onPage, ct);
        }
    }

    async Task<ChangeSet> DeltaAsync(string url, bool full, Action<int>? onPage, CancellationToken ct)
    {
        var upserts = new Dictionary<string, CloudItem>();
        var deleted = new HashSet<string>();
        string? next = url, delta = null;
        while (next != null)
        {
            var page = await api.GetJsonAsync(next, ct);
            foreach (var e in page.GetProperty("value").EnumerateArray())
            {
                // The last appearance of an id wins, whether upsert or delete.
                if (e.TryGetProperty("deleted", out _))
                {
                    var id = e.GetProperty("id").GetString()!;
                    upserts.Remove(id);
                    deleted.Add(id);
                }
                else if (!e.TryGetProperty("root", out _))
                {
                    var item = Parse(e);
                    deleted.Remove(item.Id);
                    upserts[item.Id] = item;
                }
            }
            onPage?.Invoke(upserts.Count + deleted.Count);
            next = DriveUtil.Str(page, "@odata.nextLink");
            delta = DriveUtil.Str(page, "@odata.deltaLink") ?? delta;
        }
        return new(DriveUtil.ParentsFirst([.. upserts.Values]), [.. deleted], delta ?? throw new InvalidDataException("Graph delta returned no deltaLink"), full);
    }

    public async Task<string> GetLatestCursorAsync(CancellationToken ct)
    {
        var page = await api.GetJsonAsync($"{Base}/root/delta?token=latest", ct);
        return DriveUtil.Str(page, "@odata.deltaLink") ?? throw new InvalidDataException("Graph delta?token=latest returned no deltaLink");
    }

    public async Task<IReadOnlyList<CloudItem>> ListChildrenAsync(string folderId, CancellationToken ct)
    {
        var items = new List<CloudItem>();
        string? next = $"{Base}/items/{Esc(folderId)}/children?$top=999";
        while (next != null)
        {
            var page = await api.GetJsonAsync(next, ct);
            items.AddRange(page.GetProperty("value").EnumerateArray().Select(Parse));
            next = DriveUtil.Str(page, "@odata.nextLink");
        }
        return items;
    }

    public async Task<Stream> DownloadAsync(string id, long offset, long? length, CancellationToken ct)
    {
        var resp = await api.SendAsync(() =>
        {
            var r = new HttpRequestMessage(HttpMethod.Get, $"{Base}/items/{Esc(id)}/content");
            ApiClient.SetRange(r, offset, length);
            return r;
        }, ct);
        await ApiClient.EnsureSuccessAsync(resp, ct);
        return await resp.Content.ReadAsStreamAsync(ct);
    }

    public async Task<CloudItem> UploadAsync(string parentId, string name, Stream content, long length, string? existingId, string? ifMatch, CancellationToken ct)
    {
        if (existingId != null && ifMatch != null)
        {
            // shortcut: check-then-upload leaves a small race; Graph's If-Match wants the eTag but we store the cTag.
            var current = Parse(await api.GetJsonAsync($"{Base}/items/{Esc(existingId)}", ct));
            if (current.Version != ifMatch) throw new CloudConflictException(existingId);
        }
        var target = existingId != null ? $"{Base}/items/{Esc(existingId)}" : $"{Base}/items/{Esc(parentId)}:/{Esc(name)}:";
        try
        {
            if (length <= SimpleMax)
            {
                var data = await DriveUtil.ReadChunkAsync(content, length, ct);
                var url = target + "/content" + (existingId is null ? "?@microsoft.graph.conflictBehavior=fail" : "");
                return Parse(await api.SendJsonAsync(() => new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent(data) }, ct));
            }
            var session = await api.SendJsonAsync(() => ApiClient.Json(HttpMethod.Post, target + "/createUploadSession",
                new { item = new Dictionary<string, string> { ["@microsoft.graph.conflictBehavior"] = existingId is null ? "fail" : "replace" } }), ct);
            var uploadUrl = session.GetProperty("uploadUrl").GetString()!;
            JsonElement last = default;
            for (long pos = 0; pos < length; pos += ChunkSize)
            {
                long start = pos, n = Math.Min(ChunkSize, length - pos);
                var buf = await DriveUtil.ReadChunkAsync(content, n, ct);
                // The pre-authenticated upload URL must not receive our bearer token.
                last = await api.SendJsonAsync(() =>
                {
                    var r = new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = new ByteArrayContent(buf) };
                    r.Content.Headers.ContentRange = new(start, start + n - 1, length);
                    return r;
                }, ct, auth: false);
            }
            return Parse(last);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict && existingId is null)
        {
            throw new IOException($"'{name}' already exists in the target OneDrive folder", ex);
        }
    }

    public async Task<CloudItem> CreateFolderAsync(string parentId, string name, CancellationToken ct)
    {
        try
        {
            return Parse(await api.SendJsonAsync(() => ApiClient.Json(HttpMethod.Post, $"{Base}/items/{Esc(parentId)}/children",
                new Dictionary<string, object> { ["name"] = name, ["folder"] = new { }, ["@microsoft.graph.conflictBehavior"] = "fail" }), ct));
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            throw new IOException($"'{name}' already exists in the target OneDrive folder", ex);
        }
    }

    public async Task<CloudItem> MoveAsync(string id, string? newParentId, string? newName, CancellationToken ct)
    {
        var body = new Dictionary<string, object>();
        if (newName != null) body["name"] = newName;
        if (newParentId != null) body["parentReference"] = new { id = newParentId };
        return Parse(await api.SendJsonAsync(() => ApiClient.Json(HttpMethod.Patch, $"{Base}/items/{Esc(id)}", body), ct));
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        using var resp = await api.SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, $"{Base}/items/{Esc(id)}"), ct);
        await ApiClient.EnsureSuccessAsync(resp, ct);
    }
}
