using Syzygy.Client;

namespace Syzygy.Client.Tests;

public class PureTests
{
    [Theory]
    [InlineData("a<b>c:d\"e/f\\g|h?i*j", "a_b_c_d_e_f_g_h_i_j")]
    [InlineData("report. ", "report")]
    [InlineData("...", "_")]
    [InlineData("", "_")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("COM1.tar.gz", "_COM1.tar.gz")]
    [InlineData("console.txt", "console.txt")]
    [InlineData("tab\there", "tab_here")]
    public void SanitizeName(string input, string expected) => Assert.Equal(expected, Pure.SanitizeName(input));

    [Theory]
    [InlineData("a\u202Etxt.exe", "a_txt.exe")]       // bidi override
    [InlineData("a\u2066b\u2069\u200E\u200F", "a_b___")]
    [InlineData("x\u0085y\u007F", "x_y_")]           // C1 / DEL
    [InlineData("COM\u00B9", "_COM\u00B9")]
    [InlineData("lpt\u00B3.txt", "_lpt\u00B3.txt")]
    [InlineData("CON .txt", "_CON .txt")]
    [InlineData("con.txt.", "_con.txt")]
    public void SanitizeNameStripsControlsAndReservedVariants(string input, string expected) => Assert.Equal(expected, Pure.SanitizeName(input));

    [Fact]
    public void SanitizeNameTruncatesLongNames() => Assert.True(Pure.SanitizeName(new string('x', 400)).Length <= 240);

    [Fact]
    public void SanitizeNameTruncationKeepsSurrogatePairsWhole()
    {
        var s = Pure.SanitizeName(new string('x', 239) + "\U0001F600" + "tail");
        Assert.Equal(239, s.Length);
        Assert.DoesNotContain(s, char.IsSurrogate);
    }

    [Fact]
    public void FileTimeBeforeEpochIsZero()
    {
        Assert.Equal(0, Pure.ToFileTime(default));
        Assert.Equal(0, Pure.ToFileTime(new DateTimeOffset(1600, 12, 31, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).ToFileTime(), Pure.ToFileTime(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("http://localhost:8787", true)]
    [InlineData("http://127.0.0.1:8787", true)]
    [InlineData("http://[::1]:8787", true)]
    [InlineData("http://box.tail1234.ts.net:8787", true)]
    [InlineData("http://100.64.0.1", true)]
    [InlineData("http://100.127.255.254", true)]
    [InlineData("http://100.128.0.1", false)]
    [InlineData("http://100.63.0.1", false)]
    [InlineData("http://[fd7a:115c:a1e0::1]", true)]
    [InlineData("http://[fd7a:115c:a1e1::1]", false)]
    [InlineData("http://my-server:8787", false)]
    [InlineData("http://192.168.1.5", false)]
    [InlineData("http://evil.ts.net.example.com", false)]
    public void ServerUrlClassification(string url, bool safe) => Assert.Equal(safe, Pure.IsSafeServerUrl(new Uri(url)));

    [Theory]
    [InlineData("https://docs.google.com/d/1", "https://docs.google.com/d/1")]
    [InlineData("http://docs.google.com/d/1", "")]
    [InlineData("file:///c:/windows/system32/calc.exe", "")]
    [InlineData("https://x/y\r\nIconFile=c:\\evil.dll", "")]
    [InlineData("not a url", "")]
    public void ShortcutUrlMustBeCleanHttps(string url, string expected) =>
        Assert.Equal($"[InternetShortcut]\r\nURL={expected}\r\n", System.Text.Encoding.UTF8.GetString(Pure.ShortcutContent(url)));

    [Theory]
    [InlineData(@"acct\a.txt", true)]
    [InlineData(@"acct\sub\..\a.txt", false)]
    [InlineData(@"..\x", false)]
    [InlineData(@"C:\Windows\x", false)]
    [InlineData(@"\Windows\x", false)]
    [InlineData(@"acct", false)]
    [InlineData(@"other\a.txt", false)]
    public void PendingOpPathsMustStayInAccountFolder(string rel, bool ok) => Assert.Equal(ok, Pure.IsSafeRel(@"C:\root", "acct", rel));

    [Fact]
    public void IsUnderAnyMatchesWholeFolders()
    {
        Assert.True(Pure.IsUnderAny(@"C:\Users\me\OneDrive\app\x.exe", [null, @"C:\Users\me\OneDrive"]));
        Assert.False(Pure.IsUnderAny(@"C:\Users\me\OneDrive2\x.exe", [@"C:\Users\me\OneDrive"]));
        Assert.False(Pure.IsUnderAny(@"C:\x.exe", [null, ""]));
    }

    [Fact]
    public void PathHasLinkDetectsSymlinkedFileAndFolder()
    {
        var root = Directory.CreateTempSubdirectory("syzygy-links").FullName;
        try
        {
            var outside = Directory.CreateTempSubdirectory("syzygy-outside").FullName;
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "x");
            Directory.CreateDirectory(Path.Combine(root, "real"));
            File.WriteAllText(Path.Combine(root, "real", "a.txt"), "x");
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(root, "dirlink"), outside);
                File.CreateSymbolicLink(Path.Combine(root, "filelink.txt"), Path.Combine(outside, "secret.txt"));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return; } // symlinks not permitted here

            Assert.False(Pure.PathHasLink(root, Path.Combine(root, "real", "a.txt")));
            Assert.False(Pure.PathHasLink(root, Path.Combine(root, "real", "not-yet.txt")));
            Assert.True(Pure.PathHasLink(root, Path.Combine(root, "dirlink")));
            Assert.True(Pure.PathHasLink(root, Path.Combine(root, "dirlink", "secret.txt"))); // via the folder link
            Assert.True(Pure.PathHasLink(root, Path.Combine(root, "filelink.txt")));
            Assert.True(Pure.PathHasLink(root, Path.Combine(outside, "secret.txt")));          // not under root at all
            Assert.False(Cf.IsPlaceholder(Path.Combine(root, "dirlink"), File.GetAttributes(Path.Combine(root, "dirlink"))));
            Directory.Delete(outside, true);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void UniqueNameAddsCounterBeforeExtension()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a.txt", "a (2).txt" };
        Assert.Equal("A (3).txt", Pure.UniqueName("A.txt", taken.Contains));
        Assert.Equal("b.txt", Pure.UniqueName("b.txt", taken.Contains));
    }

    [Fact]
    public void NativeDocsBecomeUrlShortcuts() => Assert.Equal("Plan_ Q1.url", Pure.LocalName("Plan: Q1", true));

    [Fact]
    public void ShortcutContent() =>
        Assert.Equal("[InternetShortcut]\r\nURL=https://x/y\r\n", System.Text.Encoding.UTF8.GetString(Pure.ShortcutContent("https://x/y")));

    [Theory]
    [InlineData(0, 100, 100, new[] { 0L }, new[] { 100L })]                       // tiny file: unaligned only at EOF
    [InlineData(5, 100, 1_000_000, new[] { 0L }, new[] { 4096L })]               // widened to alignment
    [InlineData(0, 10_000_000, 10_000_000, new[] { 0L, 4194304L, 8388608L }, new[] { 4194304L, 4194304L, 1611392L })]
    [InlineData(4096, 4096, 8192, new[] { 4096L }, new[] { 4096L })]
    [InlineData(4000, 200, 8192, new[] { 0L }, new[] { 8192L })]                  // straddles a boundary
    public void ChunksAreAlignedAndBounded(long offset, long length, long size, long[] offsets, long[] lengths)
    {
        var chunks = Pure.Chunks(offset, length, size).ToList();
        Assert.Equal(offsets, chunks.Select(c => c.Offset));
        Assert.Equal(lengths, chunks.Select(c => c.Length));
        foreach (var (o, l) in chunks)
        {
            Assert.Equal(0, o % Pure.ChunkAlign);
            Assert.InRange(l, 1, Pure.MaxChunk);
            if (o + l != size) Assert.Equal(0, l % Pure.ChunkAlign);
        }
    }

    [Fact]
    public void ChunksEmptyPastEof() => Assert.Empty(Pure.Chunks(5000, 10, 100));

    static ItemRow Row(string rel, string? ver = "1", long size = 10, bool folder = false) =>
        new("acc", "id1", "p", rel, "n", ver, size, folder);

    [Fact]
    public void PlanDetectsCreateMoveContent()
    {
        Assert.Equal(Change.Create, Pure.Plan(null, Row("a\\x")));
        Assert.Equal(Change.None, Pure.Plan(Row("a\\x"), Row("a\\x")));
        Assert.Equal(Change.Move, Pure.Plan(Row("a\\x"), Row("a\\y")));
        Assert.Equal(Change.Content, Pure.Plan(Row("a\\x"), Row("a\\x", ver: "2")));
        Assert.Equal(Change.Content, Pure.Plan(Row("a\\x"), Row("a\\x", size: 11)));
        Assert.Equal(Change.Move | Change.Content, Pure.Plan(Row("a\\x"), Row("b\\x", ver: "2")));
        Assert.Equal(Change.None, Pure.Plan(Row("a\\x", folder: true), Row("a\\x", ver: "9", folder: true)));
    }
}

public class FeedbackTests
{
    [Fact]
    public void StatusText()
    {
        Assert.Equal("Checking for changes… 12,345 received", Feedback.Checking(12345).Replace('\u00A0', ' '));
        Assert.Equal("Checking for changes…", Feedback.Checking(0));
        Assert.Equal("Applying 5 of 23,456 changes…", Feedback.Applying(5, 23456).Replace('\u00A0', ' '));
        Assert.Equal("Skipped 1 file already deleted in OneDrive", Feedback.SkippedDeleted(1, "OneDrive"));
        Assert.Equal("Skipped 205 files already deleted in OneDrive", Feedback.SkippedDeleted(205, "OneDrive"));
    }

    [Fact]
    public void Classification()
    {
        Assert.True(Feedback.IsNotFound(new HttpRequestException("x", null, System.Net.HttpStatusCode.NotFound)));
        Assert.False(Feedback.IsNotFound(new HttpRequestException("x", null, System.Net.HttpStatusCode.Forbidden)));
        Assert.True(Feedback.IsExpectedHttp(new HttpRequestException("x", null, System.Net.HttpStatusCode.TooManyRequests)));
        Assert.False(Feedback.IsExpectedHttp(new HttpRequestException("x", null, System.Net.HttpStatusCode.InternalServerError)));
        Assert.False(Feedback.IsExpectedHttp(new InvalidOperationException()));
    }

    [Fact]
    public void RateLimiterCollapsesRepeats()
    {
        var t = new DateTime(2026, 1, 1);
        var rl = new RateLimiter(TimeSpan.FromSeconds(10), () => t);
        Assert.Equal("a", rl.Offer("a"));
        Assert.Null(rl.Offer("a"));
        Assert.Null(rl.Offer("a"));
        Assert.Equal("b", rl.Offer("b")); // different key is independent
        t = t.AddSeconds(11);
        Assert.Equal("a (and 2 more)", rl.Offer("a"));
        t = t.AddSeconds(11);
        Assert.Equal("a", rl.Offer("a"));
    }

    [Fact]
    public void ApplyProgressThrottles()
    {
        long now = 0;
        var seen = new List<string>();
        var p = new ApplyProgress(seen.Add, 10, 250, () => now);
        p.Report(1); now = 100; p.Report(2); now = 300; p.Report(3); p.Report(10);
        Assert.Equal(3, seen.Count); // 1, 3, and the final 10
        Assert.Contains("10 of 10", seen[^1]);
    }
}
