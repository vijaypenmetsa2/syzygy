namespace Syzygy.Core;

// Fixed contract shared by Server and Client. See docs/ARCHITECTURE.md. Change only via the lead.

public enum ProviderKind { OneDrive, GoogleDrive }

/// <param name="Version">Content version tag; changes when file bytes change. Used for echo suppression and If-Match.</param>
/// <param name="ParentId">Null only for the drive root.</param>
public sealed record CloudItem(
    string Id,
    string? ParentId,
    string Name,
    bool IsFolder,
    long Size,
    DateTimeOffset Created,
    DateTimeOffset Modified,
    string? Version,
    bool IsNativeDoc = false,
    string? WebUrl = null);

/// <param name="Cursor">Opaque; pass to the next GetChangesAsync call.</param>
/// <param name="FullResync">True when this set is a complete listing that replaces all previous state (first call or cursor expired).</param>
public sealed record ChangeSet(
    IReadOnlyList<CloudItem> Upserts,
    IReadOnlyList<string> DeletedIds,
    string Cursor,
    bool FullResync);

public interface IAccessTokenSource
{
    Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct);
}

public interface ICloudDrive
{
    ProviderKind Kind { get; }

    Task<CloudItem> GetRootAsync(CancellationToken ct);

    /// <summary>Null cursor = full listing (FullResync = true). Upserts are ordered parents-before-children.</summary>
    Task<ChangeSet> GetChangesAsync(string? cursor, CancellationToken ct);

    /// <summary>A cursor meaning "changes from now on", obtained without listing anything.</summary>
    Task<string> GetLatestCursorAsync(CancellationToken ct);

    /// <summary>Direct children of a folder (all pages), including folders.</summary>
    Task<IReadOnlyList<CloudItem>> ListChildrenAsync(string folderId, CancellationToken ct);

    /// <summary>Streams the file bytes from <paramref name="offset"/>; null length = to end.</summary>
    Task<Stream> DownloadAsync(string id, long offset, long? length, CancellationToken ct);

    /// <summary>Creates (existingId null) or overwrites a file. Throws <see cref="CloudConflictException"/> when ifMatch is given and the cloud version differs.</summary>
    Task<CloudItem> UploadAsync(string parentId, string name, Stream content, long length, string? existingId, string? ifMatch, CancellationToken ct);

    Task<CloudItem> CreateFolderAsync(string parentId, string name, CancellationToken ct);

    /// <summary>Rename and/or move. Null newParentId = same parent; null newName = same name.</summary>
    Task<CloudItem> MoveAsync(string id, string? newParentId, string? newName, CancellationToken ct);

    /// <summary>Moves to the provider's recycle bin / trash.</summary>
    Task DeleteAsync(string id, CancellationToken ct);
}

public sealed class CloudConflictException(string id) : Exception($"Cloud item {id} changed remotely")
{
    public string ItemId { get; } = id;
}
