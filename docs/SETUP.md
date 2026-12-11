# Syzygy setup guide

This guide gets the Syzygy server running and connects your OneDrive and Google Drive accounts. The Microsoft and Google consoles change over time, so names may differ slightly from what is written here. Look for the closest match.

You need:
- A Tailscale account, with the server machine and your phone or laptop on the same tailnet.
- A Microsoft account (personal, school or work) and/or a Google account.

Keep a notes file open. You will copy a few values into it. Keep it private: it holds secrets.

---

## 1. Microsoft app ID (for OneDrive, personal and school)

1. Sign in at https://entra.microsoft.com (or portal.azure.com) with your **personal** Microsoft account.
   If it says you have no directory or access, sign up for a free Azure account at https://azure.microsoft.com/free first. It may ask for a card to verify your identity. The app registration itself is free.
2. Go to **App registrations** → **New registration**.
   - **Name:** Syzygy
   - **Supported account types:** **Accounts in any organizational directory and personal Microsoft accounts**
   - **Redirect URI:** leave empty.
3. Click **Register**.
4. Go to **Authentication**. Set **Allow public client flows** to **Yes**, then click **Save**.
5. Optional: under **API permissions**, add Microsoft Graph → Delegated → `Files.ReadWrite.All`, `User.Read`, `offline_access`. Syzygy requests these at sign-in anyway.
6. On the overview page, copy the **Application (client) ID** into your notes as **`MS_CLIENT_ID`**.

That's it. There is no secret, and nothing expires.

---

## 2. Google client (for Google Drive)

1. Go to console.cloud.google.com, sign in, and click the project picker → **New project**. Create it and make sure it is selected.
2. Go to **APIs & Services** → **Library**, search for **Google Drive API**, and click **Enable**.
3. Go to **OAuth consent screen** (Google may call this **Google Auth Platform** → **Branding** / **Audience**).
   - **User type:** **External**.
   - Fill in an app name and your email for the support and contact fields.
   - Add these scopes (Data Access): `https://www.googleapis.com/auth/drive`, `openid`, `email`.
   - Under **Test users**, add your own Google email.
4. Click **Publish app** (Audience → **Publish app** → **In production**).
   **Important:** until you publish, Google sign-in stops working after 7 days.
5. Go to **Credentials** (or **Clients**) → **Create credentials** → **OAuth client ID**.
   - **Application type:** **Desktop app**.
6. Copy the **Client ID** into your notes as **`GOOGLE_CLIENT_ID`** and the **Client secret** as **`GOOGLE_CLIENT_SECRET`**.

When you sign in, Google shows an "unverified app" warning. Click **Advanced**, then **Go to Syzygy**. This is expected for a personal app.

---

## 3. Run the server

On the server machine (Docker and Tailscale installed):

```
mkdir syzygy && cd syzygy
# copy deploy/docker-compose.yml and deploy/.env.example from the repo into this folder
cp .env.example .env
# edit .env with your values (see section 6); BIND_ADDRESS is required
sudo mkdir -p /srv/syzygy-mirror && sudo chown -R 1654:1654 /srv/syzygy-mirror
docker compose up -d
```

Then open `http://<server>:8787` from any device on your tailnet, where `<server>` is the server's Tailscale name or IP (for example `http://100.64.0.1:8787`). Tailscale encrypts the connection, so no certificate is needed.

To run it with Dockhand instead, see section 5.

---

## 4. Add your accounts

Sign in to the web page with `SYZYGY_ADMIN_PASSWORD`.

**Microsoft (OneDrive):**
1. Click **Add OneDrive account**. A code appears.
2. Open **microsoft.com/devicelogin** (the link on the page) on any device, enter the code, sign in, and approve.
3. The page finishes by itself and returns to the account list.

**Google (Google Drive):**
1. Click **Add Google Drive account**, then open the link on the page.
2. Sign in and approve.
3. Your browser then shows a "can't connect" or "site can't be reached" page at 127.0.0.1. That is expected.
4. Copy the whole address from the browser's address bar and paste it into the Syzygy box, then click **Submit**.

Repeat for more accounts. Each account can be personal or school/work.

If the **Add** button is greyed out, the matching value (`MS_CLIENT_ID` or `GOOGLE_CLIENT_ID` / `GOOGLE_CLIENT_SECRET`) is not set on the server. Either provider can be left out.

---

## 5. Deploy with Dockhand

GitHub builds the server image automatically on every push (`ghcr.io/vijaypenmetsa2/syzygy:latest`), so Dockhand only has to pull it. No repo access or build step is needed.

1. **Let Dockhand pull the image.** The repo and image are public, so you normally need no registry login: skip to the next step. Only if the package is private, create a token: on GitHub go to **Settings → Developer settings → Personal access tokens → Tokens (classic) → Generate new token (classic)**, tick only **read:packages**, and copy the token. (Fine-grained tokens don't work with the container registry.) In Dockhand, add a registry: **URL** `ghcr.io`, **username** your GitHub username, **password** the token.
   The image contains only the compiled server, no secrets. If the package is private you need a `read:packages` token; to make it public: GitHub → your profile → **Packages** → `syzygy` → **Package settings** → **Change visibility** → Public.
2. **Prepare the mirror folder** on the server machine (skip if you won't use the mirror):
   ```
   sudo mkdir -p /srv/syzygy-mirror && sudo chown -R 1654:1654 /srv/syzygy-mirror
   ```
3. In Dockhand, **Stacks → Create**, name it `syzygy`, and paste the contents of [`deploy/docker-compose.yml`](../deploy/docker-compose.yml) as the compose file.
4. Add these **stack environment variables** (values from your notes): `SYZYGY_ADMIN_PASSWORD`, `MS_CLIENT_ID`, `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET`, `BIND_ADDRESS`, `MIRROR_HOST_PATH` (e.g. `/srv/syzygy-mirror`).
5. **Deploy.** The container listens on host port **8787**, bound to `BIND_ADDRESS`.
6. **Updating:** after a new push to `main` finishes building on GitHub (the repo's **Actions** tab), click **Pull / Redeploy** on the stack in Dockhand. The database survives because it lives in the `syzygy-data` volume.

Check it works: open `http://<server>:8787` from a device on your tailnet. You should see the Syzygy sign-in page. If not, check the container's logs in Dockhand.

Dockhand's menus may be named slightly differently in your version.

---

## 6. Environment variables

| Variable | What it is |
|---|---|
| `SYZYGY_ADMIN_PASSWORD` | Required. The password for the Syzygy web page. At least 12 characters (shorter or `replace-with…` placeholders are refused at startup); use a long random one (20+). |
| `MS_CLIENT_ID` | Microsoft Application (client) ID from section 1. Leave empty to disable OneDrive. |
| `GOOGLE_CLIENT_ID` | Google OAuth Client ID from section 2. Leave empty to disable Google Drive. |
| `GOOGLE_CLIENT_SECRET` | Google OAuth Client secret from section 2. Leave empty to disable Google Drive. |
| `BIND_ADDRESS` | The server's Tailscale IP from `tailscale ip -4` (e.g. `100.64.0.1`), so port 8787 is reachable only over Tailscale and not your LAN. Required. |
| `MIRROR_HOST_PATH` | Folder on the server machine that the scheduled mirror writes into. It appears as `/mirror` in the container. Must be writable by uid 1654. |
| `SYZYGY_MIRROR_ROOT` | Optional. Mirror target paths entered in the UI must be inside this folder. Default `/mirror`. |
| `SYZYGY_ALLOWED_HOSTS` | Optional. Comma-separated extra hostnames accepted in the `Host` header. IP addresses, `localhost` and `*.ts.net` are always accepted; anything else gets 400 (DNS-rebinding protection). |
| `SYZYGY_KEYS_DIR` | Optional hardening. Where the encryption keys are stored (default `{SYZYGY_DATA}/keys`). Put them on a separate mount so a copy of the database alone cannot decrypt the refresh tokens. |

The database and encryption keys are kept in the Docker named volume `syzygy-data`, so they survive restarts and redeploys.

Keep your notes file private. Anyone with `GOOGLE_CLIENT_SECRET` can act as your Google app.

Removing an account in Syzygy does not revoke Syzygy's access at the provider. If the server may have been compromised, revoke it yourself at account.microsoft.com or myaccount.google.com → Security → third-party apps.

---

## 7. Troubleshooting

- **"Need admin approval" (Microsoft) or "Access blocked" / `admin_policy_enforced` (Google).** Your school or work blocks third-party apps. Only that organization's IT admin can allow Syzygy. Ask them to approve the app. Personal accounts are not affected.
- **Google sign-in stops after 7 days.** The Google app is not published. Set it to **In production** (section 2, step 4), then add the account again.
- **"Missing required environment variable(s)" in the logs.** Set the variables named in the message (at minimum `SYZYGY_ADMIN_PASSWORD`), then redeploy.
- **Can't reach port 8787.** Check that `BIND_ADDRESS` is the server's Tailscale IP (`tailscale ip -4`), that the server and your device are both on the tailnet, and that you're using `http://` and port `:8787`.
- **Container won't start after a reboot ("cannot assign requested address").** Docker started before Tailscale had its IP. Restart the stack once Tailscale is up, or or bind to a different address and block port 8787 from your LAN with your firewall.
