namespace Syzygy.Server;

public sealed record Creds(string Id, string Secret);

public sealed record Config(string PublicUrl, string AdminPassword, Creds? Ms, Creds? Google, string DataDir)
{
    public static Config Load(IConfiguration c)
    {
        var missing = new[] { "SYZYGY_PUBLIC_URL", "SYZYGY_ADMIN_PASSWORD" }
            .Where(k => string.IsNullOrWhiteSpace(c[k])).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException("Missing required environment variable(s): " + string.Join(", ", missing));

        static Creds? Pair(string? id, string? secret) =>
            string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret) ? null : new Creds(id, secret);

        return new Config(
            c["SYZYGY_PUBLIC_URL"]!.TrimEnd('/'),
            c["SYZYGY_ADMIN_PASSWORD"]!,
            Pair(c["MS_CLIENT_ID"], c["MS_CLIENT_SECRET"]),
            Pair(c["GOOGLE_CLIENT_ID"], c["GOOGLE_CLIENT_SECRET"]),
            string.IsNullOrWhiteSpace(c["SYZYGY_DATA"]) ? "/data" : c["SYZYGY_DATA"]!);
    }
}
