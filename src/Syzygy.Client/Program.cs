using System.Diagnostics;

namespace Syzygy.Client;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Contains("--preview-ui", StringComparer.OrdinalIgnoreCase)) { Application.Run(PreviewForm()); return; }
        if (args.Contains("--quit", StringComparer.OrdinalIgnoreCase))
        {
            // Used by the installer: ask the running instance to exit cleanly. No-op when none is running.
            if (EventWaitHandle.TryOpenExisting(TrayApp.QuitEventName, out var quit)) { quit.Set(); quit.Dispose(); }
            // Block until the tray app is gone (max 15 s) so the installer can replace or unregister it safely.
            var me = Environment.ProcessId;
            for (var i = 0; i < 60 && System.Diagnostics.Process.GetProcessesByName("Syzygy.Client").Any(p => p.Id != me); i++) Thread.Sleep(250);
            return;
        }
        using var mutex = new Mutex(true, @"Local\Syzygy.Client.SingleInstance", out var first);
        var unregister = args.Contains("--unregister", StringComparer.OrdinalIgnoreCase);

        if (!first)
        {
            MessageBox.Show(unregister ? "Quit Syzygy from its tray icon first, then run --unregister again." : "Syzygy is already running (see the tray icon).",
                "Syzygy", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.ThreadException += (_, e) => Log.Error("UI thread exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);

        if (unregister)
        {
            try
            {
                CloudFilesHost.Unregister();
                if (!args.Contains("--silent", StringComparer.OrdinalIgnoreCase))
                    MessageBox.Show("The Syzygy sync root was unregistered. Files in the sync folder were left in place.", "Syzygy");
            }
            catch (Exception ex)
            {
                Log.Error("Unregister failed", ex);
                MessageBox.Show($"Unregister failed: {ex.Message}", "Syzygy", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return;
        }

        Application.Run(new TrayApp());
    }

    /// <summary>Dev only: the status window on fake data. No mutex, sync root, settings file or token is touched.</summary>
    static StatusForm PreviewForm()
    {
        var now = DateTime.Now;
        var snap = new StatusSnapshot("Listing files\u2026 12,400 found", Tone.Busy,
        [
            new("OneDrive", "alex@contoso.com", "Listing files\u2026 12,400 found", Tone.Busy),
            new("Google Drive", "alex.rivera@gmail.com", "Sign-in needed: re-authorize this account in the server web UI", Tone.Warn),
        ]);
        string[] recent = [.. new[] { "Account added: Google Drive - alex.rivera@gmail.com", "Account added: OneDrive - alex@contoso.com", "Paired with server", "Sync resumed", "Sync paused" }
            .Select((m, i) => $"{now.AddMinutes(-i * 3):HH:mm:ss}  {m}")];
        return new StatusForm(new StatusHost(() => snap, () => recent, () => true, "https://syzygy.tail1234.ts.net", 5, true, Autostart.BlockedByOneDrive,
            _ => { }, _ => { }, (_, _) => throw new InvalidOperationException("Preview mode: pairing is disabled."), Preview: true));
    }
}

sealed class TrayApp : ApplicationContext
{
    readonly Settings _settings = Settings.Load();
    readonly SyncEngine _engine;
    readonly NotifyIcon _tray;
    readonly StatusForm _form;
    readonly ToolStripMenuItem _pause = new("&Pause sync");
    readonly System.Windows.Forms.Timer _tooltip = new() { Interval = 2000 };
    public const string QuitEventName = @"Local\Syzygy.Client.Quit";
    readonly EventWaitHandle _quit = new(false, EventResetMode.AutoReset, QuitEventName);

    public TrayApp()
    {
        _engine = new SyncEngine(_settings);
        _form = new StatusForm(new StatusHost(() => StatusModel.From(_engine), Log.RecentActivity, () => _settings.IsPaired, _settings.ServerUrl,
            _settings.PollIntervalSeconds, Autostart.IsOn(), Autostart.BlockedByOneDrive, _settings.SetPollInterval, _settings.SetStartAtLogin,
            async (url, code) =>
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                var token = await ServerApi.PairAsync(http, url, code, CancellationToken.None);
                _settings.SetPaired(url, token);
                Log.Activity("Paired with server");
                await _engine.RestartAsync();
            }));

        var menu = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), ShowImageMargin = false, Font = Theme.Font(10), ForeColor = Color.White, BackColor = Theme.Card };
        menu.HandleCreated += (_, _) => Ui.DarkWindow(menu.Handle, mica: false);
        menu.Items.Add("&Open folder", null, (_, _) => OpenFolder());
        menu.Items.Add("&Status / Settings...", null, (_, _) => ShowForm());
        _pause.Click += (_, _) => TogglePause();
        menu.Items.Add(_pause);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("&Quit", null, (_, _) => Quit());

        _tray = new NotifyIcon
        {
            Icon = TrayIcons.Get(TrayIcons.TaskbarIsLight(), Tone.Idle),
            Text = "Syzygy",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => OpenFolder();

        _tooltip.Tick += (_, _) => { if (_quit.WaitOne(0)) Quit(); else UpdateTooltip(); };
        _tooltip.Start();
        _engine.Start();
        if (!_settings.IsPaired) ShowForm();
    }

    void OpenFolder()
    {
        Directory.CreateDirectory(_settings.SyncRootPath);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.SyncRootPath}\"") { UseShellExecute = true });
    }

    void ShowForm()
    {
        _form.Show();
        _form.WindowState = FormWindowState.Normal;
        _form.Activate();
    }

    void TogglePause()
    {
        _engine.Paused = !_engine.Paused;
        _pause.Text = _engine.Paused ? "&Resume sync" : "&Pause sync";
        UpdateTooltip();
        Log.Activity(_engine.Paused ? "Sync paused" : "Sync resumed");
    }

    (bool, Tone) _iconKey;

    void UpdateTooltip()
    {
        var snap = StatusModel.From(_engine);
        _tray.Text = Truncate($"Syzygy: {snap.Overall}"); // NotifyIcon.Text is limited to 127 chars
        var key = (TrayIcons.TaskbarIsLight(), snap.Tone);
        if (key != _iconKey) { _iconKey = key; _tray.Icon = TrayIcons.Get(key.Item1, key.Item2); }
    }

    static string Truncate(string s) => s.Length <= 120 ? s : s[..119] + "\u2026";

    void Quit()
    {
        _tooltip.Stop();
        _tray.Visible = false;
        _engine.Stop();
        _tray.Dispose();
        _form.Dispose();
        _quit.Dispose();
        ExitThread();
    }
}
