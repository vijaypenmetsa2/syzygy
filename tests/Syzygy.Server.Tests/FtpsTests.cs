using System.Text;
using Syzygy.Core;
using Syzygy.Server;

namespace Syzygy.Server.Tests;

public class FtpsPathTests
{
    [Theory]
    [InlineData("/Backups/OneDrive", "/Backups/OneDrive")]
    [InlineData("/Backups//OneDrive/", "/Backups/OneDrive")]
    [InlineData(@"\Backups\x", "/Backups/x")]
    [InlineData("Backups/./x", "Backups/x")]
    [InlineData("/", "/")]
    public void NormalizeFolder_Normalizes(string input, string expected) => Assert.Equal(expected, FtpsPaths.NormalizeFolder(input));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("/a/../b")]
    [InlineData("..")]
    [InlineData("a/\u0001b")]
    public void NormalizeFolder_Rejects(string input) => Assert.Throws<ArgumentException>(() => FtpsPaths.NormalizeFolder(input));

    [Theory]
    [InlineData("/B", "a/b.txt", "/B/a/b.txt")]
    [InlineData("/", "a.txt", "/a.txt")]
    [InlineData("/B", "", "/B")]
    // Ordinary names FluentFTP's heuristics used to reject (seen live: a book title with ';').
    [InlineData("/B", "Engineering Mechanics; Dynamics -- Pearson, Inc_ --.pdf", "/B/Engineering Mechanics; Dynamics -- Pearson, Inc_ --.pdf")]
    [InlineData("/B", "100% done..final.txt", "/B/100% done..final.txt")]
    public void Combine_Joins(string root, string rel, string expected) => Assert.Equal(expected, FtpsPaths.Combine(root, rel));

    [Theory]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    [InlineData("/abs")]
    [InlineData("a//b")]
    [InlineData("a/./b")]
    [InlineData(@"a\b")]
    [InlineData("a/")]
    // FluentFTP's control-char/newline sanitizer is off, so these must be rejected here (FTP command injection).
    [InlineData("a\r\nDELE x")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    public void Combine_RejectsEscapes(string rel) => Assert.Throws<IOException>(() => FtpsPaths.Combine("/B", rel));
}

public class CertPolicyTests
{
    const string A = "AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99";
    static readonly string AHex = CertPolicy.Normalize(A);
    static readonly string BHex = new('B', 64);

    [Fact] public void Pinned_Match_Accepts_EvenIfOsDoesNotTrust() => Assert.Equal(CertVerdict.Accept, CertPolicy.Decide(A.ToLowerInvariant(), AHex, false));
    [Fact] public void Pinned_Mismatch_SelfSigned_IsChanged() => Assert.Equal(CertVerdict.Changed, CertPolicy.Decide(A, BHex, false));
    [Fact] public void Pinned_Mismatch_ButOsValid_Accepts() => Assert.Equal(CertVerdict.Accept, CertPolicy.Decide(A, BHex, true));
    [Fact] public void NoPin_OsValid_Accepts() => Assert.Equal(CertVerdict.Accept, CertPolicy.Decide(null, AHex, true));
    [Fact] public void NoPin_Untrusted_IsRefused() => Assert.Equal(CertVerdict.Untrusted, CertPolicy.Decide(null, AHex, false));
    [Fact] public void EmptyPin_IsNoPin() => Assert.Equal(CertVerdict.Untrusted, CertPolicy.Decide("  ", AHex, false));
    [Fact] public void Format_AddsColons() => Assert.Equal(A, CertPolicy.Format(AHex));
}

public class MirrorTargetTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "syzygy-ftps-" + Guid.NewGuid().ToString("N"));
    readonly Db _db;
    readonly MirrorJobs _jobs;
    readonly Mirror _mirror;
    readonly MirrorTests.FakeDrive _drive = new();
    readonly MemTarget _t = new();

    public MirrorTargetTests()
    {
        _db = new Db(_dir);
        _jobs = new MirrorJobs(_db);
        _mirror = new Mirror(_db);
        _jobs.Save("acc", 5, true, "ftps", "", new FtpsSettings("nas", 21, "u", "/B", false), "pw", null);
    }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>In-memory IMirrorTarget; paths are relative and '/'-separated.</summary>
    sealed class MemTarget : IMirrorTarget
    {
        public Dictionary<string, string> Files = new();
        public HashSet<string> Dirs = [""];
        public int Writes;
        public string CopyVerb => "uploaded";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task PrepareAsync(string accountId, CancellationToken ct)
        {
            if (Files.TryGetValue(".syzygy-mirror", out var o) ? o != accountId : Files.Count + Dirs.Count > 1)
                throw new IOException("Remote folder is not empty and was not created by this mirror job. Choose an empty folder.");
            Files[".syzygy-mirror"] = accountId;
            return Task.CompletedTask;
        }
        static void Check(string rel) { if (rel.Split('/').Any(s => s is ".." or "." or "") && rel != "") throw new IOException("bad path " + rel); }
        public Task EnsureDirAsync(string rel, bool replaceFile, CancellationToken ct)
        {
            Check(rel);
            if (replaceFile) Files.Remove(rel);
            for (var d = rel; d != ""; d = d.Contains('/') ? d[..d.LastIndexOf('/')] : "") Dirs.Add(d);
            return Task.CompletedTask;
        }
        public Task<bool> FileExistsAsync(string rel, CancellationToken ct) => Task.FromResult(Files.ContainsKey(rel));
        public async Task WriteFileAsync(string rel, Func<CancellationToken, Task<Stream>> open, DateTimeOffset modified, CancellationToken ct)
        {
            Check(rel);
            await using var s = await open(ct);
            using var r = new StreamReader(s);
            var text = await r.ReadToEndAsync(ct);
            Dirs.Remove(rel);
            await EnsureDirAsync(rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "", false, ct);
            Files[rel] = text;
            Writes++;
        }
        public Task MoveAsync(string src, string dest, bool isFolder, CancellationToken ct)
        {
            Check(src); Check(dest);
            string Re(string p) => dest + p[src.Length..];
            foreach (var f in Files.Keys.Where(k => k == src || isFolder && k.StartsWith(src + "/")).ToList()) { Files[Re(f)] = Files[f]; Files.Remove(f); }
            if (isFolder) foreach (var d in Dirs.Where(k => k == src || k.StartsWith(src + "/")).ToList()) { Dirs.Remove(d); Dirs.Add(Re(d)); }
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string rel, CancellationToken ct)
        {
            Check(rel);
            foreach (var f in Files.Keys.Where(k => k == rel || k.StartsWith(rel + "/")).ToList()) Files.Remove(f);
            foreach (var d in Dirs.Where(k => k == rel || k.StartsWith(rel + "/")).ToList()) Dirs.Remove(d);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<TargetEntry>> ListAsync(string rel, CancellationToken ct)
        {
            var prefix = rel == "" ? "" : rel + "/";
            string? Child(string p) => p.StartsWith(prefix) && p.Length > prefix.Length && !p[prefix.Length..].Contains('/') ? p[prefix.Length..] : null;
            return Task.FromResult<IReadOnlyList<TargetEntry>>([.. Files.Keys.Select(Child).Where(x => x is not null).Select(n => new TargetEntry(n!, false, false)),
                .. Dirs.Select(Child).Where(x => x is not null).Select(n => new TargetEntry(n!, true, false))]);
        }
        public Task RemoveStrayAsync(string rel, TargetEntry e, CancellationToken ct) => DeleteAsync(rel, ct);
        public Task CleanupAsync() => Task.CompletedTask;
    }

    Task<string> Run(bool confirmed = false) => _mirror.RunAsync("acc", _t, _drive, default, confirmed);

    void Tree()
    {
        _drive.Put("f", "root", "docs", true);
        _drive.Put("a", "f", "a.txt", text: "hello");
        _drive.Put("b", "root", "b.txt");
        _drive.Put("g", "root", "Notes", doc: true);
    }

    [Fact]
    public async Task FirstSync_WritesTree_AndStatusSaysUploaded()
    {
        Tree();
        var status = await Run();
        Assert.StartsWith("OK — 3 uploaded", status);
        Assert.Equal("hello", _t.Files["docs/a.txt"]);
        Assert.Equal("[InternetShortcut]\r\nURL=http://doc/g\r\n", _t.Files["Notes.url"]);
        Assert.Equal("acc", _t.Files[".syzygy-mirror"]);
    }

    [Fact]
    public async Task Progress_ReportsTotalsAndDone()
    {
        Tree();
        var r = new ProgressReporter(_ => { });
        await _mirror.RunAsync("acc", _t, _drive, default, false, r);
        var s = r.Snapshot();
        Assert.Equal("Finishing", s.Phase);
        Assert.Equal(3, s.FilesTotal);
        Assert.Equal(3, s.FilesDone);
        Assert.Equal(6, s.BytesTotal);  // declared sizes of the two real files (the doc shortcut counts as 0)
        Assert.Equal(8, s.BytesDone);   // actual streamed bytes: "hello" + "abc" (the fake's declared sizes are wrong on purpose)
    }

    [Fact]
    public async Task FolderRename_MovesWithoutReupload()
    {
        Tree(); await Run();
        _drive.Downloads.Clear(); _t.Writes = 0;
        _drive.Put("f", "root", "renamed", true);
        _drive.Delta("f"); await Run();
        Assert.Empty(_drive.Downloads);
        Assert.Equal(0, _t.Writes);
        Assert.False(_t.Files.ContainsKey("docs/a.txt"));
        Assert.Equal("hello", _t.Files["renamed/a.txt"]);
    }

    [Fact]
    public async Task Delete_And_FullResyncSweep()
    {
        Tree(); await Run();
        _t.Files["stray.txt"] = "x";
        _t.Files["docs/extra.txt"] = "x";
        await Run(); // still a full resync
        Assert.False(_t.Files.ContainsKey("stray.txt"));
        Assert.False(_t.Files.ContainsKey("docs/extra.txt"));
        Assert.True(_t.Files.ContainsKey("docs/a.txt"));
        _drive.Delta(); _drive.Deleted.AddRange(["f", "b"]); await Run();
        Assert.False(_t.Files.ContainsKey("docs/a.txt"));
        Assert.DoesNotContain("docs", _t.Dirs);
        Assert.False(_t.Files.ContainsKey("b.txt"));
    }

    [Fact]
    public async Task RefusesNonEmptyUnownedTarget()
    {
        _t.Files["precious.txt"] = "keep";
        Tree();
        await Assert.ThrowsAsync<IOException>(() => Run());
        Assert.True(_t.Files.ContainsKey("precious.txt"));
    }

    [Fact]
    public async Task HostileNames_NeverEscape_AndMassDeleteIsRefused()
    {
        _drive.Put("x", "root", "..", true);
        _drive.Put("y", "x", "../../evil.txt");
        for (var i = 0; i < 100; i++) _drive.Put("i" + i, "root", $"f{i}.txt");
        await Run();
        Assert.All(_t.Files.Keys, k => Assert.DoesNotContain("..", k.Split('/')));
        _drive.Delta(); _drive.Deleted.AddRange(Enumerable.Range(0, 60).Select(i => "i" + i));
        Assert.StartsWith("Refused: would delete", await Run());
        Assert.True(_t.Files.ContainsKey("f0.txt"));
        Assert.StartsWith("OK", await Run(confirmed: true));
        Assert.False(_t.Files.ContainsKey("f0.txt"));
    }

    [Fact]
    public void ChangingDestination_ClearsCursorAndItems()
    {
        _db.Exec("UPDATE mirror_jobs SET cursor='c' WHERE account_id='acc'");
        _db.Exec("INSERT INTO mirror_items VALUES('acc','1','a',NULL,0)");
        _jobs.Save("acc", 5, true, "ftps", "", new FtpsSettings("nas", 21, "other", "/B", true), null, null); // user/TLS change only
        Assert.Equal(1, _db.Query("SELECT COUNT(*) FROM mirror_items", r => r.GetInt32(0)).Single());
        _jobs.Save("acc", 5, true, "ftps", "", new FtpsSettings("nas", 21, "u", "/Other", false), null, null);
        Assert.Equal(0, _db.Query("SELECT COUNT(*) FROM mirror_items", r => r.GetInt32(0)).Single());
        Assert.Null(_db.Query("SELECT cursor FROM mirror_jobs", r => r.IsDBNull(0) ? null : r.GetString(0)).Single());
        Assert.Equal("pw", _jobs.GetFtpPassword("acc")); // kept when none typed
    }

    [Fact]
    public void Pin_SurvivesUnrelatedSave_ButNotHostChange()
    {
        var fp = new string('A', 64);
        _jobs.Save("acc", 5, true, "ftps", "", new FtpsSettings("nas", 21, "u", "/B", false), null, fp);
        _jobs.Save("acc", 10, true, "ftps", "", new FtpsSettings("NAS", 21, "u", "/B", false), null, null);
        Assert.Equal(fp, _jobs.Get("acc")!.Ftps!.CertSha256);
        _jobs.Save("acc", 10, true, "ftps", "", new FtpsSettings("other", 21, "u", "/B", false), null, null);
        Assert.Null(_jobs.Get("acc")!.Ftps!.CertSha256);
    }

    [Fact]
    public void OldDatabase_GetsNewColumns()
    {
        var dir = Path.Combine(_dir, "old");
        Directory.CreateDirectory(dir);
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dir, "syzygy.db")}"))
        {
            c.Open();
            var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE mirror_jobs(account_id TEXT PRIMARY KEY, target_path TEXT NOT NULL, interval_minutes INTEGER NOT NULL, enabled INTEGER NOT NULL, cursor TEXT, last_run_utc TEXT, last_status TEXT); INSERT INTO mirror_jobs VALUES('a','/mirror/x',5,1,NULL,NULL,NULL);";
            cmd.ExecuteNonQuery();
        }
        var jobs = new MirrorJobs(new Db(dir));
        var j = Assert.Single(jobs.List());
        Assert.Equal("local", j.DestKind);
        Assert.Equal("/mirror/x", j.TargetPath);
    }

    [Fact]
    public void Password_IsNeverRendered_AndIsEncryptedAtRest()
    {
        var cfg = new Config(new string('x', 12), null, null, _dir);
        var html = Ui.Home("", cfg, new OAuthClient(cfg, new HttpClient()),
            [new Account("acc", ProviderKind.OneDrive, "N", "e@x.test", false)], [], _jobs.List(), null, null);
        Assert.DoesNotContain("pw\"", html);
        Assert.Contains("(saved)", html);
        Assert.DoesNotContain("value=\"pw\"", html);
        var raw = _db.Query("SELECT ftp_password_enc FROM mirror_jobs", r => r.GetString(0)).Single();
        Assert.NotEqual("pw", raw);
        Assert.Equal("pw", _jobs.GetFtpPassword("acc"));
    }

    [Fact]
    public void PendingPassword_CarriesTestToTrust_WithoutPlaintextInHtml()
    {
        _db.Exec("DELETE FROM mirror_jobs");
        var blob = _jobs.ProtectPending("acc", "typed-secret");
        Assert.DoesNotContain("typed-secret", blob);
        Assert.Equal("typed-secret", _jobs.UnprotectPending("acc", blob));
        Assert.Null(_jobs.UnprotectPending("other", blob));
        Assert.Null(_jobs.UnprotectPending("acc", "garbage"));
        var cfg = new Config(new string('x', 12), null, null, _dir);
        var draft = new MirrorDraft("acc", "ftps", "", "nas", "21", "u", "/B", false, "15", true, null, blob);
        var html = Ui.Home("", cfg, new OAuthClient(cfg, new HttpClient()),
            [new Account("acc", ProviderKind.OneDrive, "N", "e@x.test", false)], [], [], null, null, draft);
        Assert.Contains($"name=\"pendingPassword\" value=\"{blob}\"", html);
        Assert.DoesNotContain("typed-secret", html);
        // Trust with only the blob: the password is saved encrypted.
        _jobs.Save("acc", 15, true, "ftps", "", new FtpsSettings("nas", 21, "u", "/B", false), _jobs.UnprotectPending("acc", blob), new string('A', 64));
        Assert.Equal("typed-secret", _jobs.GetFtpPassword("acc"));
        Assert.NotEqual("typed-secret", _db.Query("SELECT ftp_password_enc FROM mirror_jobs", r => r.GetString(0)).Single());
    }
}
