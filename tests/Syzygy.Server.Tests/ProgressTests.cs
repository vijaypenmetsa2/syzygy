using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Syzygy.Server;

namespace Syzygy.Server.Tests;

public class ProgressMathTests
{
    static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact] public void Fraction_UsesBytes_WhenKnown() => Assert.Equal(0.25, ProgressMath.Fraction(new("Uploading", 9, 10, 25, 100)));
    [Fact] public void Fraction_FallsBackToFiles() => Assert.Equal(0.5, ProgressMath.Fraction(new("Uploading", 1, 2)));
    [Fact] public void Fraction_NullWhenUnknown() => Assert.Null(ProgressMath.Fraction(new("Listing changes\u2026")));
    [Fact] public void Fraction_IsCapped() => Assert.Equal(1.0, ProgressMath.Fraction(new("Uploading", 0, 1, 150, 100)));

    [Theory]
    [InlineData(0, "0 B")] [InlineData(999, "999 B")] [InlineData(1500, "1.5 KB")] [InlineData(2_500_000, "2.5 MB")] [InlineData(3_200_000_000, "3.2 GB")]
    public void Bytes_AreHumanReadable(long n, string expected) => Assert.Equal(expected, ProgressMath.Bytes(n));

    [Theory]
    [InlineData(0.2, "~1 s left")] [InlineData(45, "~45 s left")] [InlineData(61, "~2 min left")] [InlineData(3600, "~1 h 00 min left")] [InlineData(5400, "~1 h 30 min left")]
    public void Eta_Formats(double sec, string expected) => Assert.Equal(expected, ProgressMath.Eta(sec));

    [Fact]
    public void SpeedAndEta_NeedEnoughData()
    {
        var s = new ProgressSnapshot("Uploading", 1, 4, 1000, 5000, 0, "a", T0);
        Assert.Null(ProgressMath.BytesPerSecond(s, T0.AddSeconds(1)));
        Assert.Null(ProgressMath.EtaSeconds(s, T0.AddSeconds(1)));
        Assert.Equal(100, ProgressMath.BytesPerSecond(s, T0.AddSeconds(10)));
        Assert.Equal(40, ProgressMath.EtaSeconds(s, T0.AddSeconds(10)));
    }

    [Fact]
    public void Eta_ByFiles_WhenNoBytes() =>
        Assert.Equal(30, ProgressMath.EtaSeconds(new("Uploading", 1, 4, 0, 0, 0, null, T0), T0.AddSeconds(10)));

    [Fact]
    public void View_FormatsText_AndTruncatesName()
    {
        var v = ProgressMath.View("a", new("Uploading", 1234, 5000, 2_500_000, 10_000_000, 2, new string('x', 100), T0), T0.AddSeconds(10));
        Assert.Equal("1,234 of 5,000 files \u00b7 2.5 MB of 10.0 MB \u00b7 2 to delete", v.Counts);
        Assert.Equal(60, v.Current.Length);
        Assert.Equal(10_000_000, v.Max);
        Assert.Contains("250.0 KB/s", v.Rate);
        Assert.Contains("25 percent", v.Text);
        Assert.Equal(0, ProgressMath.View("a", new("Listing changes\u2026"), T0).Max);
    }

    [Fact]
    public void Reporter_RetryOfSameFile_DoesNotDoubleCount()
    {
        var r = new ProgressReporter(_ => { });
        r.BeginFile("a"); r.AddBytes(40);
        r.BeginFile("a"); r.AddBytes(100);
        Assert.Equal(100, r.Snapshot().BytesDone);
        r.FileDone(); r.BeginFile("b"); r.AddBytes(5);
        Assert.Equal(105, r.Snapshot().BytesDone);
    }

    [Fact]
    public void Reporter_ThrottlesBytePublishes()
    {
        var n = 0;
        var r = new ProgressReporter(_ => n++);
        r.Phase("x");
        for (var i = 0; i < 1000; i++) r.AddBytes(1);
        Assert.True(n < 10);
        Assert.Equal(1000, r.Snapshot().BytesDone);
    }

    [Fact]
    public void Registry_TracksRunningJobs()
    {
        var p = new MirrorProgress();
        p.Start("a");
        Assert.True(p.IsRunning("a"));
        Assert.Equal("Listing changes\u2026", p.Running()["a"].Phase);
        p.End("a");
        Assert.Empty(p.Running());
    }
}

public class ProgressEndpointTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "syzygy-prog-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public async Task MirrorProgress_RequiresAdminAuth()
    {
        Environment.SetEnvironmentVariable("SYZYGY_ADMIN_PASSWORD", "test-password-123");
        Environment.SetEnvironmentVariable("SYZYGY_DATA", _dir);
        await using var f = new WebApplicationFactory<Program>();
        var http = f.CreateClient(new() { AllowAutoRedirect = false });
        var r = await http.GetAsync("/mirror/progress");
        Assert.NotEqual(HttpStatusCode.OK, r.StatusCode);
        Assert.DoesNotContain("[", await r.Content.ReadAsStringAsync());
    }
}
