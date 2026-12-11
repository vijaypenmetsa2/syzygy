using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Syzygy.Core;

namespace Syzygy.Core.Tests;

sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<string> Requests { get; } = [];
    public List<string?> Auth { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add($"{request.Method} {request.RequestUri}");
        Auth.Add(request.Headers.Authorization?.Parameter);
        return Task.FromResult(respond(request));
    }
}

sealed class FakeTokens : IAccessTokenSource
{
    public int Forced;
    public Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        if (forceRefresh) Forced++;
        return Task.FromResult(forceRefresh ? "new" : "old");
    }
}

public class DriveTests
{
    static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    static (T drive, FakeHandler handler, FakeTokens tokens) Make<T>(Func<HttpRequestMessage, HttpResponseMessage> respond, Func<IAccessTokenSource, HttpClient, T> ctor)
    {
        var h = new FakeHandler(respond);
        var t = new FakeTokens();
        return (ctor(t, new HttpClient(h)), h, t);
    }

    static (OneDriveDrive, FakeHandler, FakeTokens) OneDrive(Func<HttpRequestMessage, HttpResponseMessage> r) => Make(r, (t, h) => new OneDriveDrive(t, h));
    static (GoogleDrive, FakeHandler, FakeTokens) Google(Func<HttpRequestMessage, HttpResponseMessage> r) => Make(r, (t, h) => new GoogleDrive(t, h));

    [Fact]
    public async Task OneDrive_delta_pages_deleted_root_and_ordering()
    {
        var (drive, _, _) = OneDrive(r => r.RequestUri!.ToString().EndsWith("/root/delta")
            ? Json("""
                {"value":[
                  {"id":"root","name":"root","root":{},"folder":{},"eTag":"r"},
                  {"id":"file1","name":"a.txt","size":12,"cTag":"c1","eTag":"e1","parentReference":{"id":"dir1"},"file":{}}],
                 "@odata.nextLink":"https://graph.microsoft.com/v1.0/next2"}
                """)
            : Json("""
                {"value":[
                  {"id":"dir1","name":"d","folder":{},"eTag":"fe","parentReference":{"id":"root"}},
                  {"id":"gone","deleted":{}}],
                 "@odata.deltaLink":"https://graph.microsoft.com/v1.0/delta-token"}
                """));

        var cs = await drive.GetChangesAsync(null, default);

        Assert.Equal(["dir1", "file1"], cs.Upserts.Select(i => i.Id));
        Assert.Equal("c1", cs.Upserts[1].Version);
        Assert.Equal("fe", cs.Upserts[0].Version);
        Assert.Equal(["gone"], cs.DeletedIds);
        Assert.Equal("https://graph.microsoft.com/v1.0/delta-token", cs.Cursor);
        Assert.True(cs.FullResync);
    }

    [Fact]
    public async Task OneDrive_410_triggers_full_resync()
    {
        var (drive, handler, _) = OneDrive(r => r.RequestUri!.ToString().Contains("old-cursor")
            ? Json("{}", HttpStatusCode.Gone)
            : Json("""{"value":[],"@odata.deltaLink":"d2"}"""));

        var cs = await drive.GetChangesAsync("https://graph.microsoft.com/v1.0/old-cursor", default);

        Assert.True(cs.FullResync);
        Assert.Equal("d2", cs.Cursor);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Google_changes_removed_trashed_native_doc_and_ordering()
    {
        var (drive, _, _) = Google(r =>
        {
            var u = r.RequestUri!.AbsolutePath;
            if (u.EndsWith("/files/root")) return Json("""{"id":"ROOT","name":"My Drive","mimeType":"application/vnd.google-apps.folder"}""");
            return Json("""
                {"newStartPageToken":"t2","changes":[
                  {"fileId":"f1","file":{"id":"f1","name":"x.bin","mimeType":"application/octet-stream","parents":["d1","other"],"size":"42","version":"7"}},
                  {"fileId":"doc","file":{"id":"doc","name":"Notes","mimeType":"application/vnd.google-apps.document","parents":["ROOT"],"version":"3","webViewLink":"https://docs/x"}},
                  {"fileId":"d1","file":{"id":"d1","name":"dir","mimeType":"application/vnd.google-apps.folder","parents":["ROOT"],"version":"2"}},
                  {"fileId":"rm","removed":true},
                  {"fileId":"tr","file":{"id":"tr","trashed":true,"mimeType":"text/plain"}},
                  {"fileId":"ROOT","file":{"id":"ROOT","mimeType":"application/vnd.google-apps.folder"}}]}
                """);
        });

        var cs = await drive.GetChangesAsync("t1", default);

        Assert.Equal(["doc", "d1", "f1"], cs.Upserts.Select(i => i.Id));
        var f1 = cs.Upserts[2];
        Assert.Equal("d1", f1.ParentId);
        Assert.Equal(42, f1.Size);
        Assert.Equal("7", f1.Version);
        var doc = cs.Upserts[0];
        Assert.True(doc.IsNativeDoc);
        Assert.Equal(0, doc.Size);
        Assert.Equal("https://docs/x", doc.WebUrl);
        Assert.Equal(["rm", "tr"], cs.DeletedIds);
        Assert.Equal("t2", cs.Cursor);
        Assert.False(cs.FullResync);
    }

    [Fact]
    public async Task Google_full_listing_takes_start_token_before_listing()
    {
        var (drive, handler, _) = Google(r => r.RequestUri!.AbsolutePath.EndsWith("startPageToken")
            ? Json("""{"startPageToken":"s1"}""")
            : Json("""{"files":[{"id":"a","name":"a","mimeType":"text/plain","parents":["R"]}]}"""));

        var cs = await drive.GetChangesAsync(null, default);

        Assert.Contains("startPageToken", handler.Requests[0]);
        Assert.Equal("s1", cs.Cursor);
        Assert.True(cs.FullResync);
        Assert.Single(cs.Upserts);
    }

    [Fact]
    public async Task Unauthorized_forces_token_refresh_and_retries_once()
    {
        var (drive, handler, tokens) = OneDrive(r => r.Headers.Authorization?.Parameter == "old"
            ? Json("{}", HttpStatusCode.Unauthorized)
            : Json("""{"id":"root","name":"root","root":{},"folder":{}}"""));

        var root = await drive.GetRootAsync(default);

        Assert.Equal("root", root.Id);
        Assert.Equal(1, tokens.Forced);
        Assert.Equal(["old", "new"], handler.Auth);
    }

    [Fact]
    public async Task TooManyRequests_is_retried()
    {
        int calls = 0;
        var (drive, _, _) = OneDrive(r =>
        {
            if (calls++ == 0)
            {
                var resp = Json("{}", (HttpStatusCode)429);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return resp;
            }
            return Json("""{"id":"root","name":"root","root":{},"folder":{}}""");
        });

        await drive.GetRootAsync(default);

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task OneDrive_upload_with_stale_ifMatch_conflicts_without_uploading()
    {
        var (drive, handler, _) = OneDrive(r => Json("""{"id":"i","name":"a","cTag":"current","parentReference":{"id":"p"}}"""));

        await Assert.ThrowsAsync<CloudConflictException>(() =>
            drive.UploadAsync("p", "a", new MemoryStream([1]), 1, "i", "stale", default));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Google_upload_with_stale_ifMatch_conflicts_without_uploading()
    {
        var (drive, handler, _) = Google(r => Json("""{"version":"9"}"""));

        await Assert.ThrowsAsync<CloudConflictException>(() =>
            drive.UploadAsync("p", "a", new MemoryStream([1]), 1, "i", "8", default));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task OneDrive_small_upload_puts_content_and_name_conflict_maps_to_IOException()
    {
        var (drive, handler, _) = OneDrive(r => Json("{}", HttpStatusCode.Conflict));

        await Assert.ThrowsAsync<IOException>(() =>
            drive.UploadAsync("p!1", "my file.txt", new MemoryStream([1, 2]), 2, null, null, default));

        Assert.Contains("p%211:/my file.txt:/content?@microsoft.graph.conflictBehavior=fail", handler.Requests[0]);
    }

    [Fact]
    public async Task OneDrive_latest_cursor_and_children_paging()
    {
        var (drive, handler, _) = OneDrive(r => r.RequestUri!.ToString() switch
        {
            var u when u.Contains("token=latest") => Json("""{"value":[],"@odata.deltaLink":"https://graph/latest"}"""),
            var u when u.Contains("page2") => Json("""{"value":[{"id":"b","name":"b","size":1,"cTag":"cb","parentReference":{"id":"d!1"},"file":{}}]}"""),
            _ => Json("""{"value":[{"id":"a","name":"a","folder":{},"eTag":"ea","parentReference":{"id":"d!1"}}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/page2"}"""),
        });

        Assert.Equal("https://graph/latest", await drive.GetLatestCursorAsync(default));
        var kids = await drive.ListChildrenAsync("d!1", default);

        Assert.Equal(["a", "b"], kids.Select(k => k.Id));
        Assert.True(kids[0].IsFolder);
        Assert.Contains("/items/d%211/children?$top=999", handler.Requests[1]);
    }

    [Fact]
    public async Task Google_latest_cursor_and_children_query_is_escaped_and_paged()
    {
        var (drive, handler, _) = Google(r => r.RequestUri!.AbsolutePath.EndsWith("startPageToken")
            ? Json("""{"startPageToken":"s9"}""")
            : r.RequestUri.Query.Contains("pageToken=p2")
                ? Json("""{"files":[{"id":"b","name":"b","mimeType":"text/plain","parents":["f'1"]}]}""")
                : Json("""{"files":[{"id":"a","name":"a","mimeType":"application/vnd.google-apps.folder","parents":["f'1"]}],"nextPageToken":"p2"}"""));

        Assert.Equal("s9", await drive.GetLatestCursorAsync(default));
        var kids = await drive.ListChildrenAsync("f'1", default);

        Assert.Equal(["a", "b"], kids.Select(k => k.Id));
        Assert.Contains("q='f\\'1' in parents and trashed=false", Uri.UnescapeDataString(handler.Requests[1]));
    }

    [Fact]
    public async Task OneDrive_delta_duplicate_ids_across_pages_appear_once_parents_first()
    {
        var (drive, _, _) = OneDrive(r => r.RequestUri!.ToString().EndsWith("/root/delta")
            ? Json("""
                {"value":[
                  {"id":"d","name":"d","folder":{},"eTag":"1","parentReference":{"id":"root"}},
                  {"id":"f","name":"f","size":1,"cTag":"1","parentReference":{"id":"d"},"file":{}},
                  {"id":"x","name":"x","size":1,"cTag":"1","parentReference":{"id":"d"},"file":{}},
                  {"id":"y","deleted":{}}],
                 "@odata.nextLink":"https://graph.microsoft.com/v1.0/p2"}
                """)
            : Json("""
                {"value":[
                  {"id":"d","name":"d","folder":{},"eTag":"2","parentReference":{"id":"root"}},
                  {"id":"f","name":"f","size":2,"cTag":"2","parentReference":{"id":"d"},"file":{}},
                  {"id":"x","deleted":{}},
                  {"id":"y","name":"y","size":1,"cTag":"1","parentReference":{"id":"d"},"file":{}}],
                 "@odata.deltaLink":"dl"}
                """));

        var cs = await drive.GetChangesAsync(null, default);

        Assert.Equal(["d", "f", "y"], cs.Upserts.Select(i => i.Id));
        Assert.Equal("2", cs.Upserts[0].Version);
        Assert.Equal("2", cs.Upserts[1].Version);
        Assert.Equal(["x"], cs.DeletedIds);
    }

    [Fact]
    public void ParentsFirst_survives_duplicates_and_cycles()
    {
        CloudItem I(string id, string? p) => new(id, p, id, true, 0, default, default, "v");
        var list = new List<CloudItem> { I("c", "b"), I("b", "a"), I("a", null), I("b", "a"), I("a", null), I("c", "b"), I("p", "q"), I("q", "p") };

        var result = DriveUtil.ParentsFirst(list).Select(i => i.Id).ToList();

        Assert.Equal(["a", "b", "c"], result);
    }

    [Fact]
    public async Task Stalled_request_times_out_and_is_retried()
    {
        int calls = 0;
        var handler = new StallingHandler(() => calls++ == 0);
        var api = new ApiClient(new HttpClient(handler, false) { Timeout = Timeout.InfiniteTimeSpan }, new FakeTokens()) { HeaderTimeout = TimeSpan.FromMilliseconds(100) };

        using var resp = await api.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, "http://x/"), default, auth: false);

        Assert.Equal(2, calls);
        Assert.True(resp.IsSuccessStatusCode);
    }

    [Theory]
    [InlineData("https://evil.example/")]
    [InlineData("http://graph.microsoft.com/v1.0/me")]
    [InlineData("https://graph.microsoft.com.evil.example/")]
    [InlineData("https://evilgoogleapis.com/")]
    public async Task Auth_request_to_untrusted_host_throws_without_sending(string url)
    {
        var handler = new FakeHandler(_ => Json("{}"));
        var api = new ApiClient(new HttpClient(handler), new FakeTokens());

        await Assert.ThrowsAsync<InvalidOperationException>(() => api.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), default));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task OneDrive_nextLink_to_evil_host_is_refused()
    {
        var (drive, handler, _) = OneDrive(r => Json("""{"value":[],"@odata.nextLink":"https://evil.example/steal"}"""));

        await Assert.ThrowsAsync<InvalidOperationException>(() => drive.ListChildrenAsync("d", default));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Google_chunk_put_carries_no_token_and_foreign_session_url_is_refused()
    {
        var location = "https://www.googleapis.com/upload/session/1";
        var (drive, handler, _) = Google(r => r.Method == HttpMethod.Post
            ? new HttpResponseMessage(HttpStatusCode.OK) { Headers = { Location = new Uri(location) } }
            : Json("""{"id":"n","name":"a","mimeType":"text/plain","parents":["p"]}"""));

        await drive.UploadAsync("p", "a", new MemoryStream([1, 2]), 2, null, null, default);

        Assert.Equal(["old", null], handler.Auth);

        location = "https://evil.example/session";
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.UploadAsync("p", "a", new MemoryStream([1]), 1, null, null, default));
        Assert.Equal(3, handler.Requests.Count); // only the init request was sent
    }

    [Fact]
    public async Task Error_body_is_truncated_and_oversized_json_is_refused()
    {
        var (drive, _, _) = OneDrive(_ => Json(new string('x', 10_000), HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => drive.GetRootAsync(default));
        Assert.True(ex.Message.Length < 2300);

        using var big = new LimitedStream(new MemoryStream(new byte[100]), 50);
        await Assert.ThrowsAsync<InvalidDataException>(() => big.CopyToAsync(Stream.Null));
    }

    sealed class StallingHandler(Func<bool> stall) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (stall()) await Task.Delay(Timeout.Infinite, ct);
            return new(HttpStatusCode.OK);
        }
    }
}
