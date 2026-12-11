using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using Syzygy.Core;

namespace Syzygy.Client;

/// <summary>One synced item as stored in state.db. RelPath is relative to the sync root, backslash separated, local (sanitized) names.</summary>
public sealed record ItemRow(
    string AccountId, string CloudId, string? ParentId, string RelPath, string Name,
    string? Version, long Size, bool IsFolder, bool IsNative = false, string? WebUrl = null)
{
    public string LocalName => RelPath[(RelPath.LastIndexOf('\\') + 1)..];
}

[Flags]
public enum Change { None = 0, Create = 1, Move = 2, Content = 4 }

public static class Pure
{
    public const int ChunkAlign = 4096;
    public const int MaxChunk = 4 * 1024 * 1024;

    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³", // Windows reserves the superscript digits too
    };

    /// <summary>C0/C1 controls and bidi controls (they can disguise extensions or forge log lines).</summary>
    public static bool IsControl(char c) =>
        c < 32 || c is >= '\u007F' and <= '\u009F' || c is >= '‪' and <= '‮' || c is >= '⁦' and <= '⁩' || c is '‎' or '‏';

    /// <summary>Makes a cloud name a legal, stable Windows file name.</summary>
    public static string SanitizeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c);
        var s = sb.ToString().TrimEnd('.', ' ').TrimStart(' ');
        if (s.Length > 240) s = s[..(char.IsHighSurrogate(s[239]) ? 239 : 240)].TrimEnd('.', ' ');
        if (s.Length == 0) return "_";
        var dot = s.IndexOf('.');
        if (Reserved.Contains((dot < 0 ? s : s[..dot]).TrimEnd(' '))) s = "_" + s;
        return s;
    }

    /// <summary>FILETIME for <paramref name="t"/>; anything before 1601 (including default) is 0 instead of throwing.</summary>
    public static long ToFileTime(DateTimeOffset t) => t.UtcDateTime < DateTime.FromFileTimeUtc(0) ? 0 : t.ToFileTime();

    /// <summary>True for symlinks and junctions (not for Cloud Files placeholders, which are other kinds of reparse point).</summary>
    public static bool IsLink(string path)
    {
        try { return new FileInfo(path).LinkTarget is not null; }
        catch { return true; } // unreadable: treat as unsafe
    }

    /// <summary>True when the item or any folder between <paramref name="root"/> and it is a link, or it is not under root at all.</summary>
    public static bool PathHasLink(string root, string fullPath)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath)); !p.Equals(root, StringComparison.OrdinalIgnoreCase); p = Path.GetDirectoryName(p)!)
            if (p.Length <= root.Length || IsLink(p)) return true;
        return false;
    }

    /// <summary>A persisted relative path must stay inside the account folder: no root, no "..".</summary>
    public static bool IsSafeRel(string syncRoot, string accountFolder, string rel)
    {
        if (rel.Length == 0 || Path.IsPathRooted(rel) || rel.Split('\\', '/').Contains("..")) return false;
        var dir = Path.GetFullPath(Path.Combine(syncRoot, accountFolder)).TrimEnd('\\') + "\\";
        return Path.GetFullPath(Path.Combine(syncRoot, rel)).StartsWith(dir, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUnderAny(string path, IEnumerable<string?> roots) =>
        roots.Any(r => !string.IsNullOrEmpty(r) && Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)) + "\\", StringComparison.OrdinalIgnoreCase));

    /// <summary>Plain http is only acceptable for loopback and Tailscale (WireGuard-encrypted): *.ts.net, 100.64.0.0/10, fd7a:115c:a1e0::/48.</summary>
    public static bool IsSafeServerUrl(Uri u)
    {
        if (u.Scheme == Uri.UriSchemeHttps || u.IsLoopback || u.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(u.DnsSafeHost, out var ip)) return false;
        var b = ip.GetAddressBytes();
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? b[0] == 100 && (b[1] & 0xC0) == 64
            : b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11 && b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0;
    }

    /// <summary>Appends " (2)", " (3)"... before the extension until <paramref name="isTaken"/> is false.</summary>
    public static string UniqueName(string name, Func<string, bool> isTaken)
    {
        if (!isTaken(name)) return name;
        var ext = Path.GetExtension(name);
        var stem = name[..^ext.Length];
        for (var i = 2; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!isTaken(candidate)) return candidate;
        }
    }

    /// <summary>Local file name for a cloud item: Google native docs become .url shortcuts.</summary>
    public static string LocalName(string cloudName, bool isNative) =>
        isNative ? SanitizeName(cloudName + ".url") : SanitizeName(cloudName);

    // Cloud-supplied URL: only absolute https without control chars (no extra .url keys, no file:/ms-msdt: handlers).
    public static byte[] ShortcutContent(string webUrl) =>
        Encoding.UTF8.GetBytes($"[InternetShortcut]\r\nURL={(Uri.TryCreate(webUrl, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && !webUrl.Any(c => c < 0x20) ? webUrl : "")}\r\n");

    /// <summary>
    /// Cloud Files requires TRANSFER_DATA offsets and lengths to be 4 KiB aligned unless the range ends at EOF.
    /// Widens [offset, offset+length) to alignment, clamps to fileSize, and splits into chunks of at most MaxChunk.
    /// </summary>
    public static IEnumerable<(long Offset, long Length)> Chunks(long offset, long length, long fileSize)
    {
        var start = offset / ChunkAlign * ChunkAlign;
        var end = Math.Min(fileSize, (offset + length + ChunkAlign - 1) / ChunkAlign * ChunkAlign);
        for (var pos = start; pos < end; pos += MaxChunk)
            yield return (pos, Math.Min(MaxChunk, end - pos));
    }

    /// <summary>
    /// Breadth-first folder walk with up to <paramref name="concurrency"/> listings in flight. <paramref name="onListed"/> runs
    /// serialized, and a child folder is only listed after its parent's onListed returned (so parents exist before children).
    /// </summary>
    public static async Task WalkTreeAsync(string rootId, Func<string, CancellationToken, Task<IReadOnlyList<CloudItem>>> list,
        Action<string, IReadOnlyList<CloudItem>> onListed, int concurrency, CancellationToken ct)
    {
        var queue = Channel.CreateUnbounded<string>();
        queue.Writer.TryWrite(rootId);
        var pending = 1; // folders queued or being listed
        ExceptionDispatchInfo? error = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task Worker()
        {
            try
            {
                await foreach (var id in queue.Reader.ReadAllAsync(cts.Token))
                {
                    var kids = await list(id, cts.Token);
                    lock (queue) onListed(id, kids);
                    foreach (var k in kids.Where(k => k.IsFolder))
                    {
                        Interlocked.Increment(ref pending);
                        queue.Writer.TryWrite(k.Id);
                    }
                    if (Interlocked.Decrement(ref pending) == 0) queue.Writer.Complete();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref error, ExceptionDispatchInfo.Capture(ex), null);
                cts.Cancel();
            }
        }

        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Task.Run(Worker)));
        error?.Throw();
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>What must happen locally to bring an existing item (or none) in line with the cloud's current row.</summary>
    public static Change Plan(ItemRow? existing, ItemRow incoming)
    {
        if (existing is null) return Change.Create;
        var c = Change.None;
        if (!string.Equals(existing.RelPath, incoming.RelPath, StringComparison.Ordinal)) c |= Change.Move;
        if (!incoming.IsFolder && (existing.Version != incoming.Version || existing.Size != incoming.Size)) c |= Change.Content;
        return c;
    }
}
