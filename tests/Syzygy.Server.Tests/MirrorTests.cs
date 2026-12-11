using System.Text;
using Syzygy.Core;
using Syzygy.Server;

namespace Syzygy.Server.Tests;

public class MirrorTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "syzygy-mirror-" + Guid.NewGuid().ToString("N"));
    readonly string _target;
    readonly Db _db;
    readonly Mirror _mirror;
    readonly FakeDrive _drive = new();

    public MirrorTests()
    {
        _target = Path.Combine(_dir, "target");
        _db = new Db(_dir);
        _mirror = new Mirror(_db);
        new MirrorJobs(_db).Save("acc", _target, 5, true);
    }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    sealed class FakeDrive : ICloudDrive
    {
        public Dictionary<string, CloudItem> Items = new();
        public Dictionary<string, string> Content = new();
        public List<string> Downloads = [];
        public List<string> Deleted = [];
        public bool Full = true, FailDownloads;
        public ProviderKind Kind => ProviderKind.OneDrive;
        public Task<CloudItem> GetRootAsync(CancellationToken ct) => Task.FromResult(Item("root", null, "", true));
        public static CloudItem Item(string id, string? parent, string name, bool folder, string? v = "1", bool doc = false) =>
            new(id, parent, name, folder, 3, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, v, doc, doc ? "http://doc/" + id : null);
        public void Put(string id, string? parent, string name, bool folder = false, string v = "1", string text = "abc", bool doc = false)
        { Items[id] = Item(id, parent, name, folder, v, doc); Content[id] = text; }
        public Task<ChangeSet> GetChangesAsync(string? cursor, CancellationToken ct)
        {
            var cs = new ChangeSet([.. Items.Values], [.. Deleted], "c" + Guid.NewGuid().ToString("N"), Full);
            return Task.FromResult(cs);
        }
        public Task<string> GetLatestCursorAsync(CancellationToken ct) => Task.FromResult("latest");
        public Task<IReadOnlyList<CloudItem>> ListChildrenAsync(string folderId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CloudItem>>([.. Items.Values.Where(i => i.ParentId == folderId)]);
        public Task<Stream> DownloadAsync(string id, long offset, long? length, CancellationToken ct)
        {
            if (FailDownloads) throw new IOException("boom");
            Downloads.Add(id);
            return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(Content[id])));
        }
        // Next call is an incremental delta containing only these.
        public void Delta(params string[] upsertIds) { Full = false; Items = Items.Where(kv => upsertIds.Contains(kv.Key)).ToDictionary(); }
        public Task<CloudItem> UploadAsync(string parentId, string name, Stream content, long length, string? existingId, string? ifMatch, CancellationToken ct) => throw new NotSupportedException();
        public Task<CloudItem> CreateFolderAsync(string parentId, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<CloudItem> MoveAsync(string id, string? newParentId, string? newName, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken ct) => throw new NotSupportedException();
    }

    string P(params string[] parts) => Path.Combine([_target, .. parts]);
    Task<string> Run() => _mirror.RunAsync("acc", _target, _drive, default);
    string? Cursor() => _db.Query("SELECT cursor FROM mirror_jobs WHERE account_id='acc'", r => r.IsDBNull(0) ? null : r.GetString(0)).Single();

    void Tree()
    {
        _drive.Put("f", "root", "docs", true);
        _drive.Put("a", "f", "a.txt", text: "hello");
        _drive.Put("b", "root", "b.txt");
        _drive.Put("g", "root", "Notes", doc: true);
    }

    [Fact]
    public async Task RefusesNonEmptyFolderItDoesNotOwn()
    {
        Directory.CreateDirectory(_target);
        File.WriteAllText(P("precious.txt"), "keep");
        Tree();
        await Assert.ThrowsAsync<IOException>(Run);
        Assert.True(File.Exists(P("precious.txt")));
    }

    [Fact]
    public async Task FirstSync_CreatesTree()
    {
        Tree();
        var status = await Run();
        Assert.StartsWith("OK", status);
        Assert.Equal("hello", File.ReadAllText(P("docs", "a.txt")));
        Assert.True(File.Exists(P("b.txt")));
        Assert.Equal("[InternetShortcut]\r\nURL=http://doc/g\r\n", File.ReadAllText(P("Notes.url")));
        Assert.NotNull(Cursor());
    }

    [Fact]
    public async Task VersionChange_Redownloads_SameVersion_DoesNot()
    {
        Tree(); await Run();
        _drive.Downloads.Clear();
        _drive.Delta("a"); await Run();
        Assert.Empty(_drive.Downloads);
        _drive.Put("a", "f", "a.txt", v: "2", text: "new");
        _drive.Delta("a"); await Run();
        Assert.Equal(["a"], _drive.Downloads);
        Assert.Equal("new", File.ReadAllText(P("docs", "a.txt")));
    }

    [Fact]
    public async Task FolderRename_MovesWithoutRedownload()
    {
        Tree(); await Run();
        _drive.Downloads.Clear();
        _drive.Put("f", "root", "renamed", true);
        _drive.Delta("f"); await Run();
        Assert.Empty(_drive.Downloads);
        Assert.False(Directory.Exists(P("docs")));
        Assert.Equal("hello", File.ReadAllText(P("renamed", "a.txt")));
        // child mapping followed the folder: a later move of the child works
        _drive.Put("a", "root", "a.txt", v: "1");
        _drive.Delta("a"); await Run();
        Assert.True(File.Exists(P("a.txt")));
        Assert.Empty(_drive.Downloads);
    }

    [Fact]
    public async Task Delete_RemovesFileAndFolder()
    {
        Tree(); await Run();
        _drive.Delta(); _drive.Deleted.AddRange(["f", "b"]); await Run();
        Assert.False(Directory.Exists(P("docs")));
        Assert.False(File.Exists(P("b.txt")));
        Assert.True(File.Exists(P("Notes.url")));
        Assert.Equal(1, _db.Query("SELECT COUNT(*) FROM mirror_items", r => r.GetInt32(0)).Single());
    }

    [Fact]
    public async Task FullResync_RemovesExtraneousLocalFiles()
    {
        Tree(); await Run();
        File.WriteAllText(P("stray.txt"), "x");
        Directory.CreateDirectory(P("strayDir", "sub"));
        File.WriteAllText(P("docs", "extra.txt"), "x");
        await Run(); // Full is still true
        Assert.False(File.Exists(P("stray.txt")));
        Assert.False(Directory.Exists(P("strayDir")));
        Assert.False(File.Exists(P("docs", "extra.txt")));
        Assert.True(File.Exists(P("docs", "a.txt")));
    }

    [Fact]
    public async Task HostileNames_CannotEscapeTarget()
    {
        _drive.Put("x", "root", "..", true);
        _drive.Put("y", "x", "../../evil.txt");
        _drive.Put("z", "root", "a/b\\c.txt");
        await Run();
        Assert.False(File.Exists(Path.Combine(_dir, "evil.txt")));
        Assert.Empty(Directory.GetFiles(_dir, "*.txt")); // nothing beside target
        Assert.All(Directory.GetFiles(_target, "*", SearchOption.AllDirectories), f => Assert.StartsWith(_target, f));
        Assert.Equal(3, Directory.GetFiles(_target, "*", SearchOption.AllDirectories).Length); // 2 files + .syzygy-mirror marker
    }

    [Fact]
    public async Task CollidingNames_GetSuffix()
    {
        _drive.Put("1", "root", "a:b.txt");
        _drive.Put("2", "root", "a?b.txt");
        await Run();
        Assert.True(File.Exists(P("a_b.txt")));
        Assert.True(File.Exists(P("a_b (2).txt")));
    }

    [Fact]
    public async Task Failure_DoesNotSaveCursor_AndRetrySucceeds()
    {
        Tree();
        _drive.FailDownloads = true;
        await Assert.ThrowsAsync<IOException>(Run);
        Assert.Null(Cursor());
        Assert.Equal(0, _db.Query("SELECT COUNT(*) FROM mirror_items", r => r.GetInt32(0)).Single());
        _drive.FailDownloads = false;
        await Run();
        Assert.NotNull(Cursor());
        Assert.True(File.Exists(P("b.txt")));
    }
}
