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

    [Fact]
    public void SanitizeNameTruncatesLongNames() => Assert.True(Pure.SanitizeName(new string('x', 400)).Length <= 240);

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
