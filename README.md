# Syzygy

Syzygy is a self-hosted sign-in broker for OneDrive and Google Drive, plus a Windows client that shows those drives in File Explorer like OneDrive does. The server holds the refresh tokens and hands out short-lived access tokens over Tailscale. **File bytes never pass through the server:** the client talks to Microsoft Graph and Google Drive directly.

```
 Windows PC                        Your server (Docker + Tailscale)
 +----------------+  pair, tokens  +----------------------+
 | Syzygy.Client  | -------------> | Syzygy.Server        |
 | (sync folder)  |                | holds refresh tokens |
 +-------+--------+                +----------------------+
         | file bytes, direct
         v
 OneDrive / Google Drive APIs
```

## Server setup

1. Follow [docs/SETUP.md](docs/SETUP.md) to create the Microsoft and Google app credentials.
2. Configure and start the container (or use **Dockhand**, see [docs/SETUP.md](docs/SETUP.md#5-deploy-with-dockhand)):
   ```
   docker login ghcr.io -u <github-username>   # classic token with read:packages; the image is private
   cd deploy
   cp .env.example .env
   # edit .env with your values, including BIND_ADDRESS (the server's Tailscale IP)
   sudo mkdir -p /srv/syzygy-mirror && sudo chown -R 1654:1654 /srv/syzygy-mirror   # the container runs as uid 1654
   docker compose up -d
   ```
   The image `ghcr.io/vijaypenmetsa2/syzygy:latest` is built by GitHub Actions on every push to `main`.
3. Open `http://<server>:8787` (the server's Tailscale name or IP) in a browser on any device on your tailnet and sign in with `SYZYGY_ADMIN_PASSWORD`. Tailscale encrypts the connection, so no HTTPS setup is needed.

The server listens on host port **8787**, bound to `BIND_ADDRESS` (set it to the server's Tailscale IP so the port is not exposed on your LAN). The database and keys live in the `syzygy-data` named volume; the mirror writes to `MIRROR_HOST_PATH`, which appears as `/mirror` inside the container — mirror target paths entered in the web UI must be under `/mirror`.

## Client setup

1. Build the client: `powershell -File publish-client.ps1`. This writes `dist\client\Syzygy.Client.exe`.
2. Run `dist\client\Syzygy.Client.exe`.
3. Open the tray icon, then **Status / Settings...**. Enter the server URL and the pairing code from the server's web UI, then pair.
4. The sync folder `%USERPROFILE%\Syzygy` appears as **Syzygy** in the Explorer sidebar. Each account is a folder inside it, such as `OneDrive - you@example.com`.

After the first successful pairing, the client starts when you sign in to Windows. You can change this in Status / Settings.

### Settings

Settings are stored in `%LOCALAPPDATA%\Syzygy\settings.json`. The poll interval can be set in Status / Settings. The minimum is 2.5 seconds and the default is 5.

### Uninstalling the client

1. In Status / Settings, uncheck **Start Syzygy when I sign in to Windows**. This removes the Run key.
2. Quit Syzygy from the tray icon.
3. Run `Syzygy.Client.exe --unregister`. This disconnects and unregisters the sync root. Files in the sync folder are left in place.
4. Delete the `dist\client` folder.

## Project layout

```
src/Syzygy.Core      provider abstraction, OneDrive and Google Drive implementations
src/Syzygy.Server    web UI, OAuth, device API, pairing, scheduled mirror
src/Syzygy.Client    Windows tray app and Cloud Files sync engine
tests/               xunit tests for Core, Server and Client
deploy/              Dockerfile, docker-compose.yml, .env.example
docs/SETUP.md        credential and Tailscale setup
DESIGN.md            design spec
```

## Running tests

```
dotnet test
```

Run from the repository root. The client tests target Windows.
