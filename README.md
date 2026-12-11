<div align="center">

# Syzygy

**Your OneDrive and Google Drive in File Explorer — signed in once on your own server, files straight from the cloud.**

[![CI](https://github.com/vijaypenmetsa2/syzygy/actions/workflows/ci.yml/badge.svg)](https://github.com/vijaypenmetsa2/syzygy/actions/workflows/ci.yml)
[![Server image](https://github.com/vijaypenmetsa2/syzygy/actions/workflows/server-image.yml/badge.svg)](https://github.com/vijaypenmetsa2/syzygy/actions/workflows/server-image.yml)
[![License: GPL-3.0](https://img.shields.io/badge/license-GPL--3.0-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-512bd4.svg)](https://dotnet.microsoft.com/)
[![Platform: Windows](https://img.shields.io/badge/platform-Windows-0078d4.svg)](#client)

<table>
<tr>
<td align="center" valign="top"><img src="docs/images/client.png" alt="Syzygy Windows client status window" width="380"><br><sub>Windows client</sub></td>
<td align="center" valign="top"><img src="docs/images/web-home.png" alt="Syzygy server web UI" width="440"><br><sub>Server web UI</sub></td>
</tr>
</table>

</div>

## Why Syzygy

- **Sign in once, on your server.** Microsoft and Google refresh tokens live on a server you run; each PC just pairs with a code.
- **Native Explorer integration.** Drives appear in the Explorer sidebar with on-demand files, like OneDrive: browse everything, download only what you open.
- **Fast edits.** Saved changes start uploading about a second after the file closes.
- **Your files never touch the server.** The server only issues short-lived access tokens; the client talks to Microsoft Graph and Google Drive directly.
- **Many accounts.** Personal, work and school OneDrive, and Google Drive, side by side.
- **Optional server-side mirror.** Copy an account to a folder on the server on a schedule, for backups.

## How it works

```mermaid
flowchart LR
    subgraph PC["Windows PC"]
        C["Syzygy.Client<br/>sync folder in Explorer"]
    end
    subgraph SRV["Your server (Docker + Tailscale)"]
        S["Syzygy.Server<br/>holds refresh tokens"]
    end
    C -- "pair, short-lived tokens" --> S
    C == "file bytes, direct" ==> D["OneDrive / Google Drive APIs"]
    S -. "scheduled mirror (optional)" .-> D
```

The server is reached over [Tailscale](https://tailscale.com/), which encrypts the link, so no public URL or HTTPS setup is needed. Details in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Features

- OneDrive (personal and work/school, via Microsoft Graph) and Google Drive; multiple accounts per provider
- Cloud Files API sync root: placeholders, "Always keep on this device", "Free up space"
- Conflict-safe uploads: your local copy is kept as `name (PCNAME conflict).ext`, never overwritten
- Google Docs/Sheets/Slides appear as `.url` shortcuts
- Web UI (dark, accessible, no JS framework) for accounts, devices, pairing codes and mirror jobs
- Mirror safety checks: target must be under the mirror root, no symlinks, and mass deletions are refused

<table align="center">
<tr>
<td align="center" valign="bottom"><img src="docs/images/web-login.png" alt="Sign-in page" height="260"><br><sub>Sign in</sub></td>
<td align="center" valign="bottom"><img src="docs/images/web-device-code.png" alt="Adding a OneDrive account with a device code" height="260"><br><sub>Add a OneDrive account</sub></td>
<td align="center" valign="bottom"><img src="docs/images/web-mobile.png" alt="Web UI on a phone" height="260"><br><sub>On a phone</sub></td>
</tr>
</table>

## Quick start

### Server

1. Create the Microsoft and Google app credentials: [docs/SETUP.md](docs/SETUP.md).
2. Start the container (or use Dockhand, see [docs/SETUP.md](docs/SETUP.md#5-deploy-with-dockhand)):
   ```bash
   cd deploy
   cp .env.example .env
   # edit .env: BIND_ADDRESS (the server's Tailscale IP, required), an admin password of 12+ characters, client IDs
   sudo mkdir -p /srv/syzygy-mirror && sudo chown -R 1654:1654 /srv/syzygy-mirror   # container runs as uid 1654
   docker compose up -d
   ```
   The public image `ghcr.io/vijaypenmetsa2/syzygy:latest` (amd64 and arm64) is built by GitHub Actions on every relevant push to `main`.
3. Open `http://<server>:8787` from any device on your tailnet and sign in with `SYZYGY_ADMIN_PASSWORD`.

### Client

1. Download **[SyzygySetup.exe](https://github.com/vijaypenmetsa2/syzygy/releases/latest/download/SyzygySetup.exe)** from the latest release and run it. No admin prompt: it installs per user to `%LOCALAPPDATA%\Programs\Syzygy` and starts Syzygy. Running a newer setup upgrades in place. Windows 10 1809 or later, x64.
   - SmartScreen may warn because the installer is not code-signed: choose **More info**, then **Run anyway**.
   - Building from source instead: run `powershell -File publish-client.ps1` (add `-Installer` to also compile the setup with Inno Setup 6). It installs the exe to the same folder; quit Syzygy from the tray before updating.
2. The status window opens on first run. Enter the server URL and a pairing code from the web UI, and pair. Plain `http://` is accepted silently only for localhost and Tailscale addresses (`*.ts.net`, `100.64.0.0/10`); anything else asks you to confirm, because the device token would travel unencrypted.
3. The **Syzygy** folder (`%USERPROFILE%\Syzygy`) appears in the Explorer sidebar, with one folder per account, e.g. `OneDrive - alex@contoso.com`.

The client then starts at Windows sign-in (only registered when the exe is outside OneDrive; changeable in Status / Settings). Settings live in `%LOCALAPPDATA%\Syzygy\settings.json`; the poll interval is 5 s by default, 2.5 s minimum.

<details>
<summary>Uninstall the client</summary>

Uninstall **Syzygy** in Settings, Apps. This quits the app, removes the Explorer sync root and the start-at-login entry. Your files in `%USERPROFILE%\Syzygy` stay. Delete `%LOCALAPPDATA%\Syzygy` to forget the server pairing.

If you built from source: quit Syzygy from the tray, run `Syzygy.Client.exe --unregister`, then delete `%LOCALAPPDATA%\Programs\Syzygy`.
</details>

## Configuration

Set in `deploy/.env` (full reference in [docs/SETUP.md](docs/SETUP.md#6-environment-variables)).

| Variable | Purpose |
| --- | --- |
| `SYZYGY_ADMIN_PASSWORD` | Required. Web UI password, 12+ characters. |
| `BIND_ADDRESS` | Required. The server's Tailscale IP, so port 8787 is not exposed on your LAN. |
| `MS_CLIENT_ID` | Enables OneDrive (public client, no secret). |
| `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET` | Enable Google Drive (Desktop-app client). |
| `MIRROR_HOST_PATH`, `SYZYGY_MIRROR_ROOT` | Where the mirror writes (`/mirror` in the container). |
| `SYZYGY_ALLOWED_HOSTS`, `SYZYGY_KEYS_DIR` | Optional: extra `Host` names; separate mount for encryption keys. |

## Security

- Refresh tokens are encrypted at rest; access tokens are short-lived and handed only to paired devices (only a SHA-256 of each device token is stored).
- The client sends tokens only to Microsoft and Google endpoints; file bytes never pass through the server.
- Bind the server to your Tailscale IP (`BIND_ADDRESS`); use a long admin password; treat the `syzygy-data` volume as secret.
- Removing an account in Syzygy does not revoke access at the provider. If the server may be compromised, also revoke it at account.microsoft.com and myaccount.google.com.

Report vulnerabilities privately: see [SECURITY.md](SECURITY.md).

## Project layout

```
src/Syzygy.Core      provider abstraction, OneDrive and Google Drive implementations
src/Syzygy.Server    web UI, OAuth, device API, pairing, scheduled mirror
src/Syzygy.Client    Windows tray app and Cloud Files sync engine
tests/               xunit tests for Core, Server and Client
deploy/              Dockerfile, docker-compose.yml, .env.example
docs/                SETUP.md, ARCHITECTURE.md, images/
```

## Development

Requires the .NET 10 SDK. The client targets Windows.

```
dotnet build -c Release
dotnet test -c Release
```

CI runs the same two commands on Windows for every push and pull request.

## Roadmap

- More cloud providers
- macOS and Linux clients

## License

[GPL-3.0](LICENSE)
