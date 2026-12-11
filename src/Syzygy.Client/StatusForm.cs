namespace Syzygy.Client;

/// <summary>Status / settings window: pairing, poll interval, start at login, per-account status, recent activity.</summary>
public sealed class StatusForm : Form
{
    readonly SyncEngine _engine;
    readonly TextBox _server = new() { Dock = DockStyle.Fill };
    readonly TextBox _code = new() { Dock = DockStyle.Fill };
    readonly Button _pair = new() { Text = "&Pair", AutoSize = true };
    readonly Label _pairResult = new() { AutoSize = true };
    readonly NumericUpDown _poll = new() { DecimalPlaces = 1, Increment = 0.5m, Minimum = (decimal)Settings.MinPollSeconds, Maximum = 3600, Width = 80 };
    readonly CheckBox _login = new() { Text = "Start Syzygy when I sign in to &Windows", AutoSize = true };
    readonly Label _status = new() { AutoSize = true };
    readonly ListView _accounts = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, AccessibleName = "Accounts", MinimumSize = new Size(0, 90) };
    readonly ListBox _activity = new() { Dock = DockStyle.Fill, IntegralHeight = false, AccessibleName = "Recent activity", HorizontalScrollbar = true };
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    string _lastActivity = "";

    public StatusForm(SyncEngine engine)
    {
        _engine = engine;
        Text = "Syzygy";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 560);
        MinimumSize = new Size(480, 480);
        AcceptButton = _pair;

        var s = engine.Settings;
        _server.Text = s.ServerUrl;
        _poll.Value = (decimal)Math.Max(Settings.MinPollSeconds, s.PollIntervalSeconds);
        _login.Checked = Autostart.IsOn();
        _accounts.Columns.Add("Account", 250);
        _accounts.Columns.Add("Status", 280);

        // Controls are added in tab order; labels precede the control they name (mnemonics move focus to it).
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(12) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        void Row(string label, Control c, Control? extra = null, bool grow = false)
        {
            t.RowStyles.Add(grow ? new RowStyle(SizeType.Percent, 50) : new RowStyle(SizeType.AutoSize));
            var r = t.RowCount++;
            t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, UseMnemonic = true }, 0, r);
            t.Controls.Add(c, 1, r);
            if (extra is not null) t.Controls.Add(extra, 2, r);
        }
        void Wide(Control c, bool grow = false)
        {
            t.RowStyles.Add(grow ? new RowStyle(SizeType.Percent, 50) : new RowStyle(SizeType.AutoSize));
            var r = t.RowCount++;
            t.Controls.Add(c, 0, r);
            t.SetColumnSpan(c, 3);
        }

        Row("Server &URL:", _server);
        Row("Pairing &code:", _code, _pair);
        Wide(_pairResult);
        Row("Poll &interval (seconds):", _poll);
        Wide(_login);
        Wide(_status);
        Wide(new Label { Text = "&Accounts", AutoSize = true });
        Wide(_accounts, grow: true);
        Wide(new Label { Text = "&Recent activity", AutoSize = true });
        Wide(_activity, grow: true);
        Controls.Add(t);

        var tab = 0;
        foreach (Control c in new Control[] { _server, _code, _pair, _poll, _login, _accounts, _activity }) c.TabIndex = tab++;

        _pair.Click += async (_, _) => await PairAsync();
        _poll.ValueChanged += (_, _) => s.SetPollInterval((double)_poll.Value);
        _login.CheckedChanged += (_, _) => s.SetStartAtLogin(_login.Checked);
        _timer.Tick += (_, _) => Refresh_();
        FormClosing += (_, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };
        VisibleChanged += (_, _) => { _timer.Enabled = Visible; if (Visible) Refresh_(); };
    }

    async Task PairAsync()
    {
        var url = _server.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
        {
            _pairResult.Text = "Enter the server URL, e.g. https://syzygy.your-tailnet.ts.net";
            _server.Focus();
            return;
        }
        if (_code.Text.Trim().Length == 0) { _pairResult.Text = "Enter the pairing code shown on the server."; _code.Focus(); return; }

        _pair.Enabled = false;
        _pairResult.Text = "Pairing...";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var token = await ServerApi.PairAsync(http, url.TrimEnd('/'), _code.Text, CancellationToken.None);
            var first = !_engine.Settings.IsPaired;
            _engine.Settings.SetPaired(url.TrimEnd('/'), token);
            if (first) { _engine.Settings.SetStartAtLogin(true); _login.Checked = true; }
            _code.Clear();
            _pairResult.Text = "Paired.";
            Log.Activity("Paired with server");
            await _engine.RestartAsync();
        }
        catch (Exception ex)
        {
            Log.Warn($"Pairing failed: {ex.Message}");
            _pairResult.Text = ex is InvalidOperationException ? ex.Message : $"Could not reach the server: {ex.Message}";
        }
        finally { _pair.Enabled = true; }
    }

    void Refresh_()
    {
        _status.Text = $"Status: {_engine.Status} - {_engine.UploadSummary}";
        _accounts.BeginUpdate();
        _accounts.Items.Clear();
        foreach (var (name, st) in _engine.AccountStatuses()) _accounts.Items.Add(new ListViewItem([name, st]));
        _accounts.EndUpdate();
        var recent = Log.RecentActivity();
        var key = recent.Length + (recent.Length > 0 ? recent[0] : "");
        if (key == _lastActivity) return;
        _lastActivity = key;
        _activity.BeginUpdate();
        _activity.Items.Clear();
        _activity.Items.AddRange(recent);
        _activity.EndUpdate();
    }
}
