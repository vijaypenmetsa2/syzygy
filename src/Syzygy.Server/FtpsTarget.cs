using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FluentFTP;
using FluentFTP.Exceptions;

namespace Syzygy.Server;

public sealed record FtpsSettings(string Host, int Port, string User, string Folder, bool Implicit, string? CertSha256 = null);

/// <summary>Remote path rules. The remote folder is the root; nothing a cloud name can say gets out of it.</summary>
public static class FtpsPaths
{
    /// <summary>Normalizes the configured folder to '/' separators with no trailing slash ("/" stays "/"). Throws <see cref="ArgumentException"/> for ".." and control characters.</summary>
    public static string NormalizeFolder(string folder)
    {
        var f = (folder ?? "").Trim().Replace('\\', '/');
        if (f.Length == 0) throw new ArgumentException("Enter the remote folder, for example /Backups/OneDrive.");
        if (f.Any(char.IsControl)) throw new ArgumentException("The remote folder contains invalid characters.");
        var parts = f.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToArray();
        if (parts.Contains("..")) throw new ArgumentException("The remote folder must not contain \"..\".");
        if (parts.Length == 0 && !f.StartsWith('/')) throw new ArgumentException("Enter the remote folder, for example /Backups/OneDrive.");
        return (f.StartsWith('/') ? "/" : "") + string.Join('/', parts);
    }

    /// <summary>Joins a relative mirror path onto the normalized root. Rejects absolute paths, "..", "." and empty segments.</summary>
    public static string Combine(string root, string rel)
    {
        if (rel.Length == 0) return root;
        foreach (var seg in rel.Split('/'))
            if (seg.Length == 0 || seg is "." or ".." || seg.Contains('\\') || seg.Any(char.IsControl))
                throw new IOException($"Invalid remote path: {rel}");
        return root == "/" ? "/" + rel : root + "/" + rel;
    }

    public static string ParentOf(string path) { var i = path.LastIndexOf('/'); return i <= 0 ? (path.StartsWith('/') ? "/" : "") : path[..i]; }
}

public enum CertVerdict { Accept, Changed, Untrusted }

/// <summary>Trust-on-first-use pinning: a pinned fingerprint wins; otherwise only a certificate the OS trusts for this host is accepted.</summary>
public static class CertPolicy
{
    public static string Normalize(string? fp) => new string((fp ?? "").Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

    public static string Format(string fp) => string.Join(':', Normalize(fp).Chunk(2).Select(c => new string(c)));

    /// <param name="osValid">The chain validates normally AND the certificate matches the host name.</param>
    public static CertVerdict Decide(string? pinned, string actual, bool osValid)
    {
        if (Normalize(pinned).Length > 0)
            return Normalize(pinned) == Normalize(actual) ? CertVerdict.Accept : osValid ? CertVerdict.Accept : CertVerdict.Changed;
        return osValid ? CertVerdict.Accept : CertVerdict.Untrusted;
    }
}

public sealed record CertInfo(string Sha256, string Subject, DateTime NotAfterUtc);

/// <summary>Records what the server presented and applies <see cref="CertPolicy"/>.</summary>
public sealed class CertGate(string? pinned, bool hasPin = false)
{
    public CertInfo? Seen { get; private set; }
    public CertVerdict? Verdict { get; private set; }
    public bool Pinned { get; } = hasPin || CertPolicy.Normalize(pinned).Length > 0;

    public bool Check(X509Certificate? cert, bool osValid)
    {
        if (cert is null) return false;
        var fp = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
        using var x = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
        Seen = new CertInfo(fp, x.Subject, x.NotAfter.ToUniversalTime());
        Verdict = CertPolicy.Decide(pinned, fp, osValid);
        return Verdict == CertVerdict.Accept;
    }
}

/// <summary>Our own guard failures (not transient, never retried).</summary>
public sealed class TargetException(string message) : IOException(message);

public sealed record FtpsProbeResult(bool Ok, string Message, CertInfo? Cert, bool NeedsTrust);

public static class FtpsErrors
{
    public static string Explain(Exception e, FtpsSettings s, CertGate? gate, string? password = null)
    {
        if (gate is { Seen: not null, Verdict: CertVerdict.Changed }) return "Certificate changed — review and trust again.";
        if (gate is { Seen: not null, Verdict: CertVerdict.Untrusted }) return "The server's certificate is not trusted yet. Check its fingerprint, then trust it.";
        var all = new List<Exception>();
        for (var x = e; x is not null; x = x.InnerException) { all.Add(x); if (x is AggregateException ag) all.AddRange(ag.InnerExceptions); }
        var where = $"{s.Host}:{s.Port}";
        if (all.OfType<TargetException>().FirstOrDefault() is { } t) return t.Message;
        if (all.OfType<FtpAuthenticationException>().Any()) return "Login failed — check the username and password.";
        if (all.OfType<FtpInvalidCertificateException>().Any()) return "The server's certificate was rejected.";
        if (all.OfType<FtpSecurityNotAvailableException>().Any()) return "The server does not offer FTPS (TLS). Enable FTPS on the NAS, or check the TLS mode.";
        if (all.OfType<AuthenticationException>().Any() || all.OfType<FtpException>().Any(x => x.Message.Contains("TLS", StringComparison.OrdinalIgnoreCase) || x.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase)))
            return $"TLS handshake with {where} failed. Check the TLS mode: Explicit (FTPES) normally uses port 21, Implicit port 990.";
        if (all.OfType<SocketException>().FirstOrDefault() is { } se)
            return se.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => $"Connection refused by {where}. Check the port and that FTP/FTPS is enabled on the server.",
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => $"Host \"{s.Host}\" was not found. Check the name or IP address.",
                SocketError.TimedOut => $"Timed out connecting to {where}. Check the address, port and firewall.",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable => $"{where} is unreachable from the server.",
                _ => $"Network error talking to {where} ({se.SocketErrorCode})."
            };
        if (all.OfType<TimeoutException>().Any()) return $"Timed out talking to {where}. Check the address, port and firewall.";
        if (all.OfType<FtpCommandException>().FirstOrDefault() is { } fc)
            return fc.CompletionCode is "550" or "553" or "450" or "532"
                ? "The remote folder is not writable by this user (permission denied). Give the FTPS user write access to that folder."
                : $"The FTPS server refused a command ({fc.CompletionCode}).";
        var m = e.Message.ReplaceLineEndings(" ");
        if (!string.IsNullOrEmpty(password)) m = m.Replace(password, "***");
        return "FTPS error: " + (m.Length > 160 ? m[..160] : m);
    }
}

/// <summary>A folder on an FTPS server. One connection per run; transient failures reconnect and retry (3 tries).</summary>
public sealed class FtpsTarget : IMirrorTarget
{
    const int Tries = 3;
    readonly FtpsSettings _s;
    readonly string _password;
    readonly string _root;
    readonly CertGate _gate;
    readonly HashSet<string> _dirs = [];
    AsyncFtpClient? _c;
    bool _noMfmt;

    public FtpsTarget(FtpsSettings s, string password)
    {
        _s = s;
        _password = password;
        try { _root = FtpsPaths.NormalizeFolder(s.Folder); }
        catch (ArgumentException e) { throw new TargetException(e.Message); }
        _gate = new CertGate(s.CertSha256);
    }

    public string CopyVerb => "uploaded";

    internal static AsyncFtpClient CreateClient(FtpsSettings s, string password, CertGate gate)
    {
        var c = new AsyncFtpClient(s.Host, new NetworkCredential(s.User, password), s.Port);
        var cfg = c.Config;
        cfg.EncryptionMode = s.Implicit ? FtpEncryptionMode.Implicit : FtpEncryptionMode.Explicit;
        cfg.ValidateAnyCertificate = false;
        cfg.DataConnectionType = FtpDataConnectionType.AutoPassive;
        cfg.DataConnectionEncryption = true;
        cfg.ConnectTimeout = 15_000;
        cfg.ReadTimeout = 60_000;
        cfg.DataConnectionConnectTimeout = 15_000;
        cfg.DataConnectionReadTimeout = 120_000;
        // FluentFTP's path "injection" heuristics reject ordinary file names (';' in a book title, '%', '..' inside a name,
        // non-Latin text). FtpsPaths.Combine already guarantees no control chars/newlines, no "." / ".." segments and no
        // escape from the root, so only the checks that guard real FTP command injection stay on.
        cfg.SanitizeControlChars = false; // its "unix commands" rule rejects ';'; Combine rejects every control char itself
        cfg.SanitizeUrlEncoding = false;
        cfg.SanitizeUnicodeSpoofing = false;
        cfg.SanitizeTraversal = false;
        c.ValidateCertificate += (_, e) => e.Accept = gate.Check(e.Certificate, e.PolicyErrors == SslPolicyErrors.None);
        return c;
    }

    /// <summary>Connects once, checks login and that the folder can be created/written. A certificate that is not yet trusted is reported (never accepted) before any credentials are sent.</summary>
    public static async Task<FtpsProbeResult> TestAsync(FtpsSettings s, string password, CancellationToken ct)
    {
        var gate = new CertGate(s.CertSha256);
        try
        {
            var root = FtpsPaths.NormalizeFolder(s.Folder);
            using var c = CreateClient(s, password, gate);
            await c.Connect(ct);
            if (root != "/") await c.CreateDirectory(root, true, ct);
            var probe = FtpsPaths.Combine(root, ".syzygy-test-" + Guid.NewGuid().ToString("N"));
            await c.UploadStream(new MemoryStream([0]), probe, FtpRemoteExists.Overwrite, false, null, ct);
            await c.DeleteFile(probe, ct);
            return new(true, "Connected. Login worked and the folder is writable.", gate.Seen, false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            var needsTrust = gate.Seen is not null && gate.Verdict != CertVerdict.Accept;
            return new(false, FtpsErrors.Explain(e is ArgumentException ? new TargetException(e.Message) : e, s, gate, password), gate.Seen, needsTrust);
        }
    }

    async Task<AsyncFtpClient> Client(CancellationToken ct)
    {
        if (_c is { IsConnected: true }) return _c;
        await DropAsync();
        _c = CreateClient(_s, _password, _gate);
        await _c.Connect(ct);
        return _c;
    }

    async Task DropAsync()
    {
        var c = _c;
        _c = null;
        if (c is null) return;
        try { await c.Disconnect(); } catch { }
        c.Dispose();
    }

    static bool IsTransient(Exception e) => e switch
    {
        TargetException or FtpAuthenticationException or FtpInvalidCertificateException or FtpSecurityNotAvailableException or AuthenticationException => false,
        FtpCommandException fc => fc.CompletionCode?.StartsWith('4') == true,
        FtpException or IOException or SocketException or TimeoutException => true,
        _ => false
    };

    async Task<T> Do<T>(Func<AsyncFtpClient, Task<T>> op, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await op(await Client(ct)); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                if (e is not (FtpException or IOException or SocketException or TimeoutException or AuthenticationException)) throw; // e.g. the cloud download failed
                if (attempt >= Tries || !IsTransient(e) || _gate.Verdict is CertVerdict.Changed or CertVerdict.Untrusted)
                    throw e is TargetException ? e : new IOException(FtpsErrors.Explain(e, _s, _gate, _password));
                await DropAsync();
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
            }
        }
    }

    Task Do(Func<AsyncFtpClient, Task> op, CancellationToken ct) => Do<bool>(async c => { await op(c); return true; }, ct);

    string Remote(string rel) => FtpsPaths.Combine(_root, rel);

    public async Task PrepareAsync(string accountId, CancellationToken ct)
    {
        await Do(async c =>
        {
            if (_root != "/") await c.CreateDirectory(_root, true, ct);
            var marker = Remote(Mirror.MarkerFile);
            // Mirroring deletes anything not in the cloud, so only ever take over an empty folder or one this account already owns.
            if (await c.FileExists(marker, ct))
            {
                if (Encoding.UTF8.GetString(await c.DownloadBytes(marker, ct)).Trim() != accountId)
                    throw new TargetException("Remote folder is not empty and was not created by this mirror job. Choose an empty folder.");
            }
            else if ((await c.GetListing(_root, FtpListOption.AllFiles, ct)).Any(i => i.Name is not ("." or "..")))
                throw new TargetException("Remote folder is not empty and was not created by this mirror job. Choose an empty folder.");
            await c.UploadStream(new MemoryStream(Encoding.UTF8.GetBytes(accountId)), marker, FtpRemoteExists.Overwrite, false, null, ct);
        }, ct);
        _dirs.Add("");
    }

    public async Task EnsureDirAsync(string rel, bool replaceFile, CancellationToken ct)
    {
        if (rel == "" || _dirs.Contains(rel)) return;
        var p = Remote(rel);
        await Do(async c =>
        {
            if (replaceFile && await c.FileExists(p, ct)) await c.DeleteFile(p, ct);
            await c.CreateDirectory(p, true, ct);
        }, ct);
        for (var d = rel; d != ""; d = d.Contains('/') ? d[..d.LastIndexOf('/')] : "") _dirs.Add(d);
    }

    public Task<bool> FileExistsAsync(string rel, CancellationToken ct) => Do(c => c.FileExists(Remote(rel), ct), ct);

    public async Task WriteFileAsync(string rel, Func<CancellationToken, Task<Stream>> open, DateTimeOffset modified, CancellationToken ct)
    {
        var dest = Remote(rel);
        await EnsureDirAsync(rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "", false, ct);
        await Do(async c =>
        {
            var tmp = FtpsPaths.Combine(FtpsPaths.ParentOf(dest), ".syzygy-tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                await using (var s = await open(ct))
                    if (await c.UploadStream(s, tmp, FtpRemoteExists.Overwrite, false, null, ct) == FtpStatus.Failed)
                        throw new IOException("Upload failed");
                if (await c.DirectoryExists(dest, ct)) await c.DeleteDirectory(dest, ct);
                if (!await c.MoveFile(tmp, dest, FtpRemoteExists.Overwrite, ct)) throw new IOException("Rename failed");
            }
            catch
            {
                try { await c.DeleteFile(tmp, CancellationToken.None); } catch { }
                throw;
            }
            if (!_noMfmt)
                try { await c.SetModifiedTime(dest, modified.UtcDateTime, ct); }
                catch (Exception e) when (e is not OperationCanceledException) { _noMfmt = true; } // best effort: not every server supports MFMT
        }, ct);
    }

    public async Task MoveAsync(string srcRel, string destRel, bool isFolder, CancellationToken ct)
    {
        var src = Remote(srcRel);
        var dest = Remote(destRel);
        await EnsureDirAsync(destRel.Contains('/') ? destRel[..destRel.LastIndexOf('/')] : "", false, ct);
        await Do(async c =>
        {
            if (isFolder) { if (await c.DirectoryExists(src, ct)) await c.MoveDirectory(src, dest, FtpRemoteExists.Overwrite, ct); }
            else if (await c.FileExists(src, ct)) await c.MoveFile(src, dest, FtpRemoteExists.Overwrite, ct);
        }, ct);
        _dirs.Clear();
        _dirs.Add("");
    }

    public async Task DeleteAsync(string rel, CancellationToken ct)
    {
        var p = Remote(rel);
        await Do(async c =>
        {
            if (await c.DirectoryExists(p, ct)) await c.DeleteDirectory(p, ct);
            else if (await c.FileExists(p, ct)) await c.DeleteFile(p, ct);
        }, ct);
        _dirs.Clear();
        _dirs.Add("");
    }

    public async Task<IReadOnlyList<TargetEntry>> ListAsync(string rel, CancellationToken ct)
    {
        var l = await Do(c => c.GetListing(Remote(rel), FtpListOption.AllFiles, ct), ct);
        return [.. l.Where(i => i.Name is not ("." or "..") && i.Type is FtpObjectType.File or FtpObjectType.Directory or FtpObjectType.Link)
            .Select(i => new TargetEntry(i.Name, i.Type == FtpObjectType.Directory, i.Type == FtpObjectType.Link))];
    }

    public async Task RemoveStrayAsync(string rel, TargetEntry e, CancellationToken ct)
    {
        var p = Remote(rel);
        await Do(c => e.IsDir && !e.IsLink ? c.DeleteDirectory(p, ct) : c.DeleteFile(p, ct), ct);
        _dirs.Clear();
        _dirs.Add("");
    }

    public Task CleanupAsync() => Task.CompletedTask; // temp files are renamed or deleted as they go; leftovers from a crash are swept on the next full resync

    public async ValueTask DisposeAsync() => await DropAsync();
}
