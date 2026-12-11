using System.Diagnostics;

namespace Syzygy.Client;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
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
}

sealed class TrayApp : ApplicationContext
{
    readonly Settings _settings = Settings.Load();
    readonly SyncEngine _engine;
    readonly NotifyIcon _tray;
    readonly StatusForm _form;
    readonly ToolStripMenuItem _pause = new("&Pause sync");
    readonly System.Windows.Forms.Timer _tooltip = new() { Interval = 2000 };

    public TrayApp()
    {
        _engine = new SyncEngine(_settings);
        _form = new StatusForm(_engine);

        var menu = new ContextMenuStrip();
        menu.Items.Add("&Open folder", null, (_, _) => OpenFolder());
        menu.Items.Add("&Status / Settings...", null, (_, _) => ShowForm());
        _pause.Click += (_, _) => TogglePause();
        menu.Items.Add(_pause);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("&Quit", null, (_, _) => Quit());

        _tray = new NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "Syzygy",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => OpenFolder();

        _tooltip.Tick += (_, _) => UpdateTooltip();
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

    void UpdateTooltip() => _tray.Text = _engine.Paused ? "Syzygy (paused)" : $"Syzygy: {_engine.UploadSummary}";

    void Quit()
    {
        _tooltip.Stop();
        _tray.Visible = false;
        _engine.Stop();
        _tray.Dispose();
        _form.Dispose();
        ExitThread();
    }
}
