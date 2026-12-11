namespace Syzygy.Client;

/// <summary>Status / settings window: pairing, poll interval, start at login, per-account status, recent activity.</summary>
public sealed class StatusForm : Form
{
    readonly StatusHost _host;
    readonly Header _header = new();
    readonly AccountList _accounts = new();
    readonly RoundField _server = new("Server URL") { Dock = DockStyle.Fill };
    readonly RoundField _code = new("Pairing code") { Dock = DockStyle.Fill };
    readonly RoundButton _pair = new() { Text = "&Pair", AccessibleName = "Pair" };
    readonly Label _pairResult = new() { AutoSize = false, ForeColor = Theme.Dim, BackColor = Theme.Card, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false, AccessibleRole = AccessibleRole.StaticText, AccessibleName = "Pairing status" };
    readonly RoundField _poll = new("Poll interval in seconds") { Width = 84, Anchor = AnchorStyles.Right };
    readonly SwitchControl _login = new() { AccessibleName = "Start Syzygy when I sign in to Windows", Anchor = AnchorStyles.Right };
    readonly ActivityList _activity = new() { Dock = DockStyle.Fill };
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    string _lastActivity = "";
    string? _pairMessage; Tone _pairTone;
    bool _loading = true;

    public StatusForm(StatusHost host)
    {
        _host = host;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Syzygy";
        Font = Theme.Font(10);
        BackColor = Theme.Bg; ForeColor = Theme.Text;
        DoubleBuffered = true;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(540, 840);
        MinimumSize = new Size(500, 760);
        AcceptButton = _pair;

        _server.Box.Text = host.ServerUrl;
        _server.Box.PlaceholderText = "http://my-server:8787";
        _code.Box.PlaceholderText = "Code shown on the server";
        _poll.Box.Text = Math.Max(Settings.MinPollSeconds, host.PollSeconds).ToString("0.0#");
        _poll.Box.TextAlign = HorizontalAlignment.Right;
        _login.Checked = host.StartAtLogin;

        var accounts = new Group("Accounts");
        accounts.Add(_accounts);

        var conn = new Group("Connection");
        void Field(string label, RoundField f)
        {
            var r = Rows.Make(new ColumnStyle(SizeType.Absolute, 112), new ColumnStyle(SizeType.Percent, 100));
            r.Controls.Add(Rows.Label(label, dim: true), 0, 0);
            f.Margin = new Padding(0, 3, 0, 3);
            r.Controls.Add(f, 1, 0);
            conn.Add(r);
        }
        Field("Server URL", _server);
        Field("Pairing code", _code);
        var act = Rows.Make(new ColumnStyle(SizeType.Percent, 100), new ColumnStyle(SizeType.AutoSize));
        act.Controls.Add(_pairResult, 0, 0);
        act.Controls.Add(_pair, 1, 0);
        conn.Add(act);

        var set = new Group("Settings");
        var pr = Rows.Make(new ColumnStyle(SizeType.Percent, 100), new ColumnStyle(SizeType.AutoSize), new ColumnStyle(SizeType.AutoSize));
        pr.Controls.Add(Rows.Label("Poll interval"), 0, 0);
        _poll.Margin = new Padding(0, 3, 8, 3);
        pr.Controls.Add(_poll, 1, 0);
        pr.Controls.Add(Rows.Label("seconds", dim: true), 2, 0);
        set.Add(pr);
        var lr = Rows.Make(new ColumnStyle(SizeType.Percent, 100), new ColumnStyle(SizeType.AutoSize));
        lr.Controls.Add(Rows.Label("Start Syzygy when I sign in to Windows"), 0, 0);
        _login.Margin = Padding.Empty;
        lr.Controls.Add(_login, 1, 0);
        set.Add(lr);
        if (host.LoginBlocked)
        {
            _login.Enabled = false;
            var note = Rows.Make(new ColumnStyle(SizeType.Percent, 100));
            var l = Rows.Label("Move Syzygy out of OneDrive to enable start at login.", dim: true);
            l.MaximumSize = new Size(Ui.Px(this, 460), 0);
            note.Controls.Add(l, 0, 0);
            set.Add(note);
        }

        var recent = new Group("Recent activity");
        recent.Add(_activity, fill: true);
        recent.AutoSize = false; recent.MinimumSize = new Size(0, 170);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(20, 12, 20, 14), BackColor = Theme.Bg };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var c in new Control[] { _header, accounts, conn, set, recent })
        {
            root.RowStyles.Add(c == recent ? new RowStyle(SizeType.Percent, 100) : new RowStyle());
            root.Controls.Add(c, 0, root.RowCount++);
        }
        _header.Dock = DockStyle.Fill;
        Controls.Add(root);

        var tab = 0;
        foreach (Control c in new Control[] { _server, _code, _pair, _poll, _login, _activity }) c.TabIndex = tab++;

        _pair.Click += async (_, _) => await PairAsync();
        _poll.Box.TextChanged += (_, _) => { if (TryPoll(out var v)) host.SetPoll(v); };
        _poll.Box.Leave += (_, _) => { _poll.Box.Text = Math.Max(Settings.MinPollSeconds, TryPoll(out var v) ? v : host.PollSeconds).ToString("0.0#"); };
        _poll.Box.KeyDown += (_, e) =>
        {
            if (e.KeyCode is not (Keys.Up or Keys.Down)) return;
            var v = (TryPoll(out var cur) ? cur : Settings.MinPollSeconds) + (e.KeyCode == Keys.Up ? 0.5 : -0.5);
            _poll.Box.Text = Math.Clamp(v, Settings.MinPollSeconds, 3600).ToString("0.0#");
            e.Handled = true;
        };
        _login.CheckedChanged += (_, _) => { if (!_loading) host.SetLogin(_login.Checked); };
        _timer.Tick += (_, _) => Refresh_();
        FormClosing += (_, e) => { if (!host.Preview && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };
        VisibleChanged += (_, _) => { _timer.Enabled = Visible; if (Visible) Refresh_(); };
        _loading = false;
    }

    bool TryPoll(out double v) => double.TryParse(_poll.Box.Text, out v) && v >= Settings.MinPollSeconds && v <= 3600;

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Ui.DarkWindow(Handle, mica: true); }

    void SetPairResult(string text, Tone tone) { _pairMessage = text; _pairTone = tone; ShowPairResult(); }

    void ShowPairResult()
    {
        var (text, tone) = _pairMessage is { } m ? (m, _pairTone)
            : _host.IsPaired() ? ("\u2713  Paired with server", Tone.Ok) : ("Not paired yet", Tone.Idle);
        if (_pairResult.Text != text) _pairResult.Text = text;
        var c = Theme.Of(tone);
        if (_pairResult.ForeColor != c) _pairResult.ForeColor = c;
    }

    async Task PairAsync()
    {
        var url = _server.Box.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
        {
            SetPairResult("Enter the server URL, e.g. http://my-server:8787", Tone.Warn);
            _server.Box.Focus();
            return;
        }
        if (_code.Box.Text.Trim().Length == 0) { SetPairResult("Enter the pairing code shown on the server.", Tone.Warn); _code.Box.Focus(); return; }
        if (!Pure.IsSafeServerUrl(u)
            && MessageBox.Show(this, "This server address isn't on Tailscale and isn't HTTPS \u2014 your access token would travel unencrypted. Continue?",
                "Syzygy", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        _pair.Enabled = false;
        SetPairResult("Pairing...", Tone.Busy);
        try
        {
            var first = !_host.IsPaired();
            await _host.Pair(url.TrimEnd('/'), _code.Box.Text);
            if (first && !_host.LoginBlocked) _login.Checked = true; // CheckedChanged persists it
            _code.Box.Clear();
            _pairMessage = null;
            ShowPairResult();
        }
        catch (Exception ex)
        {
            if (!_host.Preview) Log.Warn($"Pairing failed: {ex.Message}");
            SetPairResult(ex is InvalidOperationException ? ex.Message : $"Could not reach the server: {ex.Message}", Tone.Error);
        }
        finally { _pair.Enabled = true; }
    }

    void Refresh_()
    {
        var snap = _host.Snapshot();
        _header.Set(snap.Overall, snap.Tone);
        _accounts.Set(snap.Accounts);
        ShowPairResult();
        var recent = _host.Recent();
        var key = recent.Length + (recent.Length > 0 ? recent[0] : "");
        if (key == _lastActivity) return;
        _lastActivity = key;
        _activity.BeginUpdate();
        _activity.Items.Clear();
        _activity.Items.AddRange(recent);
        _activity.EndUpdate();
    }
}

