using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace Syzygy.Client;

public sealed record StatusSnapshot(string Overall, Tone Tone, AccountRow[] Accounts);

/// <summary>Everything the status window needs from the app, so it can run on fake data (--preview-ui).</summary>
public sealed record StatusHost(
    Func<StatusSnapshot> Snapshot, Func<string[]> Recent, Func<bool> IsPaired, string ServerUrl, double PollSeconds,
    bool StartAtLogin, bool LoginBlocked, Action<double> SetPoll, Action<bool> SetLogin, Func<string, string, Task> Pair, bool Preview = false);

static class StatusModel
{
    public static Tone ToneOf(string status) =>
        status.StartsWith("Error") ? Tone.Error
        : status.StartsWith("Sign-in") || status.StartsWith("Paused") ? Tone.Warn
        : status.StartsWith("Syncing") || status.StartsWith("Checking") || status.StartsWith("Applying") || status.StartsWith("Listing") || status.StartsWith("Starting") ? Tone.Busy
        : Tone.Ok;

    public static StatusSnapshot From(SyncEngine e)
    {
        var rows = e.AccountStatuses().Select(a =>
        {
            var i = a.Name.IndexOf(" - ", StringComparison.Ordinal);
            return new AccountRow(i > 0 ? a.Name[..i] : "OneDrive", i > 0 ? a.Name[(i + 3)..] : a.Name, a.Status, ToneOf(a.Status));
        }).ToArray();
        var s = e.Status;
        if (s.StartsWith("Error")) return new(s, Tone.Error, rows);
        if (s.StartsWith("Not paired")) return new(s, Tone.Warn, rows);
        if (e.Paused) return new("Paused", Tone.Warn, rows);
        if (rows.FirstOrDefault(r => r.Tone == Tone.Error) is { } bad) return new(bad.Status, Tone.Error, rows);
        if (rows.FirstOrDefault(r => r.Tone == Tone.Warn) is { } warn) return new(warn.Status, Tone.Warn, rows);
        if (rows.FirstOrDefault(r => r.Tone == Tone.Busy) is { } busy) return new(busy.Status, Tone.Busy, rows);
        if (e.PendingUploads > 0) return new(e.UploadSummary, Tone.Busy, rows);
        return s == "Running" ? new("Up to date", Tone.Ok, rows) : new(s, Tone.Idle, rows);
    }
}

/// <summary>Generated tray icons: a ring with a dot (white on a dark taskbar, near-black on a light one) plus a status badge.</summary>
static class TrayIcons
{
    static readonly Dictionary<(bool, Tone, int), Icon> Cache = [];

    public static bool TaskbarIsLight()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is 1; }
        catch { return false; }
    }

    public static Icon Get(bool light, Tone tone)
    {
        var size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        if (Cache.TryGetValue((light, tone, size), out var ic)) return ic;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            Ui.Smooth(g);
            var fg = light ? Color.FromArgb(0x1c, 0x1c, 0x1e) : Color.White;
            float u = size / 16f;
            using (var pen = new Pen(fg, 1.8f * u)) g.DrawEllipse(pen, 1.5f * u, 1.5f * u, 12f * u, 12f * u);
            Ui.Dot(g, 7.5f * u, 7.5f * u, 2.6f * u, fg);
            if (tone is Tone.Busy or Tone.Warn or Tone.Error) Ui.Dot(g, 12 * u, 12 * u, 3.6f * u, Theme.Of(tone));
        }
        return Cache[(light, tone, size)] = Icon.FromHandle(bmp.GetHicon()); // cached (<= 8 handles), so never destroyed
    }
}
