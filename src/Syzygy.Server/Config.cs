namespace Syzygy.Server;

public sealed record Creds(string Id, string Secret);

/// <summary>Microsoft uses the device-code flow as a public client (client id only). Google "Desktop app" clients have a non-confidential secret.</summary>
public sealed record Config(string AdminPassword, string? MsClientId, Creds? Google, string DataDir,
    string MirrorRoot = "/mirror", string? KeysDir = null, string[]? AllowedHosts = null)
{
    public static Config Load(IConfiguration c)
    {
        if (string.IsNullOrWhiteSpace(c["SYZYGY_ADMIN_PASSWORD"]))
            throw new InvalidOperationException("Missing required environment variable(s): SYZYGY_ADMIN_PASSWORD");

        var pw = c["SYZYGY_ADMIN_PASSWORD"]!;
        if (pw.Length < 12 || pw.StartsWith("replace-with", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SYZYGY_ADMIN_PASSWORD must be at least 12 characters and not the example placeholder.");

        static string? Val(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        var gid = Val(c["GOOGLE_CLIENT_ID"]);
        var gsecret = Val(c["GOOGLE_CLIENT_SECRET"]);

        return new Config(
            c["SYZYGY_ADMIN_PASSWORD"]!,
            Val(c["MS_CLIENT_ID"]),
            gid is null || gsecret is null ? null : new Creds(gid, gsecret),
            Val(c["SYZYGY_DATA"]) ?? "/data",
            Val(c["SYZYGY_MIRROR_ROOT"]) ?? "/mirror",
            Val(c["SYZYGY_KEYS_DIR"]),
            (Val(c["SYZYGY_ALLOWED_HOSTS"]) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    /// <summary>True when <paramref name="path"/> is inside the mirror root (separator-aware, so /mirror-evil does not match /mirror).</summary>
    public bool IsUnderMirrorRoot(string path)
    {
        var root = Path.GetFullPath(MirrorRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(path);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.StartsWith(root + Path.DirectorySeparatorChar, cmp) || full.TrimEnd(Path.DirectorySeparatorChar).Equals(root, cmp);
    }
}
