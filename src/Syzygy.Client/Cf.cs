using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Vanara.PInvoke;
using static Vanara.PInvoke.CldApi;

namespace Syzygy.Client;

/// <summary>Thin helpers over the Cloud Files placeholder APIs (CfCreatePlaceholders / CfUpdatePlaceholder / pin / hydrate / state).</summary>
public static class Cf
{
    const FileAttributes AttrPinned = (FileAttributes)0x00080000; // FILE_ATTRIBUTE_PINNED

    public sealed record NewItem(string Name, bool IsFolder, long Size, DateTimeOffset Created, DateTimeOffset Modified, string Identity, bool ReadOnly);

    public static byte[] IdentityBytes(string accountId, string cloudId) => Encoding.UTF8.GetBytes($"{accountId}|{cloudId}");

    /// <summary>"{accountId}|{cloudId}" (cloud ids may contain '|', account ids are GUID-like) or null.</summary>
    public static (string AccountId, string CloudId)? ParseIdentity(byte[] id)
    {
        var s = Encoding.UTF8.GetString(id);
        var i = s.IndexOf('|');
        return i <= 0 ? null : (s[..i], s[(i + 1)..]);
    }

    static FILETIME Ft(DateTimeOffset t)
    {
        var v = Pure.ToFileTime(t);
        return new FILETIME { dwLowDateTime = unchecked((int)(v & 0xFFFFFFFF)), dwHighDateTime = (int)(v >> 32) };
    }

    static CF_FS_METADATA Metadata(long size, DateTimeOffset created, DateTimeOffset modified, FileFlagsAndAttributes attrs) => new()
    {
        BasicInfo = { CreationTime = Ft(created), LastWriteTime = Ft(modified), LastAccessTime = Ft(modified), ChangeTime = Ft(modified), FileAttributes = attrs },
        FileSize = size,
    };

    /// <summary>
    /// Creates dehydrated, in-sync placeholders directly under <paramref name="parentDir"/>.
    /// Folders are created with on-demand population disabled (we always populate fully).
    /// Returns one HRESULT per item (already-exists is a success the caller may treat specially).
    /// </summary>
    public static HRESULT[] CreatePlaceholders(string parentDir, IReadOnlyList<NewItem> items)
    {
        var results = new HRESULT[items.Count];
        const int batch = 1000;
        for (var start = 0; start < items.Count; start += batch)
        {
            var count = Math.Min(batch, items.Count - start);
            var arr = new CF_PLACEHOLDER_CREATE_INFO[count];
            var ids = new IntPtr[count];
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var it = items[start + i];
                    var idBytes = Encoding.UTF8.GetBytes(it.Identity);
                    ids[i] = Marshal.AllocHGlobal(idBytes.Length);
                    Marshal.Copy(idBytes, 0, ids[i], idBytes.Length);
                    var attrs = it.IsFolder ? FileFlagsAndAttributes.FILE_ATTRIBUTE_DIRECTORY
                        : it.ReadOnly ? FileFlagsAndAttributes.FILE_ATTRIBUTE_READONLY : FileFlagsAndAttributes.FILE_ATTRIBUTE_NORMAL;
                    arr[i] = new CF_PLACEHOLDER_CREATE_INFO
                    {
                        RelativeFileName = it.Name,
                        FsMetadata = Metadata(it.IsFolder ? 0 : it.Size, it.Created, it.Modified, attrs),
                        FileIdentity = ids[i],
                        FileIdentityLength = (uint)idBytes.Length,
                        Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC
                            | (it.IsFolder ? CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_DISABLE_ON_DEMAND_POPULATION : 0),
                    };
                }
                var hr = CfCreatePlaceholders(parentDir, arr, CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE, out var processed);
                // Entries past 'processed' were never attempted (e.g. parent not under the sync root): report the overall failure.
                for (var i = 0; i < count; i++)
                    results[start + i] = i < processed ? arr[i].Result : (hr.Failed ? hr : new HRESULT(unchecked((int)0x80004005)));
            }
            finally { foreach (var p in ids) if (p != IntPtr.Zero) Marshal.FreeHGlobal(p); }
        }
        return results;
    }

    /// <summary>
    /// CfOpenFileWithOplock returns a *protected* handle; the other Cf* calls need the Win32 handle behind it,
    /// referenced for the duration of the call (passing the protected handle directly fails with "handle is invalid").
    /// </summary>
    sealed class Handle : IDisposable
    {
        readonly SafeHCFFILE _protected;
        public readonly HFILE Win32;
        public Handle(string path, bool write)
        {
            CfOpenFileWithOplock(path, write ? CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS : CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_NONE, out _protected).ThrowIfFailed();
            if (!CfReferenceProtectedHandle(_protected)) { _protected.Dispose(); throw new IOException($"Oplock broken while opening {path}"); }
            Win32 = CfGetWin32HandleFromProtectedHandle(_protected);
        }
        public static implicit operator HFILE(Handle h) => h.Win32;
        public void Dispose()
        {
            CfReleaseProtectedHandle(_protected);
            _protected.Dispose();
        }
    }

    static Handle Open(string path, bool write) => new(path, write);

    /// <summary>True only for a placeholder that is currently in sync (no unsynced local changes).</summary>
    public static bool IsInSync(string path)
    {
        try
        {
            using var h = Open(path, false);
            return CfGetPlaceholderInfo<CF_PLACEHOLDER_STANDARD_INFO>(h).InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC;
        }
        catch { return false; }
    }

    const FileAttributes AttrRecall = (FileAttributes)(0x00040000 | 0x00400000); // RECALL_ON_OPEN | RECALL_ON_DATA_ACCESS

    /// <summary>Placeholders carry the reparse attribute; plain files do not. Symlinks and junctions are reparse points too but never ours.</summary>
    public static bool IsPlaceholder(string path, FileAttributes a) => (a & FileAttributes.ReparsePoint) != 0 && !Pure.IsLink(path);

    /// <summary>Dehydrated or partially hydrated: cannot hold unsynced local edits.</summary>
    public static bool IsDehydrated(FileAttributes a) => (a & AttrRecall) != 0;

    /// <summary>The identity stored in a placeholder, or null (not a placeholder / unreadable / not ours).</summary>
    public static (string AccountId, string CloudId)? ReadIdentity(string path)
    {
        const int size = 8192, lengthOffset = 56, identityOffset = 60; // CF_PLACEHOLDER_STANDARD_INFO layout
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            using var h = Open(path, false);
            CfGetPlaceholderInfo(h, CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_STANDARD, buf, size, out _).ThrowIfFailed();
            var len = Marshal.ReadInt32(buf, lengthOffset);
            if (len <= 0 || len > size - identityOffset) return null;
            var bytes = new byte[len];
            Marshal.Copy(buf + identityOffset, bytes, 0, len);
            return ParseIdentity(bytes);
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>Turns a plain file/folder into a placeholder keeping its data (not dehydrated), optionally marking it in sync.</summary>
    public static void ConvertToPlaceholder(string path, string accountId, string cloudId, bool inSync)
    {
        var id = IdentityBytes(accountId, cloudId);
        var p = Marshal.AllocHGlobal(id.Length);
        try
        {
            Marshal.Copy(id, 0, p, id.Length);
            using var h = Open(path, true);
            CfConvertToPlaceholder(h, p, (uint)id.Length,
                inSync ? CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC : CF_CONVERT_FLAGS.CF_CONVERT_FLAG_NONE, out _, IntPtr.Zero).ThrowIfFailed();
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    public static void SetInSync(string path, bool inSync)
    {
        using var h = Open(path, true);
        long usn = 0;
        CfSetInSyncState(h, inSync ? CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC : CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_NOT_IN_SYNC,
            CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE, ref usn).ThrowIfFailed();
    }

    /// <summary>Placeholder -> plain file, keeping the data (must be hydrated).</summary>
    public static void Revert(string path)
    {
        using var h = Open(path, true);
        CfRevertPlaceholder(h, CF_REVERT_FLAGS.CF_REVERT_FLAG_NONE, IntPtr.Zero).ThrowIfFailed();
    }

    public static bool IsPinned(string path)
    {
        try { return (File.GetAttributes(path) & AttrPinned) != 0; }
        catch { return false; }
    }

    /// <summary>
    /// Updates size/times and dehydrates, but only if the file is in sync (VERIFY_IN_SYNC makes the call fail otherwise,
    /// so unsynced local edits are never discarded).
    /// </summary>
    public static void UpdateAndDehydrate(string path, long size, DateTimeOffset created, DateTimeOffset modified)
    {
        using var h = Open(path, true);
        var md = Metadata(size, created, modified, 0);
        long usn = 0;
        CfUpdatePlaceholder(h, in md, IntPtr.Zero, 0, null, 0,
            CF_UPDATE_FLAGS.CF_UPDATE_FLAG_VERIFY_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE,
            ref usn, IntPtr.Zero).ThrowIfFailed();
    }

    public static void Pin(string path)
    {
        using var h = Open(path, true);
        CfSetPinState(h, CF_PIN_STATE.CF_PIN_STATE_PINNED, CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE, IntPtr.Zero).ThrowIfFailed();
    }

    /// <summary>Downloads the whole file now (blocks; FETCH_DATA callbacks do the work).</summary>
    public static void Hydrate(string path)
    {
        using var h = Open(path, false);
        CfHydratePlaceholder(h, 0, -1, CF_HYDRATE_FLAGS.CF_HYDRATE_FLAG_NONE, IntPtr.Zero).ThrowIfFailed();
    }
}
