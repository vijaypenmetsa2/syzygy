using System.Text;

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
    };

    /// <summary>Makes a cloud name a legal, stable Windows file name.</summary>
    public static string SanitizeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c);
        var s = sb.ToString().TrimEnd('.', ' ').TrimStart(' ');
        if (s.Length > 240) s = s[..240].TrimEnd('.', ' ');
        if (s.Length == 0) return "_";
        var dot = s.IndexOf('.');
        if (Reserved.Contains(dot < 0 ? s : s[..dot])) s = "_" + s;
        return s;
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

    public static byte[] ShortcutContent(string webUrl) =>
        Encoding.UTF8.GetBytes($"[InternetShortcut]\r\nURL={webUrl}\r\n");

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
