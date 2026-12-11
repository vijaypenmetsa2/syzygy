using System.Globalization;
using System.Net;
using System.Text;
using Syzygy.Core;

namespace Syzygy.Server;

/// <summary>Posted mirror form values, shown again after Test connection / a validation error. Never contains the password.</summary>
public sealed record MirrorDraft(string AccountId, string Dest, string TargetPath, string Host, string Port, string User,
    string Folder, bool Implicit, string Interval, bool Enabled, FtpsProbeResult? Probe = null, string? Pending = null);

public static class Ui
{
    public static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

    static string Ts(string? iso) => DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)
        ? d.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) : "never";

    static string KindName(ProviderKind k) => k == ProviderKind.OneDrive ? "OneDrive" : "Google Drive";

    public const string AppJs = """
        document.addEventListener('submit',function(e){var m=e.target.getAttribute&&e.target.getAttribute('data-confirm');if(m&&!confirm(m))e.preventDefault();});
        function syncDest(f){var r=f.querySelector('input[name=dest]:checked');if(!r)return;f.querySelectorAll('[data-dest]').forEach(function(x){x.hidden=x.getAttribute('data-dest')!==r.value;});}
        document.addEventListener('change',function(e){var t=e.target,f=t.form;if(!f||!f.querySelector('[data-dest]'))return;
        if(t.name==='dest')syncDest(f);
        if(t.name==='ftpTls'){var p=f.querySelector('[name=ftpPort]');if(p&&(p.value==='21'||p.value==='990'))p.value=t.value==='implicit'?'990':'21';}});
        document.querySelectorAll('form').forEach(syncDest);
        (function(){var els=document.querySelectorAll('[data-prog]');if(!els.length)return;
        function set(el,k,v){var n=el.querySelector('[data-f='+k+']');if(n)n.textContent=v;}
        function upd(list){var m={},gone=false;list.forEach(function(p){m[p.accountId]=p;});
        els.forEach(function(el){var p=m[el.getAttribute('data-prog')];if(!p){gone=true;return;}
        var b=el.querySelector('progress');if(p.max>0){b.max=p.max;b.value=p.value;}else{b.removeAttribute('value');b.removeAttribute('max');}
        b.setAttribute('aria-valuetext',p.text);set(el,'phase',p.phase);set(el,'counts',p.counts);set(el,'current',p.current);set(el,'rate',p.rate);});
        if(gone)location.reload();return !gone;}
        function poll(){fetch('/mirror/progress',{credentials:'same-origin',cache:'no-store'}).then(function(r){if(!r.ok)throw 0;return r.json();})
        .then(function(l){if(upd(l))setTimeout(poll,1000);},function(){setTimeout(poll,3000);});}
        setTimeout(poll,1000);})();
        """;

    const string Css = """
        :root{color-scheme:dark;--bg:#000;--panel:#1c1c1e;--elev:#2c2c2e;--sep:rgba(255,255,255,.08);--fg:#f5f5f7;--fg2:#98989d;--acc:#0a84ff;--accfill:#0071e3;--red:#ff453a;--redtxt:#ff6961;--grn:#30d158;--org:#ff9f0a;
        font-family:-apple-system,BlinkMacSystemFont,"SF Pro Text","Segoe UI Variable","Segoe UI",system-ui,sans-serif;line-height:1.5;-webkit-text-size-adjust:100%}
        *{box-sizing:border-box}
        body{margin:0;background:var(--bg);color:var(--fg);font-size:15px}
        a{color:var(--acc)}
        .bar{position:sticky;top:0;z-index:5;background:rgba(11,11,12,.72);-webkit-backdrop-filter:saturate(180%) blur(20px);backdrop-filter:saturate(180%) blur(20px);border-bottom:1px solid var(--sep)}
        .bar>div{max-width:46rem;margin:0 auto;padding:.5rem 1rem;min-height:3.25rem;display:flex;justify-content:space-between;align-items:center;gap:1rem}
        .brand{display:flex;align-items:center;gap:.6rem;font-weight:600;font-size:1.05rem;letter-spacing:.01em}
        main{max-width:46rem;margin:0 auto;padding:1rem 1rem 4rem}
        h1{font-size:2rem;line-height:1.2;font-weight:700;letter-spacing:-.02em;margin:1.25rem 0 1rem}
        h2{font-size:1.3rem;font-weight:600;letter-spacing:-.01em;margin:0 0 .6rem}
        section{margin:2.25rem 0}
        .sub,small,.hint{color:var(--fg2)}
        .panel{background:var(--panel);border-radius:14px;overflow:hidden;margin:.6rem 0;padding:0;list-style:none}
        .pad{padding:1rem}
        .row{display:flex;align-items:center;gap:.9rem;padding:.8rem 1rem;min-height:3.5rem;flex-wrap:wrap}
        .row+.row{border-top:1px solid var(--sep)}
        .row .main{flex:1 1 12rem;min-width:0}
        .row .title{font-weight:600;overflow-wrap:anywhere}
        .row .sub{font-size:.875rem;overflow-wrap:anywhere}
        .row .acts{display:flex;gap:.5rem;align-items:center;margin-left:auto}
        .ico{flex:none;width:2.5rem;height:2.5rem;border-radius:10px;background:var(--elev);display:grid;place-items:center}
        .ico svg{width:1.5rem;height:1.5rem}
        .pill{display:inline-flex;align-items:center;gap:.4rem;font-size:.8rem;font-weight:600;padding:.15rem .6rem;border-radius:999px;background:rgba(152,152,157,.16);color:var(--fg2);white-space:nowrap}
        .pill::before{content:"";width:.5rem;height:.5rem;border-radius:50%;background:currentColor}
        .pill.ok{background:rgba(48,209,88,.16);color:var(--grn)}
        .pill.warn{background:rgba(255,159,10,.16);color:var(--org)}
        .pill.bad{background:rgba(255,69,58,.16);color:var(--redtxt)}
        button,input,textarea{font:inherit;color:var(--fg)}
        button{appearance:none;border:0;border-radius:9px;background:var(--elev);padding:.45rem 1rem;min-height:2.25rem;font-weight:500;cursor:pointer}
        button:hover:not(:disabled){background:#3a3a3c}
        button.primary{background:var(--accfill);color:#fff}
        button.primary:hover:not(:disabled){background:#0a7aff}
        button.danger{color:var(--redtxt)}
        button:disabled{opacity:.5;cursor:not-allowed}
        input[type=text],input[type=password],input[type=number],input:not([type]),textarea{width:100%;background:var(--elev);border:1px solid transparent;border-radius:10px;padding:.6rem .8rem;min-height:2.75rem}
        textarea{min-height:9rem;resize:vertical;font-family:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;font-size:.9rem}
        input::placeholder,textarea::placeholder{color:#8e8e93}
        input[type=checkbox]{width:1.25rem;height:1.25rem;accent-color:var(--acc);vertical-align:middle;margin-right:.5rem}
        :focus-visible{outline:2px solid var(--acc);outline-offset:2px}
        input:focus-visible,textarea:focus-visible{outline-offset:0}
        form.inline{display:inline;margin:0}
        form{margin:0}
        fieldset{border:0;margin:0;padding:0;min-width:0}
        legend{padding:0;float:left;width:100%}
        .field{display:grid;gap:.35rem;padding:.8rem 1rem;border-top:1px solid var(--sep)}
        .field label,.field .lbl{font-weight:500}
        [hidden]{display:none!important}
        .seg{display:flex;gap:.25rem;background:var(--elev);border-radius:10px;padding:.2rem;max-width:26rem}
        .seg label{flex:1;position:relative;text-align:center;border-radius:8px;padding:.4rem .6rem;cursor:pointer;font-weight:500}
        .seg input{position:absolute;opacity:0;pointer-events:none}
        .seg label:has(input:checked){background:var(--accfill);color:#fff}
        .seg label:has(input:focus-visible){outline:2px solid var(--acc)}
        .fp{font-family:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;font-size:.85rem;overflow-wrap:anywhere}
        .check{display:flex;align-items:center;min-height:2.75rem}
        .foot{display:flex;gap:.5rem;flex-wrap:wrap;padding:.8rem 1rem;border-top:1px solid var(--sep)}
        .note{color:var(--org);font-size:.875rem}
        .msg{padding:.8rem 1rem;border-radius:12px;background:var(--elev);margin:1rem 0}
        .msg.err{background:rgba(255,69,58,.14);color:#ffb3ae}
        .card{max-width:24rem;margin:12vh auto 0;text-align:center}
        .card .panel{text-align:left}
        .glyph{width:4.5rem;height:4.5rem;margin:0 auto 1rem;border-radius:20px;background:linear-gradient(145deg,#0a84ff,#5e5ce6);display:grid;place-items:center}
        .glyph svg{width:2.6rem;height:2.6rem}
        .code{display:inline-block;font-family:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;font-size:2rem;font-weight:600;letter-spacing:.25em;padding:.5rem 1.4rem .5rem 1.65rem;border-radius:999px;background:var(--elev);border:1px solid var(--sep);user-select:all}
        .steps{counter-reset:s;list-style:none;margin:0;padding:0}
        .steps>li{counter-increment:s;position:relative;padding:.9rem 1rem .9rem 3.4rem}
        .steps>li+li{border-top:1px solid var(--sep)}
        .steps>li::before{content:counter(s);position:absolute;left:1rem;top:.9rem;width:1.65rem;height:1.65rem;border-radius:50%;background:var(--accfill);color:#fff;font-size:.85rem;font-weight:600;display:grid;place-items:center}
        .wait{display:flex;align-items:center;gap:.7rem;color:var(--fg2)}
        .spin{width:1.1rem;height:1.1rem;border-radius:50%;border:2px solid var(--elev);border-top-color:var(--acc);animation:sp 1s linear infinite}
        progress.prog{appearance:none;-webkit-appearance:none;display:block;width:100%;height:6px;border:0;border-radius:3px;background:var(--elev);overflow:hidden}
        progress.prog::-webkit-progress-bar{background:var(--elev)}
        progress.prog::-webkit-progress-value{background:var(--acc);border-radius:3px;transition:width .3s}
        progress.prog::-moz-progress-bar{background:var(--acc);border-radius:3px}
        progress.prog:not([value]){background:linear-gradient(-45deg,rgba(10,132,255,.55) 25%,transparent 25% 50%,rgba(10,132,255,.55) 50% 75%,transparent 75%) 0 0/24px 24px,var(--elev);animation:stripe 1s linear infinite}
        progress.prog:not([value])::-webkit-progress-bar{background:transparent}
        @keyframes stripe{to{background-position:24px 0,0 0}}
        .progtxt{display:flex;justify-content:space-between;gap:.75rem;flex-wrap:wrap;font-size:.875rem;color:var(--fg2)}
        .progcur{font-size:.875rem;color:var(--fg2);overflow-wrap:anywhere}
        @keyframes sp{to{transform:rotate(360deg)}}
        @media (prefers-reduced-motion:reduce){progress.prog:not([value]){animation:none}.spin{animation:none;border-top-color:var(--elev);border-right-color:var(--acc)}}
        @media (max-width:600px){button{min-height:2.75rem}.row .acts{width:100%;margin-left:0}.row .acts>*{flex:1}.row .acts button{width:100%}h1{font-size:1.75rem}}
        """;

    const string Cloud = "M7 18.5a4.25 4.25 0 0 1-.7-8.45A6 6 0 0 1 17.9 9.6 4.45 4.45 0 0 1 17.5 18.5z";
    static readonly string AppGlyph = $"""<svg viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="#fff" stroke-width="2" stroke-linecap="round"><circle cx="6" cy="12" r="2.2" fill="#fff"/><circle cx="12" cy="12" r="2.2" fill="#fff"/><circle cx="18" cy="12" r="2.2" fill="#fff"/></svg>""";
    static string Icon(ProviderKind k) => k == ProviderKind.OneDrive
        ? $"""<span class="ico"><svg viewBox="0 0 24 24" aria-hidden="true"><path d="{Cloud}" fill="#0a84ff"/></svg></span>"""
        : """<span class="ico"><svg viewBox="0 0 24 24" aria-hidden="true"><path d="M8.5 3h7l6 10.4h-7z" fill="#ffd60a"/><path d="M8.5 3 2.5 13.4 6 19.5l6-10.4z" fill="#30d158"/><path d="M6 19.5h12l3.5-6.1h-12z" fill="#0a84ff"/></svg></span>""";
    const string DeviceIcon = """<span class="ico"><svg viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="#98989d" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="5" width="18" height="11" rx="2"/><path d="M8 20h8M12 16v4"/></svg></span>""";
    static string Pill(string kind, string text) => $"""<span class="pill {kind}">{H(text)}</span>""";

    public static string Layout(string title, string body, string nav = "", string head = "") =>
        $"""<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="color-scheme" content="dark">{head}<title>{H(title)} - Syzygy</title><style>{Css}</style><script src="/app.js" defer></script></head><body><header class="bar"><div><span class="brand">{AppIconSmall}Syzygy</span>{nav}</div></header>{body}</body></html>""";

    static readonly string AppIconSmall = """<span class="ico" style="width:1.9rem;height:1.9rem;border-radius:8px;background:linear-gradient(145deg,#0a84ff,#5e5ce6)"><svg viewBox="0 0 24 24" aria-hidden="true" style="width:1.2rem;height:1.2rem" fill="#fff"><circle cx="6" cy="12" r="2.2"/><circle cx="12" cy="12" r="2.2"/><circle cx="18" cy="12" r="2.2"/></svg></span>""";

    public static string Login(string csrf, string? error) => Layout("Sign in", $"""
        <main class="card"><div class="glyph">{AppGlyph}</div><h1 style="margin-top:0">Syzygy</h1>
        {(error is null ? "" : $"<p class=\"msg err\" role=\"alert\">{H(error)}</p>")}
        <form method="post" action="/login">{csrf}
        <div class="panel"><div class="pad" style="display:grid;gap:.5rem"><label for="pw">Admin password</label>
        <input id="pw" name="password" type="password" autocomplete="current-password" required autofocus></div></div>
        <button class="primary" type="submit" style="width:100%;margin-top:.6rem">Sign in</button></form></main>
        """);

    public static string Error(string message) => Layout("Error", $"""
        <main><h1>Something went wrong</h1><p class="msg err" role="alert">{H(message)}</p><p><a href="/">Back to Syzygy</a></p></main>
        """);

    public static string DeviceWait(DeviceFlow f) => Layout("Add OneDrive account", $"""
        <main><h1>Add OneDrive account</h1>
        <ol class="panel steps"><li>Open <a href="{H(f.Code.VerificationUri)}" target="_blank" rel="noopener">{H(f.Code.VerificationUri)}</a> (opens in a new tab).</li>
        <li>Enter this code:
        <p><strong class="code" id="usercode" aria-label="Sign-in code">{H(f.Code.UserCode)}</strong></p>
        <p><input readonly value="{H(f.Code.UserCode)}" aria-label="Sign-in code, select to copy" size="14" style="max-width:14rem"></p></li>
        <li>Sign in and approve access.</li></ol>
        <p class="sub">The code expires at {f.ExpiresUtc:HH:mm} UTC.</p>
        {(f.Status == "failed" ? $"<p class=\"msg err\" role=\"alert\">{H(f.Error)}</p><p><a href=\"/\">Back to Syzygy</a></p>" : "<p class=\"wait\" role=\"status\"><span class=\"spin\" aria-hidden=\"true\"></span>Waiting for you to finish signing in\u2026 This page refreshes by itself.</p><p><a href=\"/\">Cancel</a></p>")}
        </main>
        """, head: f.Status == "failed" ? "" : "<meta http-equiv=\"refresh\" content=\"3\">");

    public static string GooglePaste(string csrf, string authUrl, string? error) => Layout("Add Google Drive account", $"""
        <main><h1>Add Google Drive account</h1>
        {(error is null ? "" : $"<p class=\"msg err\" role=\"alert\">{H(error)}</p>")}
        <ol class="panel steps"><li><a href="{H(authUrl)}" target="_blank" rel="noopener">Open this link and approve access</a> (opens in a new tab).</li>
        <li>Your browser will then show a "can't connect" or "site can't be reached" page. That's expected. Copy the whole address from the address bar and paste it here.</li></ol>
        <form method="post" action="/auth/google/finish">{csrf}
        <div class="panel pad" style="display:grid;gap:.5rem"><label for="pasted">Address from the address bar</label>
        <textarea id="pasted" name="pasted" rows="6" cols="60" required autocomplete="off" spellcheck="false"></textarea></div>
        <p><button class="primary" type="submit">Submit</button> <a href="/" style="margin-left:.75rem">Cancel</a></p></form></main>
        """);

    static string ProbeHtml(FtpsProbeResult p)
    {
        var sb = new StringBuilder($"""<div class="field" role="status"><p class="msg{(p.Ok ? "" : " err")}" style="margin:0">{H(p.Message)}</p>""");
        if (p.Cert is { } c)
        {
            sb.Append($"""<div class="sub">Server certificate</div><div class="fp">SHA-256: {H(CertPolicy.Format(c.Sha256))}</div><div class="sub">Subject: {H(c.Subject)} &middot; Expires {c.NotAfterUtc:yyyy-MM-dd}</div>""");
            if (p.NeedsTrust)
                sb.Append($"""<div class="sub">Only trust it if this fingerprint matches the one your NAS shows for its FTPS certificate.</div><div><button type="submit" class="primary" formaction="/mirror/trust" formnovalidate name="trustFp" value="{H(c.Sha256)}">Trust this certificate</button></div>""");
        }
        return sb.Append("</div>").ToString();
    }

    static string ProgressBlock(string accountId, ProgressSnapshot s)
    {
        var v = ProgressMath.View(accountId, s, DateTime.UtcNow);
        var bar = v.Max > 0 ? $" value=\"{v.Value}\" max=\"{v.Max}\"" : "";
        return $"""<div class="field" data-prog="{H(accountId)}" role="group" aria-label="Backup progress"><div class="progtxt"><span data-f="phase">{H(v.Phase)}</span><span data-f="rate">{H(v.Rate)}</span></div><progress class="prog" aria-label="Backup progress" aria-valuetext="{H(v.Text)}"{bar}></progress><div class="progtxt"><span data-f="counts">{H(v.Counts)}</span></div><div class="progcur" data-f="current">{H(v.Current)}</div></div>""";
    }

    static string Row(string icon, string title, string sub, string pill, string acts) =>
        $"""<li class="row">{icon}<div class="main"><div class="title">{title}</div><div class="sub">{sub}</div></div>{pill}<div class="acts">{acts}</div></li>""";

    public static string Home(string csrf, Config cfg, OAuthClient oauth, List<Account> accounts, List<Device> devices,
        List<MirrorJob> jobs, string? newCode, string? message, MirrorDraft? draft = null, IReadOnlyDictionary<string, ProgressSnapshot>? running = null)
    {
        var sb = new StringBuilder();
        running ??= new Dictionary<string, ProgressSnapshot>();
        sb.Append("<main><h1>Syzygy</h1>");
        if (message is not null) sb.Append($"<p class=\"msg\" role=\"status\">{H(message)}</p>");

        // Accounts
        sb.Append("""<section aria-labelledby="h-acc"><h2 id="h-acc">Accounts</h2>""");
        if (accounts.Count == 0) sb.Append("<p class=\"sub\">No accounts yet.</p>");
        else
        {
            sb.Append("<ul class=\"panel\">");
            foreach (var a in accounts)
            {
                var label = $"{KindName(a.Kind)} {a.Email}";
                var acts = "";
                if (a.ReauthRequired)
                    acts += $"""<form class="inline" method="post" action="/auth/{OAuthClient.Slug(a.Kind)}/start">{csrf}<button type="submit" class="primary" aria-label="Reconnect {H(label)}"{(oauth.IsConfigured(a.Kind) ? "" : " disabled")}>Reconnect</button></form>""";
                acts += $"""<form class="inline" method="post" action="/accounts/remove" data-confirm="Remove {H(label)}? Its mirror job will stop.">{csrf}<input type="hidden" name="id" value="{H(a.Id)}"><button type="submit" class="danger" aria-label="Remove {H(label)}">Remove</button></form>""";
                sb.Append(Row(Icon(a.Kind), H(a.DisplayName), $"{KindName(a.Kind)} &middot; {H(a.Email)}",
                    a.ReauthRequired ? Pill("warn", "Sign-in expired") : Pill("ok", "Connected"), acts));
            }
            sb.Append("</ul>");
        }
        sb.Append("<ul class=\"panel\">");
        foreach (var k in new[] { ProviderKind.OneDrive, ProviderKind.GoogleDrive })
        {
            var ok = oauth.IsConfigured(k);
            var id = "why-" + OAuthClient.Slug(k);
            var sub = ok ? "Sign in to add another account" : $"<span id=\"{id}\" class=\"note\">{(k == ProviderKind.OneDrive ? "MS_CLIENT_ID" : "GOOGLE_CLIENT_ID / GOOGLE_CLIENT_SECRET")} not set on the server.</span>";
            sb.Append(Row(Icon(k), $"Add {KindName(k)}", sub, "",
                $"""<form class="inline" method="post" action="/auth/{OAuthClient.Slug(k)}/start">{csrf}<button type="submit"{(ok ? "" : $" disabled aria-describedby=\"{id}\"")}>Add {KindName(k)}</button></form>"""));
        }
        sb.Append("</ul></section>");

        // Devices
        sb.Append($"""<section aria-labelledby="h-dev"><h2 id="h-dev">Devices</h2>""");
        if (newCode is not null)
            sb.Append($"""<p class="msg" role="status">Pairing code (valid 10 minutes, single use):<br><strong class="code">{H(newCode)}</strong></p>""");
        if (devices.Count == 0) sb.Append("<p class=\"sub\">No devices paired.</p>");
        else
        {
            sb.Append("<ul class=\"panel\">");
            foreach (var d in devices)
                sb.Append(Row(DeviceIcon, H(d.Name), $"Paired {Ts(d.CreatedUtc)} &middot; Last seen {Ts(d.LastSeenUtc)}", "",
                    $"""<form class="inline" method="post" action="/devices/revoke" data-confirm="Revoke {H(d.Name)}? It will be signed out.">{csrf}<input type="hidden" name="id" value="{H(d.Id)}"><button type="submit" class="danger" aria-label="Revoke {H(d.Name)}">Revoke</button></form>"""));
            sb.Append("</ul>");
        }
        sb.Append($"""<form method="post" action="/devices/code">{csrf}<button type="submit" class="primary">Generate pairing code</button></form></section>""");

        // Mirror jobs
        sb.Append("""<section aria-labelledby="h-mir"><h2 id="h-mir">Mirror jobs</h2><p class="sub">Copy an account's files on a schedule to an FTPS server (such as your NAS) or to a folder on the server.</p>""");
        if (accounts.Count == 0) sb.Append("<p class=\"sub\">Add an account first.</p>");
        foreach (var a in accounts)
        {
            var j = jobs.FirstOrDefault(x => x.AccountId == a.Id);
            var d = draft?.AccountId == a.Id ? draft : null;
            var n = H(a.Id);
            var pill = j is null ? Pill("", "Not set up")
                : j.LastStatus?.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) == true ? Pill("bad", "Failed")
                : j.LastStatus?.StartsWith("Refused", StringComparison.OrdinalIgnoreCase) == true ? Pill("warn", "Needs review")
                : !j.Enabled ? Pill("", "Paused")
                : j.LastStatus is null ? Pill("warn", "Not run yet") : Pill("ok", "Healthy");
            var dest = d?.Dest ?? j?.DestKind ?? "ftps";
            var f = j?.Ftps;
            var impl = d?.Implicit ?? f?.Implicit ?? false;
            string Chk(bool b) => b ? " checked" : "";
            var prog = running.TryGetValue(a.Id, out var ps) ? ProgressBlock(a.Id, ps) : "";
            var probe = d?.Probe is { } p ? ProbeHtml(p) : "";
            var pinned = f?.CertSha256 is { Length: > 0 } fp ? $"""<div class="sub">Trusted certificate (SHA-256): <span class="fp">{H(CertPolicy.Format(fp))}</span></div>""" : "";
            sb.Append($"""
                <form class="panel" method="post" action="/mirror/save">{csrf}<input type="hidden" name="accountId" value="{n}">
                <fieldset><legend><div class="row">{Icon(a.Kind)}<div class="main"><div class="title">{KindName(a.Kind)}</div><div class="sub">{H(a.Email)}</div></div>{pill}</div></legend>
                <div class="field"><span class="lbl" id="d-{n}">Destination</span>
                <div class="seg" role="radiogroup" aria-labelledby="d-{n}"><label><input type="radio" name="dest" value="ftps"{Chk(dest == "ftps")}> FTPS server</label><label><input type="radio" name="dest" value="local"{Chk(dest == "local")}> Server folder</label></div></div>
                {prog}
                <div data-dest="ftps">
                <div class="field"><label for="h-{n}">Host</label><input id="h-{n}" name="ftpHost" type="text" value="{H(d?.Host ?? f?.Host)}" placeholder="nas.local or 192.168.1.20" autocomplete="off" spellcheck="false"></div>
                <div class="field"><label for="o-{n}">Port</label><input id="o-{n}" name="ftpPort" type="number" min="1" max="65535" value="{H(d?.Port ?? (f?.Port ?? 21).ToString())}"><small>21 for Explicit (FTPES), 990 for Implicit</small></div>
                <div class="field"><span class="lbl" id="t-{n}">TLS mode</span>
                <div class="seg" role="radiogroup" aria-labelledby="t-{n}"><label><input type="radio" name="ftpTls" value="explicit"{Chk(!impl)}> Explicit (FTPES)</label><label><input type="radio" name="ftpTls" value="implicit"{Chk(impl)}> Implicit</label></div></div>
                <div class="field"><label for="u-{n}">Username</label><input id="u-{n}" name="ftpUser" type="text" value="{H(d?.User ?? f?.User)}" placeholder="syzygy" autocomplete="off" spellcheck="false"></div>
                <div class="field"><label for="w-{n}">Password</label><input id="w-{n}" name="ftpPassword" type="password" autocomplete="new-password" placeholder="{(j?.HasPassword == true ? "\u2022\u2022\u2022\u2022\u2022\u2022\u2022 (saved)" : "")}">{(j?.HasPassword == true ? "<small>Leave blank to keep the saved password.</small>" : "")}</div>
                <div class="field"><label for="r-{n}">Remote folder</label><input id="r-{n}" name="ftpFolder" type="text" value="{H(d?.Folder ?? f?.Folder)}" placeholder="/Backups/OneDrive" autocomplete="off" spellcheck="false"><small>Created if missing. Must be empty the first time. Everything in it is managed by Syzygy.</small>{pinned}</div>
                {(string.IsNullOrEmpty(d?.Pending) ? "" : $"""<input type="hidden" name="pendingPassword" value="{H(d.Pending)}">""")}
                {probe}
                </div>
                <div data-dest="local">
                <div class="field"><label for="p-{n}">Target path</label><input id="p-{n}" name="targetPath" type="text" value="{H(d?.TargetPath ?? (j?.IsFtps == true ? "" : j?.TargetPath))}" placeholder="{H(cfg.MirrorRoot)}/work"><small>Must be under {H(cfg.MirrorRoot)}</small></div>
                </div>
                <div class="field"><label for="i-{n}">Interval (minutes)</label><input id="i-{n}" name="intervalMinutes" type="number" min="1" step="1" value="{H(d?.Interval ?? (j?.IntervalMinutes ?? 15).ToString())}" required></div>
                <div class="field"><label class="check"><input type="checkbox" name="enabled" value="1"{Chk(d?.Enabled ?? j?.Enabled == true)}> Enabled</label></div>
                <div class="field"><span class="sub">Last run: {Ts(j?.LastRunUtc)}. Status: {H(j?.LastStatus ?? "none")}{(j?.Due == true ? ". Run requested." : "")}</span></div>
                <div class="foot"><button type="submit" class="primary">Save</button>
                <button type="submit" data-dest="ftps" formaction="/mirror/test" formnovalidate>Test connection</button>
                {(j is null ? "" : prog != "" ? "<button type=\"button\" disabled>Running\u2026</button>" : """<button type="submit" formaction="/mirror/run" formnovalidate>Run now</button>""")}</div>
                </fieldset></form>
                """);
        }
        sb.Append("</section></main>");
        // Without JS the page reloads itself while a job runs; with JS, app.js polls instead.
        return Layout("Home", sb.ToString(), $"""<form method="post" action="/logout">{csrf}<button type="submit">Sign out</button></form>""",
            running.Count > 0 ? "<noscript><meta http-equiv=\"refresh\" content=\"5\"></noscript>" : "");
    }
}
