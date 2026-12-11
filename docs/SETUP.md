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
   tailscale serve --bg 8080
   ```
   This makes `https://<machine>.<tailnet>.ts.net` forward to port 8080 of the Syzygy container.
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
| `SYZYGY_DATA` | Folder where the server stores its database and encryption keys. Default is `/data`. Keep this folder on a persistent volume so it survives restarts. |

Keep your notes file private. It holds secrets, and anyone with `MS_CLIENT_SECRET` or `GOOGLE_CLIENT_SECRET` can act as your app.

---

## Next

Once the variables are set, see the README for running the server. Then open `SYZYGY_PUBLIC_URL` in a browser on a device in your tailnet and sign in with `SYZYGY_ADMIN_PASSWORD`.
