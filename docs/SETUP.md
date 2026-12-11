# Syzygy setup guide

This guide walks you through getting the Syzygy server ready on your own machine. You will do three things: give the server a private HTTPS address, register Syzygy with Microsoft and Google, and set a few settings. The Microsoft and Google consoles change over time, so button names may differ slightly from what is written here. Look for the closest match.

Before you start, have these ready:
- A Tailscale account, with the server machine and your phone or laptop signed in to the same tailnet.
- Access to a Microsoft account (personal or work) and a Google account.

Keep a notes file open. You will copy several values into it and need them later.

---

## 1. Tailscale HTTPS name for the server

Syzygy needs an HTTPS address. Tailscale can give your server one for free, and it is only reachable from devices on your tailnet. Nothing is exposed to the internet.

1. Open the Tailscale admin console (login.tailscale.com) and go to the **DNS** page.
2. Turn on **MagicDNS**.
3. On the same page, turn on **HTTPS Certificates**.
4. On the server machine, open a terminal and run:
   ```
   tailscale serve --bg 8787
   ```
   This makes `https://<machine>.<tailnet>.ts.net` forward to port 8787 on the server, where the Syzygy container listens.
5. Find your full address. It looks like `https://syzygy-server.tail1234.ts.net`. Write it in your notes file.

This address is your **`SYZYGY_PUBLIC_URL`**. Use it exactly as shown, with `https://` at the start and no slash at the end. You will paste it into the Microsoft and Google steps below.

Note: `tailscale serve` is private to your tailnet. Do not use `tailscale funnel`, which would make the server public.

---

## 2. Microsoft (OneDrive) app registration

1. Go to the Azure portal (portal.azure.com) and sign in.
2. Search for **Microsoft Entra ID** and open it.
3. Go to **App registrations** and click **New registration**.
4. Fill in the form:
   - **Name:** Syzygy (any name works).
   - **Supported account types:** choose **Accounts in any organizational directory and personal Microsoft accounts**.
   - **Redirect URI:** set the platform to **Web** and enter:
     `{SYZYGY_PUBLIC_URL}/auth/onedrive/callback`
     For example: `https://syzygy-server.tail1234.ts.net/auth/onedrive/callback`
5. Click **Register**.
6. On the app's overview page, copy the **Application (client) ID**. Save it in your notes as **`MS_CLIENT_ID`**.
7. Go to **Certificates & secrets**, then **New client secret**. Give it a description and pick an expiry.
8. Copy the secret **Value** right away. It is shown only once. Save it as **`MS_CLIENT_SECRET`**.
   **Important:** the secret expires. Set a calendar reminder for a few weeks before the expiry date. When it expires, OneDrive sign-in stops working until you make a new secret and update `MS_CLIENT_SECRET`.
9. Go to **API permissions**, click **Add a permission**, choose **Microsoft Graph**, then **Delegated permissions**. Add these three:
   - `Files.ReadWrite.All`
   - `User.Read`
   - `offline_access`

   If the console asks for admin consent, you can skip it for a personal account.

---

## 3. Google Drive OAuth client

1. Go to the Google Cloud console (console.cloud.google.com) and sign in.
2. Click the project picker at the top and choose **New project**. Give it a name and create it. Make sure it is selected.
3. Go to **APIs & Services**, then **Library**. Search for **Google Drive API** and click **Enable**.
4. Go to **APIs & Services**, then **OAuth consent screen**.
   - **User type:** choose **External**, then create.
   - Fill in the app name and your email for the support and contact fields.
   - On the **Scopes** step, add these scopes:
     - `https://www.googleapis.com/auth/drive`
     - `openid`
     - `email`
   - On the **Test users** step, add your own Google email address.
5. Go to **Credentials**, click **Create credentials**, then **OAuth client ID**.
   - **Application type:** **Web application**.
   - **Authorized redirect URIs:** add
     `{SYZYGY_PUBLIC_URL}/auth/google/callback`
     For example: `https://syzygy-server.tail1234.ts.net/auth/google/callback`
6. Click **Create**. Copy the **Client ID** into your notes as **`GOOGLE_CLIENT_ID`** and the **Client secret** as **`GOOGLE_CLIENT_SECRET`**.

**Important: publish the app or your Google sign-in will stop working after 7 days.**
While the OAuth consent screen's publishing status is **Testing**, Google refresh tokens expire after 7 days. Go back to the **OAuth consent screen** page and click **Publish app** so the status becomes **In production**.

For personal use you do not need Google's verification process. When you sign in, Google will show an "unverified app" warning. Click **Advanced**, then continue to the app.

---

## 4. Environment variables

Set these on the server container before you start it. See the README for running the server.

| Variable | What it is |
|---|---|
| `SYZYGY_PUBLIC_URL` | Your Tailscale HTTPS address from step 1, for example `https://syzygy-server.tail1234.ts.net`. No trailing slash. |
| `SYZYGY_ADMIN_PASSWORD` | The password you type to log in to the Syzygy web page. Use a long random one, such as a generated password of 20 or more characters. |
| `MS_CLIENT_ID` | Microsoft Application (client) ID from step 2. |
| `MS_CLIENT_SECRET` | Microsoft client secret value from step 2. Expires, so renew it before the date you set. |
| `GOOGLE_CLIENT_ID` | Google OAuth Client ID from step 3. |
| `GOOGLE_CLIENT_SECRET` | Google OAuth Client secret from step 3. |
| `MIRROR_HOST_PATH` | Folder on the server machine that the scheduled mirror writes into. It appears as `/mirror` inside the container. Must be writable by uid 1654: `sudo chown -R 1654:1654 /path/to/folder`. |

The database and encryption keys are kept in the Docker named volume `syzygy-data`, so they survive restarts and redeploys.

Keep your notes file private. It holds secrets, and anyone with `MS_CLIENT_SECRET` or `GOOGLE_CLIENT_SECRET` can act as your app.

---

## 5. Deploy with Dockhand

Dockhand can build and run Syzygy straight from the GitHub repo, and redeploy when you push changes.

1. **Give Dockhand access to the private repo.** On GitHub go to **Settings â†’ Developer settings â†’ Personal access tokens â†’ Fine-grained tokens â†’ Generate new token**. Limit it to the `syzygy` repository with **Contents: Read-only**. Copy the token.
2. **Prepare the mirror folder** on the server machine (skip if you won't use the mirror):
   ```
   sudo mkdir -p /srv/syzygy-mirror && sudo chown -R 1654:1654 /srv/syzygy-mirror
   ```
3. In Dockhand, open **Stacks â†’ Create â†’ From Git**, and add the repository:
   - **URL:** `https://github.com/vijaypenmetsa2/syzygy.git`
   - **Authentication:** username = your GitHub username, password/token = the token from step 1.
   - **Branch:** `main`
   - **Compose path:** `deploy/docker-compose.yml`
4. Add these **stack environment variables** (values from your notes): `SYZYGY_PUBLIC_URL`, `SYZYGY_ADMIN_PASSWORD`, `MS_CLIENT_ID`, `MS_CLIENT_SECRET`, `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET`, `MIRROR_HOST_PATH` (e.g. `/srv/syzygy-mirror`). Do not put secrets in the repo.
5. **Deploy.** The first deploy builds the image, which takes a few minutes. The container is named after the stack and listens on host port **8787** (localhost only).
6. On the server machine, run `tailscale serve --bg 8787` (step 1 of this guide) if you haven't already.
7. Optional: turn on auto-sync or the GitHub webhook in Dockhand so pushes to `main` redeploy automatically. The database survives redeploys because it lives in the `syzygy-data` volume.

Check it works: open `SYZYGY_PUBLIC_URL` from a device on your tailnet; you should see the Syzygy login page. If not, look at the container's logs in Dockhand. A missing variable is reported on startup as "Missing required environment variable(s)".

Dockhand's menus may be named slightly differently in your version.

---

## Next

Once the server is running, open `SYZYGY_PUBLIC_URL` in a browser on a device in your tailnet and sign in with `SYZYGY_ADMIN_PASSWORD`. Then set up the PC app (see the README).
