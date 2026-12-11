using System.Globalization;
using System.Net;
using System.Text;
using Syzygy.Core;

namespace Syzygy.Server;

public static class Ui
{
    public static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

    static string Ts(string? iso) => DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)
        ? d.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) : "never";

    static string KindName(ProviderKind k) => k == ProviderKind.OneDrive ? "OneDrive" : "Google Drive";

    const string Css = """
        :root{color-scheme:light dark;font-family:system-ui,sans-serif;line-height:1.5}
        body{max-width:60rem;margin:0 auto;padding:1rem}
        header{display:flex;justify-content:space-between;align-items:center}
        section{margin:2rem 0}
        table{border-collapse:collapse;width:100%}
        th,td{text-align:left;padding:.4rem .6rem;border-bottom:1px solid #8886;vertical-align:middle}
        button,input{font:inherit;padding:.35rem .7rem}
        button{cursor:pointer}
        button:disabled{cursor:not-allowed}
        :focus-visible{outline:3px solid #2563eb;outline-offset:2px}
        form.inline{display:inline}
        fieldset{margin:.5rem 0 1rem}
        label{margin-right:1rem}
        .code{font-size:1.6rem;font-family:ui-monospace,monospace;letter-spacing:.1em}
        .note{color:#b45309}
        .msg{padding:.5rem .8rem;border:1px solid #8886;border-radius:.3rem}
        """;

    public static string Layout(string title, string body) =>
        $"""<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>{H(title)} - Syzygy</title><style>{Css}</style></head><body>{body}</body></html>""";

    public static string Login(string csrf, string? error) => Layout("Sign in", $"""
        <main><h1>Syzygy</h1>
        {(error is null ? "" : $"<p class=\"msg\" role=\"alert\">{H(error)}</p>")}
        <form method="post" action="/login">{csrf}
        <p><label for="pw">Admin password</label> <input id="pw" name="password" type="password" autocomplete="current-password" required autofocus></p>
        <p><button type="submit">Sign in</button></p></form></main>
        """);

    public static string Error(string message) => Layout("Error", $"""
        <main><h1>Something went wrong</h1><p role="alert">{H(message)}</p><p><a href="/">Back to Syzygy</a></p></main>
        """);

    public static string DeviceWait(DeviceFlow f) => $"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">{(f.Status == "failed" ? "" : "<meta http-equiv=\"refresh\" content=\"3\">")}<title>Add OneDrive account - Syzygy</title><style>{Css}</style></head><body>
        <main><h1>Add OneDrive account</h1>
        <ol><li>Open <a href="{H(f.Code.VerificationUri)}" target="_blank" rel="noopener">{H(f.Code.VerificationUri)}</a> (opens in a new tab).</li>
        <li>Enter this code:
        <p><strong class="code" id="usercode" aria-label="Sign-in code">{H(f.Code.UserCode)}</strong></p>
        <p><input readonly value="{H(f.Code.UserCode)}" aria-label="Sign-in code, select to copy" onfocus="this.select()" size="14"></p></li>
        <li>Sign in and approve access.</li></ol>
        <p>The code expires at {f.ExpiresUtc:HH:mm} UTC.</p>
        {(f.Status == "failed" ? $"<p class=\"msg\" role=\"alert\">{H(f.Error)}</p><p><a href=\"/\">Back to Syzygy</a></p>" : "<p role=\"status\">Waiting for you to finish signing in\u2026 This page refreshes by itself.</p><p><a href=\"/\">Cancel</a></p>")}
        </main></body></html>
        """;

    public static string GooglePaste(string csrf, string authUrl, string? error) => Layout("Add Google Drive account", $"""
        <main><h1>Add Google Drive account</h1>
        <ol><li><a href="{H(authUrl)}" target="_blank" rel="noopener">Open this link and approve access</a> (opens in a new tab).</li>
        <li>Your browser will then show a "can't connect" or "site can't be reached" page. That's expected. Copy the whole address from the address bar and paste it here.</li></ol>
        <form method="post" action="/auth/google/finish">{csrf}
        <p><label for="pasted">Address from the address bar</label></p>
        <p><textarea id="pasted" name="pasted" rows="4" cols="60" required autocomplete="off" spellcheck="false"></textarea></p>
        <p><button type="submit">Submit</button> <a href="/">Cancel</a></p></form></main>
        """);

    public static string Home(string csrf, Config cfg, OAuthClient oauth, List<Account> accounts, List<Device> devices,
        List<MirrorJob> jobs, string? newCode, string? message)
    {
        var sb = new StringBuilder();
        sb.Append($"""<header><h1>Syzygy</h1><form method="post" action="/logout">{csrf}<button type="submit">Sign out</button></form></header><main>""");
        if (message is not null) sb.Append($"<p class=\"msg\" role=\"status\">{H(message)}</p>");

        // Accounts
        sb.Append("""<section aria-labelledby="h-acc"><h2 id="h-acc">Accounts</h2><div>""");
        foreach (var k in new[] { ProviderKind.OneDrive, ProviderKind.GoogleDrive })
        {
            var ok = oauth.IsConfigured(k);
            var id = "why-" + OAuthClient.Slug(k);
            sb.Append($"""<form class="inline" method="post" action="/auth/{OAuthClient.Slug(k)}/start">{csrf}<button type="submit"{(ok ? "" : $" disabled aria-describedby=\"{id}\"")}>Add {KindName(k)}</button></form> """);
            if (!ok)
                sb.Append($"""<span id="{id}" class="note">{(k == ProviderKind.OneDrive ? "MS_CLIENT_ID" : "GOOGLE_CLIENT_ID / GOOGLE_CLIENT_SECRET")} not set on the server.</span> """);
        }
        sb.Append("</div>");
        if (accounts.Count == 0) sb.Append("<p>No accounts yet.</p>");
        else
        {
            sb.Append("<table><thead><tr><th scope=\"col\">Provider</th><th scope=\"col\">Account</th><th scope=\"col\">Status</th><th scope=\"col\">Actions</th></tr></thead><tbody>");
            foreach (var a in accounts)
            {
                var label = $"{KindName(a.Kind)} {a.Email}";
                sb.Append($"<tr><td>{KindName(a.Kind)}</td><td>{H(a.DisplayName)} ({H(a.Email)})</td><td>{(a.ReauthRequired ? "<span class=\"note\">Sign-in expired</span>" : "Connected")}</td><td>");
                if (a.ReauthRequired)
                    sb.Append($"""<form class="inline" method="post" action="/auth/{OAuthClient.Slug(a.Kind)}/start">{csrf}<button type="submit" aria-label="Reconnect {H(label)}"{(oauth.IsConfigured(a.Kind) ? "" : " disabled")}>Reconnect</button></form> """);
                sb.Append($"""<form class="inline" method="post" action="/accounts/remove" onsubmit="return confirm('Remove this account from Syzygy?')">{csrf}<input type="hidden" name="id" value="{H(a.Id)}"><button type="submit" aria-label="Remove {H(label)}">Remove</button></form></td></tr>""");
            }
            sb.Append("</tbody></table>");
        }
        sb.Append("</section>");

        // Devices
        sb.Append($"""<section aria-labelledby="h-dev"><h2 id="h-dev">Devices</h2><form method="post" action="/devices/code">{csrf}<button type="submit">Generate pairing code</button></form>""");
        if (newCode is not null)
            sb.Append($"""<p role="status">Pairing code (valid 10 minutes, single use): <strong class="code">{H(newCode)}</strong></p>""");
        if (devices.Count == 0) sb.Append("<p>No devices paired.</p>");
        else
        {
            sb.Append("<table><thead><tr><th scope=\"col\">Name</th><th scope=\"col\">Paired</th><th scope=\"col\">Last seen</th><th scope=\"col\">Actions</th></tr></thead><tbody>");
            foreach (var d in devices)
                sb.Append($"""<tr><td>{H(d.Name)}</td><td>{Ts(d.CreatedUtc)}</td><td>{Ts(d.LastSeenUtc)}</td><td><form class="inline" method="post" action="/devices/revoke" onsubmit="return confirm('Revoke this device?')">{csrf}<input type="hidden" name="id" value="{H(d.Id)}"><button type="submit" aria-label="Revoke {H(d.Name)}">Revoke</button></form></td></tr>""");
            sb.Append("</tbody></table>");
        }
        sb.Append("</section>");

        // Mirror jobs
        sb.Append("""<section aria-labelledby="h-mir"><h2 id="h-mir">Mirror jobs</h2><p>Copy an account's files to a folder on the server's disk on a schedule.</p>""");
        if (accounts.Count == 0) sb.Append("<p>Add an account first.</p>");
        foreach (var a in accounts)
        {
            var j = jobs.FirstOrDefault(x => x.AccountId == a.Id);
            var n = H(a.Id);
            sb.Append($"""
                <form method="post" action="/mirror/save">{csrf}<input type="hidden" name="accountId" value="{n}">
                <fieldset><legend>{KindName(a.Kind)} - {H(a.Email)}</legend>
                <p><label for="p-{n}">Target path</label> <input id="p-{n}" name="targetPath" size="40" value="{H(j?.TargetPath)}" placeholder="/data/mirror/work"></p>
                <p><label for="i-{n}">Interval (minutes)</label> <input id="i-{n}" name="intervalMinutes" type="number" min="1" step="1" value="{j?.IntervalMinutes ?? 15}" required>
                <label><input type="checkbox" name="enabled" value="1"{(j?.Enabled == true ? " checked" : "")}> Enabled</label></p>
                <p>Last run: {Ts(j?.LastRunUtc)}. Status: {H(j?.LastStatus ?? "none")}{(j?.Due == true ? ". Run requested." : "")}</p>
                <button type="submit">Save</button>
                {(j is null ? "" : """<button type="submit" formaction="/mirror/run" formnovalidate>Run now</button>""")}
                </fieldset></form>
                """);
        }
        sb.Append("</section></main>");
        return Layout("Home", sb.ToString());
    }
}
