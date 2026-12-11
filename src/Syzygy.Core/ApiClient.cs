using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Syzygy.Core;

// Shared by both drives: bearer auth, one forced-refresh retry on 401, backoff on 429/5xx.
internal sealed class ApiClient(HttpClient http, IAccessTokenSource tokens)
{
    const int MaxAttempts = 5;

    // Applies until response headers arrive; body streaming (downloads) is never timed.
    internal TimeSpan HeaderTimeout { get; set; } = TimeSpan.FromSeconds(60);

    internal const int MaxErrorBody = 2048;
    internal const long MaxJsonBytes = 64 * 1024 * 1024;

    // The bearer token only ever goes to the providers' API hosts (cursors and links come from responses/disk, so they are untrusted).
    // Redirects stay on: HttpClient drops the Authorization header when following one, which the pre-authenticated download URLs rely on.
    internal static bool IsTrustedHost([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Uri? u) =>
        u is { IsAbsoluteUri: true, Scheme: "https" } && (u.IdnHost == "graph.microsoft.com" || u.IdnHost.EndsWith(".googleapis.com", StringComparison.Ordinal));

    // build() runs once per attempt so request bodies can be re-created.
    public async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct, bool auth = true)
    {
        bool force = false, refreshed = false;
        for (int attempt = 1; ; attempt++)
        {
            var req = build();
            if (auth)
            {
                if (!IsTrustedHost(req.RequestUri)) throw new InvalidOperationException($"Refusing to send credentials to untrusted host '{req.RequestUri?.Host}'");
                req.Headers.Authorization = new("Bearer", await tokens.GetAccessTokenAsync(force, ct));
                force = false;
            }
            HttpResponseMessage resp;
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(HeaderTimeout);
                resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);
                attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested && attempt < MaxAttempts)
            {
                // Network blip or header timeout (our own cancel, not the caller's): back off and retry.
                await Task.Delay(TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt - 1)), ct);
                continue;
            }
            if (resp.StatusCode == HttpStatusCode.Unauthorized && auth && !refreshed)
            {
                refreshed = force = true;
                resp.Dispose();
                continue;
            }
            int code = (int)resp.StatusCode;
            if ((code == 429 || code is 500 or 502 or 503 or 504) && attempt < MaxAttempts)
            {
                var wait = resp.Headers.RetryAfter?.Delta
                    ?? (resp.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow)
                    ?? TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt - 1));
                resp.Dispose();
                await Task.Delay(wait < TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Min(wait.Ticks, TimeSpan.FromMinutes(1).Ticks)), ct);
                continue;
            }
            return resp;
        }
    }

    public async Task<JsonElement> SendJsonAsync(Func<HttpRequestMessage> build, CancellationToken ct, bool auth = true)
    {
        using var resp = await SendAsync(build, ct, auth);
        await EnsureSuccessAsync(resp, ct);
        return await ReadJsonAsync(resp, ct);
    }

    public Task<JsonElement> GetJsonAsync(string url, CancellationToken ct) =>
        SendJsonAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var body = new LimitedStream(await resp.Content.ReadAsStreamAsync(ct), MaxJsonBytes);
        using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        return doc.RootElement.Clone();
    }

    /// <summary>First <see cref="MaxErrorBody"/> bytes of the body as text.</summary>
    public static async Task<string> ReadErrorBodyAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        var buf = new byte[MaxErrorBody];
        int n = 0, r;
        while (n < buf.Length && (r = await s.ReadAsync(buf.AsMemory(n), ct)) > 0) n += r;
        return Encoding.UTF8.GetString(buf, 0, n);
    }

    public static async Task EnsureSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        var body = await ReadErrorBodyAsync(resp, ct);
        throw new HttpRequestException($"{(int)resp.StatusCode} {resp.RequestMessage?.Method} {resp.RequestMessage?.RequestUri?.AbsolutePath}: {body}", null, resp.StatusCode);
    }

    public static HttpRequestMessage Json(HttpMethod method, string url, object body) =>
        new(method, url) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    public static void SetRange(HttpRequestMessage req, long offset, long? length)
    {
        if (offset > 0 || length != null)
            req.Headers.Range = new RangeHeaderValue(offset, length is null ? null : offset + length - 1);
    }
}

/// <summary>Read-only stream that throws once more than <c>limit</c> bytes have been read.</summary>
internal sealed class LimitedStream(Stream inner, long limit) : Stream
{
    long _read;
    int Count(int n) => (_read += n) > limit ? throw new InvalidDataException($"Response larger than {limit} bytes") : n;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Count(await inner.ReadAsync(buffer, ct));
    public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}

internal static class DriveUtil
{
    public static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Google sends size as a string, Graph as a number.
    public static long Long(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) ? 0
        : v.ValueKind == JsonValueKind.Number ? v.GetInt64()
        : long.TryParse(v.GetString(), out var n) ? n : 0;

    public static DateTimeOffset Date(JsonElement e, string name) =>
        DateTimeOffset.TryParse(Str(e, name), out var d) ? d : default;

    public static async Task<byte[]> ReadChunkAsync(Stream s, long count, CancellationToken ct)
    {
        var buf = new byte[count];
        await s.ReadExactlyAsync(buf, ct);
        return buf;
    }

    // Items whose parent is not in the batch come first, then breadth-first down the tree.
    public static List<CloudItem> ParentsFirst(List<CloudItem> items)
    {
        // Delta can repeat an id across pages; the last occurrence is the latest state.
        var byId = new Dictionary<string, CloudItem>();
        foreach (var i in items) byId[i.Id] = i;
        var byParent = byId.Values.Where(i => i.ParentId != null && byId.ContainsKey(i.ParentId)).ToLookup(i => i.ParentId!);
        var result = byId.Values.Where(i => i.ParentId == null || !byId.ContainsKey(i.ParentId)).ToList();
        var seen = result.Select(i => i.Id).ToHashSet();
        for (int i = 0; i < result.Count; i++)
            foreach (var c in byParent[result[i].Id]) if (seen.Add(c.Id)) result.Add(c);
        return result;
    }
}
