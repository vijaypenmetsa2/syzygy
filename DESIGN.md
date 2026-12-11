# Syzygy — design spec

Self-hosted sign-in broker for cloud drives + a Windows client that shows them in File Explorer like OneDrive.

**Core rule: file bytes never pass through the server.** The server holds refresh tokens and hands the client short-lived access tokens over Tailscale. The client talks to Microsoft Graph / Google Drive directly.

Providers now: OneDrive (personal + work, via Microsoft Graph) and Google Drive. Multiple accounts per provider.

## Repo layout

```
Syzygy.slnx
src/Syzygy.Core      net10.0                         provider abstraction + OneDrive/Google implementations (raw HttpClient + System.Text.Json, no vendor SDKs)
src/Syzygy.Server    net10.0 (ASP.NET Core)          web UI, OAuth, token API, pairing, scheduled mirror
src/Syzygy.Client    net10.0-windows10.0.19041.0     WinForms tray app + Cloud Files API sync engine
tests/Syzygy.Core.Tests   xunit
deploy/              Dockerfile, docker-compose.yml
```

Rules for everyone: no dependency unless it saves real code (allowed: Microsoft.Data.Sqlite, Vanara.PInvoke.CldApi, xunit). Nullable enabled. Keep it small.

## Syzygy.Core contract (src/Syzygy.Core/ICloudDrive.cs — fixed, do not change without the lead)

See the file. Summary:
- `ICloudDrive` per account: `GetRootAsync`, `GetChangesAsync(cursor)` (null cursor = full listing; returns new cursor), `DownloadAsync(id, offset, length)`, `UploadAsync(...)` with optimistic concurrency (`ifMatch` version → `CloudConflictException`), `CreateFolderAsync`, `MoveAsync`, `DeleteAsync` (to recycle bin / trash).
- `CloudItem.Version` = the content version tag (OneDrive `cTag`/`eTag`, Google `version`/`md5Checksum`) used for echo suppression and conflicts.
- Google native docs (`application/vnd.google-apps.*`) come back with `IsNativeDoc = true`, `WebUrl` set, `Size = 0`. Clients show them as `.url` shortcut files; the mirror writes `.url` files.
- Google items with several parents: use the first parent.
- Access tokens come from an `IAccessTokenSource`; on HTTP 401 the drive calls `GetAccessTokenAsync(forceRefresh: true)` once and retries.
- Retry 429/503 honoring `Retry-After` (max 5 tries, exponential backoff).
- `CloudDriveFactory.Create(ProviderKind, IAccessTokenSource, HttpClient)`.

### OneDrive (Graph v1.0)
- Root: `GET /me/drive/root`. Changes: `GET /me/drive/root/delta` (cursor = the `@odata.deltaLink` URL; follow `@odata.nextLink`; 410 → full resync with `FullResync = true`). Deleted items have the `deleted` facet. Skip the root item itself in results.
- Download: `GET /me/drive/items/{id}/content` with `Range` header.
- Upload: ≤ 4 MiB → `PUT /me/drive/items/{parentId}:/{name}:/content` (or `/items/{id}/content` for existing). Larger → `createUploadSession` and 10 MiB chunks (multiple of 320 KiB). `If-Match: {eTag}` when `ifMatch` given; 412 → `CloudConflictException`.
- Delete → `DELETE /me/drive/items/{id}` (goes to recycle bin).

### Google Drive (v3)
- Root: `GET /drive/v3/files/root`. Full list: `files.list` with `q=trashed=false`, `fields` incl. `id,name,mimeType,parents,size,modifiedTime,createdTime,version,md5Checksum,webViewLink`, pageSize 1000. Cursor: `changes.getStartPageToken` taken BEFORE the full list; incremental via `changes.list` (`includeRemoved=true`, `restrictToMyDrive=true`). Removed or trashed → delete.
- Download: `GET /drive/v3/files/{id}?alt=media` with `Range`.
- Upload: resumable upload (`uploadType=resumable`), 8 MiB chunks. Google has no If-Match on media upload: when `ifMatch` given, GET the file's `version` first and throw `CloudConflictException` if different (small race accepted; `shortcut:` comment).
- Delete → `PATCH files/{id}` with `trashed=true`.

## Server (Syzygy.Server)

Config (env vars): `SYZYGY_PUBLIC_URL` (e.g. `https://syzygy.tailnet-xyz.ts.net`, used for OAuth redirect URIs), `SYZYGY_ADMIN_PASSWORD`, `MS_CLIENT_ID`, `MS_CLIENT_SECRET`, `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET`, `SYZYGY_DATA` (default `/data`). Listens on HTTP :8080; HTTPS is provided by `tailscale serve` in front.

Storage: SQLite `{SYZYGY_DATA}/syzygy.db` via Microsoft.Data.Sqlite (plain SQL, no EF). Refresh tokens encrypted with ASP.NET Data Protection, keys persisted in `{SYZYGY_DATA}/keys`.

Tables: `accounts(id TEXT PK, kind TEXT, display_name TEXT, email TEXT, refresh_token_enc TEXT, created_utc TEXT)`, `devices(id TEXT PK, name TEXT, token_hash TEXT, created_utc, last_seen_utc)`, `pairing_codes(code TEXT PK, expires_utc)`, `mirror_jobs(account_id TEXT PK, target_path TEXT, interval_minutes INT, enabled INT, cursor TEXT, last_run_utc, last_status TEXT)`, `mirror_items(account_id, cloud_id, rel_path, version, is_folder, PK(account_id, cloud_id))`.

Web UI (Razor Pages or plain HTML from minimal APIs, no JS framework; must be accessible: labels, focusable buttons): cookie login with the admin password → accounts list (add OneDrive / add Google / remove), devices list (generate pairing code, revoke), mirror jobs (target path, interval ≥ 1 min, enable, last run/status, "run now").

OAuth:
- Microsoft: authority `https://login.microsoftonline.com/common/oauth2/v2.0/`, scopes `offline_access Files.ReadWrite.All User.Read`, redirect `{PUBLIC_URL}/auth/onedrive/callback`. Microsoft rotates refresh tokens: always store the new one.
- Google: `https://accounts.google.com/o/oauth2/v2/auth`, scopes `https://www.googleapis.com/auth/drive openid email`, `access_type=offline&prompt=consent`, redirect `{PUBLIC_URL}/auth/google/callback`.
- `state` parameter = random, bound to the login cookie (CSRF). PKCE for both.

Device API (JSON, `Authorization: Bearer {deviceToken}`; only SHA-256 of the token is stored):
- `POST /api/pair` `{ "code": "ABCD-1234", "deviceName": "DESKTOP-1" }` → `{ "deviceToken": "..." }`. Codes: single use, 10 min expiry, generated in the UI. Rate-limit failed attempts.
- `GET /api/accounts` → `[{ "id", "kind": "OneDrive"|"GoogleDrive", "displayName", "email" }]`
- `POST /api/accounts/{id}/token` → `{ "accessToken", "expiresUtc" }`. Server caches access tokens per account and returns the cached one if > 5 min left; refresh is serialized per account (SemaphoreSlim) so concurrent callers never race the rotating refresh token. If refresh fails with invalid_grant → 409 `{ "error": "reauth_required" }` and the UI flags the account.
- `GET /healthz`.

Mirror: a BackgroundService ticking every 30 s runs due jobs (one at a time per account) using `ICloudDrive.GetChangesAsync` with the stored cursor; writes into `target_path/<relative path>`, deletes what was deleted in the cloud, writes to a temp file then moves into place. Status logged in `mirror_jobs.last_status`.

## Client (Syzygy.Client)

- Single instance (named mutex), tray icon (NotifyIcon) with menu: Open folder, Settings/status window, Pause sync, Quit. Starts at login via `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.
- Settings `%LOCALAPPDATA%\Syzygy\settings.json`: `serverUrl`, `deviceToken` (DPAPI `ProtectedData`, CurrentUser), `pollIntervalSeconds` (double, **min 2.5**, default 5), `syncRootPath` (default `%USERPROFILE%\Syzygy`). Window: server URL + pairing code → Pair; poll interval; per-account status; recent activity list.
- `ServerTokenSource : IAccessTokenSource` calls the device API; caches token until 2 min before expiry.
- State: SQLite `%LOCALAPPDATA%\Syzygy\state.db`: `items(account_id, cloud_id, parent_cloud_id, rel_path, version, size, is_folder, PK(account_id, cloud_id))`, `cursors(account_id PK, cursor)`.

### Cloud Files API (read path)
- ONE sync root at `syncRootPath`, registered with `Windows.Storage.Provider.StorageProviderSyncRootManager` (id `Syzygy!{userSid}!Default`, display name "Syzygy", hydration policy Full, population policy AlwaysFull, InSyncPolicy default, icon from the exe) → appears in the Explorer navigation pane. Connect with `CfConnectSyncRoot` (Vanara.PInvoke.CldApi) registering FETCH_DATA, CANCEL_FETCH_DATA, NOTIFY_DELETE, NOTIFY_RENAME callbacks.
- Top-level folder per account: `OneDrive - {email}` / `Google Drive - {email}`. Placeholder `FileIdentity` = UTF-8 `"{accountId}|{cloudId}"`.
- First sync: full listing → `CfCreatePlaceholders` for the whole tree (dehydrated). Then poll `GetChangesAsync` every `pollIntervalSeconds` per account: create / update (`CfUpdatePlaceholder` with `CF_UPDATE_FLAG_DEHYDRATE` when content version changed and the local file is in sync) / move / delete placeholders.
- FETCH_DATA → download the requested range directly from the cloud, `CfExecute` TRANSFER_DATA in ≤ 4 MiB chunks with progress. Native Google docs hydrate to `[InternetShortcut]\r\nURL={WebUrl}\r\n`, named `{name}.url`, read-only.
- "Always keep on this device" / "Free up space" come free from the platform (pin state + hydration policy); honor pinned files by hydrating them after create/update.

### Write path (must feel like OneDrive: fast)
- `FileSystemWatcher` on the sync root + `CfGetPlaceholderState`/in-sync state to find local creates and edits. Debounce 750 ms after the last write; upload once the file can be opened with `FileShare.Read` exclusively for writing (i.e., writer closed). Uploads start immediately — no polling.
- Ignore: `~$*`, `*.tmp`, `~*.tmp`, `.~lock.*`, `desktop.ini`, `Thumbs.db`, hidden temp files. Office save = write temp → rename over original: treat the final rename target as an edit of the original cloud item (same cloud id) using its stored version as `ifMatch`.
- After upload: convert/update to placeholder in-sync with new identity + version; record the version so the next delta echo is ignored.
- NOTIFY_RENAME / NOTIFY_DELETE callbacks → `MoveAsync` / `DeleteAsync` in the cloud, then acknowledge. New folders → `CreateFolderAsync`.
- Conflict (`CloudConflictException`, or remote changed while local is dirty): rename local file to `{name} ({MACHINENAME} conflict).{ext}`, upload it as a new file, then pull the remote version. Never lose data.
- Status icons come from in-sync state: mark not-in-sync while pending, in-sync after success.
- Upload queue: per-path coalescing, 4 parallel uploads, retry with backoff, survives restart (pending rows in state.db).
- `Syzygy.Client.exe --unregister` disconnects and unregisters the sync root.
