namespace Syzygy.Server;

public sealed record Creds(string Id, string Secret);

/// <summary>Microsoft uses the device-code flow as a public client (client id only). Google "Desktop app" clients have a non-confidential secret.</summary>
public sealed record Config(string AdminPassword, string? MsClientId, Creds? Google, string DataDir)
{
    public static Config Load(IConfiguration c)
    {
        if (string.IsNullOrWhiteSpace(c["SYZYGY_ADMIN_PASSWORD"]))
            throw new InvalidOperationException("Missing required environment variable(s): SYZYGY_ADMIN_PASSWORD");

        static string? Val(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        var gid = Val(c["GOOGLE_CLIENT_ID"]);
        var gsecret = Val(c["GOOGLE_CLIENT_SECRET"]);

        return new Config(
            c["SYZYGY_ADMIN_PASSWORD"]!,
            Val(c["MS_CLIENT_ID"]),
            gid is null || gsecret is null ? null : new Creds(gid, gsecret),
            string.IsNullOrWhiteSpace(c["SYZYGY_DATA"]) ? "/data" : c["SYZYGY_DATA"]!);
    }
}
