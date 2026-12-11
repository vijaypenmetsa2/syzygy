using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Syzygy.Client;

public enum Tone { Ok, Busy, Warn, Error, Idle }

static class Theme
{
    public static readonly Color Bg = Color.FromArgb(0x1c, 0x1c, 0x1e), Card = Color.FromArgb(0x2c, 0x2c, 0x2e),
        Field = Color.FromArgb(0x1c, 0x1c, 0x1e), Sep = Color.FromArgb(0x3a, 0x3a, 0x3c), Text = Color.FromArgb(0xf2, 0xf2, 0xf7),
        Dim = Color.FromArgb(0x98, 0x98, 0x9d), Accent = Color.FromArgb(0x0a, 0x84, 0xff), Ok = Color.FromArgb(0x30, 0xd1, 0x58),
        Warn = Color.FromArgb(0xff, 0x9f, 0x0a), Err = Color.FromArgb(0xff, 0x45, 0x3a);

    public static Color Of(Tone t) => t switch { Tone.Ok => Ok, Tone.Busy => Accent, Tone.Warn => Warn, Tone.Error => Err, _ => Dim };

    static readonly string Family = FontFamily.Families.Any(f => f.Name == "Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
    static readonly Dictionary<(float, FontStyle, bool), Font> Fonts = [];

    /// <summary>Cached fonts; <paramref name="semi"/> uses Segoe UI Semibold for headings.</summary>
    public static Font Font(float pt = 10, FontStyle st = FontStyle.Regular, bool semi = false)
    {
        if (!Fonts.TryGetValue((pt, st, semi), out var f)) Fonts[(pt, st, semi)] = f = new Font(semi ? "Segoe UI Semibold" : Family, pt, st);
        return f;
    }
}

static class Ui
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr h, string app, string? list);

    public static int Px(Control c, float v) => (int)Math.Round(v * c.DeviceDpi / 96.0);
    public static float S(Control c) => c.DeviceDpi / 96f;
    static int Bgr(Color c) => c.R | c.G << 8 | c.B << 16;

    /// <summary>Dark title bar (+ matching caption colour, Mica and round corners on Windows 11); silently ignored on older Windows.</summary>
    public static void DarkWindow(IntPtr h, bool mica)
    {
        void Set(int a, int v) { try { DwmSetWindowAttribute(h, a, ref v, 4); } catch { } }
        Set(20, 1);
        if (!mica) { Set(33, 2); return; }
        Set(35, Bgr(Theme.Bg)); Set(36, Bgr(Theme.Text)); Set(33, 2); Set(38, 2);
    }

    public static void DarkScroll(Control c) { try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch { } }

    public static GraphicsPath Round(RectangleF r, float rad)
    {
        var d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void Smooth(Graphics g) { g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half; }

    public static void FillRound(Graphics g, RectangleF r, float rad, Color c)
    {
        using var p = Round(r, rad); using var b = new SolidBrush(c); g.FillPath(b, p);
    }

    public static void Ring(Graphics g, RectangleF r, float rad, Color c, float w)
    {
        using var p = Round(r, rad); using var pen = new Pen(c, w); g.DrawPath(pen, p);
    }

    public static void Dot(Graphics g, float cx, float cy, float r, Color c)
    {
        using var b = new SolidBrush(c); g.FillEllipse(b, cx - r, cy - r, r * 2, r * 2);
    }

    public static void Text(Graphics g, string s, Font f, Color c, Rectangle r, Color back, TextFormatFlags fl = 0) =>
        TextRenderer.DrawText(g, s, f, r, c, back, fl | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.Left);

    /// <summary>Simple drawn provider mark (a cloud for OneDrive, a three-sided triangle for Google Drive); not a real logo.</summary>
    public static void Glyph(Graphics g, bool google, float x, float y, float s)
    {
        if (google)
        {
            using var pen = new Pen(Color.Empty, s * 0.17f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            PointF a = new(x + s / 2, y + s * 0.12f), b = new(x + s * 0.08f, y + s * 0.82f), c = new(x + s * 0.92f, y + s * 0.82f);
            pen.Color = Color.FromArgb(0xf4, 0xb4, 0x00); g.DrawLine(pen, a, b);
            pen.Color = Color.FromArgb(0x0f, 0x9d, 0x58); g.DrawLine(pen, b, c);
            pen.Color = Color.FromArgb(0x42, 0x85, 0xf4); g.DrawLine(pen, c, a);
            return;
        }
        using var br = new SolidBrush(Color.FromArgb(0x1b, 0x9e, 0xf0));
        g.FillEllipse(br, x + s * 0.02f, y + s * 0.42f, s * 0.5f, s * 0.46f);
        g.FillEllipse(br, x + s * 0.50f, y + s * 0.48f, s * 0.48f, s * 0.40f);
        g.FillEllipse(br, x + s * 0.22f, y + s * 0.16f, s * 0.46f, s * 0.5f);
        g.FillEllipse(br, x + s * 0.45f, y + s * 0.30f, s * 0.36f, s * 0.4f);
        g.FillRectangle(br, x + s * 0.26f, y + s * 0.60f, s * 0.5f, s * 0.28f);
    }
}

/// <summary>Rounded group panel: a small caption above a #2c2c2e card; rows are added top to bottom.</summary>
sealed class Group : TableLayoutPanel
{
    readonly string _title;
    public Group(string title)
    {
        _title = title;
        DoubleBuffered = true;
        ColumnCount = 1; ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AutoSize = true; Dock = DockStyle.Fill; BackColor = Theme.Bg;
        Padding = new Padding(0, 34, 0, 10);
        Margin = new Padding(0, 0, 0, 6);
        AccessibleName = title; AccessibleRole = AccessibleRole.Grouping;
    }

    /// <summary>Adds a row; <paramref name="fill"/> makes it take the leftover height.</summary>
    public void Add(Control c, bool fill = false, bool separator = true)
    {
        if (separator && Controls.Count > 0)
        {
            RowStyles.Add(new RowStyle());
            Controls.Add(new Panel { Height = 1, BackColor = Theme.Sep, Dock = DockStyle.Fill, Margin = new Padding(16, 0, 0, 0) }, 0, RowCount++);
        }
        RowStyles.Add(fill ? new RowStyle(SizeType.Percent, 100) : new RowStyle());
        c.Dock = DockStyle.Fill; c.Margin = Padding.Empty;
        Controls.Add(c, 0, RowCount++);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Ui.Smooth(e.Graphics);
        var top = Ui.Px(this, 26);
        Ui.FillRound(e.Graphics, new RectangleF(0, top, Width - 1, Height - top - 1), Ui.S(this) * 10, Theme.Card);
        Ui.Text(e.Graphics, _title, Theme.Font(9.5f, semi: true), Theme.Dim, new Rectangle(Ui.Px(this, 6), 0, Width, top - Ui.Px(this, 2)), Theme.Bg);
    }
}

/// <summary>Row helper: a card-coloured table with the given columns.</summary>
static class Rows
{
    public static TableLayoutPanel Make(params ColumnStyle[] cols)
    {
        var t = new TableLayoutPanel { BackColor = Theme.Card, AutoSize = true, ColumnCount = cols.Length, RowCount = 1, Padding = new Padding(16, 7, 16, 7) };
        foreach (var c in cols) t.ColumnStyles.Add(c);
        t.RowStyles.Add(new RowStyle());
        return t;
    }

    public static Label Label(string text, bool dim = false) => new()
    {
        Text = text, AutoSize = true, ForeColor = dim ? Theme.Dim : Theme.Text, BackColor = Theme.Card, Anchor = AnchorStyles.Left,
        Margin = new Padding(0, 4, 8, 4), UseMnemonic = false,
    };
}

/// <summary>Filled rounded button with hover, pressed and focus-ring states.</summary>
sealed class RoundButton : Control, IButtonControl
{
    bool _hot, _down;
    public RoundButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.Selectable | ControlStyles.StandardClick, true);
        TabStop = true; Size = new Size(88, 34); AccessibleRole = AccessibleRole.PushButton; Cursor = Cursors.Hand;
    }

    DialogResult IButtonControl.DialogResult { get; set; }
    void IButtonControl.NotifyDefault(bool value) { }
    public void PerformClick() { if (Enabled) OnClick(EventArgs.Empty); }
    protected override void OnMouseEnter(EventArgs e) { _hot = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hot = _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _down = true; Focus(); Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { _down = false; Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) { _down = true; Invalidate(); e.Handled = true; } base.OnKeyDown(e); }
    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space && _down) { _down = false; Invalidate(); PerformClick(); e.Handled = true; }
        base.OnKeyUp(e);
    }
    protected override bool ProcessMnemonic(char c)
    {
        if (!IsMnemonic(c, Text) || !CanFocus) return false;
        Focus(); PerformClick(); return true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; var s = Ui.S(this);
        g.Clear(Parent?.BackColor ?? Theme.Card);
        Ui.Smooth(g);
        var face = !Enabled ? Theme.Sep : _down ? Color.FromArgb(0x00, 0x60, 0xdf) : _hot ? Color.FromArgb(0x40, 0x9c, 0xff) : Theme.Accent;
        var r = new RectangleF(0, 0, Width, Height); r.Inflate(-3 * s, -3 * s);
        Ui.FillRound(g, r, 8 * s, face);
        if (Focused && ShowFocusCues) Ui.Ring(g, new RectangleF(1 * s, 1 * s, Width - 2 * s - 1, Height - 2 * s - 1), 10 * s, Theme.Accent, 2 * s);
        var fl = TextFormatFlags.HorizontalCenter | (ShowKeyboardCues ? 0 : TextFormatFlags.HidePrefix);
        TextRenderer.DrawText(g, Text, Theme.Font(10, semi: true), Rectangle.Round(r), Enabled ? Color.White : Theme.Dim, face,
            fl | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}

/// <summary>iOS-style switch. Space or click toggles; exposes a checked state to screen readers.</summary>
sealed class SwitchControl : Control
{
    bool _on;
    public SwitchControl()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable | ControlStyles.StandardClick, true);
        TabStop = true; Size = new Size(54, 34); AccessibleRole = AccessibleRole.CheckButton; Cursor = Cursors.Hand;
    }

    public event EventHandler? CheckedChanged;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Checked
    {
        get => _on;
        set { if (_on == value) return; _on = value; Invalidate(); CheckedChanged?.Invoke(this, EventArgs.Empty); AccessibilityNotifyClients(AccessibleEvents.StateChange, -1); }
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new Acc(this);
    sealed class Acc(SwitchControl o) : ControlAccessibleObject(o)
    {
        public override AccessibleStates State => base.State | (o._on ? AccessibleStates.Checked : 0);
        public override string DefaultAction => "Toggle";
        public override void DoDefaultAction() { if (o.Enabled) o.Checked = !o._on; }
    }

    protected override void OnClick(EventArgs e) { if (Enabled) { Focus(); Checked = !_on; } base.OnClick(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space && Enabled) { Checked = !_on; e.Handled = true; } base.OnKeyDown(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; var s = Ui.S(this);
        g.Clear(Parent?.BackColor ?? Theme.Card);
        Ui.Smooth(g);
        float w = 44 * s, h = 26 * s, x = (Width - w) / 2, y = (Height - h) / 2;
        var track = _on ? Theme.Ok : Color.FromArgb(0x48, 0x48, 0x4a);
        if (!Enabled) track = Color.FromArgb(0x38, 0x38, 0x3a);
        Ui.FillRound(g, new RectangleF(x, y, w, h), h / 2, track);
        var knob = h - 4 * s;
        Ui.Dot(g, _on ? x + w - 2 * s - knob / 2 : x + 2 * s + knob / 2, y + h / 2, knob / 2, Enabled ? Color.White : Theme.Dim);
        if (Focused && ShowFocusCues) Ui.Ring(g, new RectangleF(x - 3 * s, y - 3 * s, w + 6 * s, h + 6 * s), (h + 6 * s) / 2, Theme.Accent, 2 * s);
    }
}

/// <summary>Dark filled text field with rounded corners and an accent ring while focused.</summary>
sealed class RoundField : Control
{
    public TextBox Box { get; } = new() { BorderStyle = BorderStyle.None, BackColor = Theme.Field, ForeColor = Theme.Text };
    public RoundField(string accessibleName)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 36; TabStop = false;
        Box.AccessibleName = accessibleName; AccessibleName = accessibleName;
        Box.GotFocus += (_, _) => Invalidate(); Box.LostFocus += (_, _) => Invalidate();
        Controls.Add(Box);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        var p = Ui.Px(this, 10);
        Box.Left = p; Box.Width = Math.Max(10, Width - 2 * p);
        Box.Top = Math.Max(0, (Height - Box.Height) / 2);
    }
    protected override void OnMouseDown(MouseEventArgs e) { Box.Focus(); base.OnMouseDown(e); }
    protected override void OnEnabledChanged(EventArgs e) { Box.Enabled = Enabled; Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; var s = Ui.S(this);
        g.Clear(Parent?.BackColor ?? Theme.Card);
        Ui.Smooth(g);
        var focus = Box.Focused;
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        Ui.FillRound(g, r, 8 * s, Theme.Field);
        Ui.Ring(g, r, 8 * s, focus ? Theme.Accent : Theme.Sep, focus ? 2 * s : 1);
    }
}

/// <summary>Large title plus an overall status line with a coloured dot.</summary>
sealed class Header : Control
{
    string _text = ""; Tone _tone = Tone.Idle;
    public Header()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 74; AccessibleRole = AccessibleRole.StaticText; AccessibleName = "Syzygy";
    }

    public void Set(string text, Tone tone)
    {
        if (text == _text && tone == _tone) return;
        _text = text; _tone = tone; AccessibleDescription = text; Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; var s = Ui.S(this);
        g.Clear(Theme.Bg); Ui.Smooth(g);
        Ui.Text(g, "Syzygy", Theme.Font(22, semi: true), Theme.Text, new Rectangle(Ui.Px(this, 4), 0, Width, Ui.Px(this, 44)), Theme.Bg);
        Ui.Dot(g, 10 * s, 59 * s, 5 * s, Theme.Of(_tone));
        Ui.Text(g, _text, Theme.Font(10.5f), Theme.Dim, new Rectangle(Ui.Px(this, 22), Ui.Px(this, 46), Width - Ui.Px(this, 22), Ui.Px(this, 26)), Theme.Bg);
    }
}

public sealed record AccountRow(string Kind, string Email, string Status, Tone Tone);

/// <summary>Owner-drawn account rows (no grid): provider glyph, email, dot + status. Updated in place.</summary>
sealed class AccountList : Control
{
    AccountRow[] _rows = [];
    public AccountList()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AccessibleRole = AccessibleRole.List; AccessibleName = "Accounts"; BackColor = Theme.Card;
    }

    int RowH => Ui.Px(this, 56);

    public void Set(AccountRow[] rows)
    {
        if (rows.SequenceEqual(_rows) && Height == WantedHeight) return;
        _rows = rows;
        AccessibleDescription = string.Join("; ", rows.Select(r => $"{r.Email}, {r.Status}"));
        Fit();
        Invalidate();
    }

    // Always size to the rows (at least one, for the empty message); comparing row counts missed the 0 -> 1 case.
    int WantedHeight => Math.Max(1, _rows.Length) * RowH;
    void Fit() { if (Height != WantedHeight) { MinimumSize = new Size(0, WantedHeight); Height = WantedHeight; } }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Fit(); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); Fit(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; var s = Ui.S(this);
        g.Clear(Theme.Card); Ui.Smooth(g);
        if (_rows.Length == 0)
        {
            Ui.Text(g, "No accounts yet. Add one in the server web UI.", Theme.Font(10), Theme.Dim, new Rectangle(Ui.Px(this, 16), 0, Width - Ui.Px(this, 32), RowH), Theme.Card);
            return;
        }
        for (var i = 0; i < _rows.Length; i++)
        {
            var r = _rows[i]; var y = i * RowH; var p = Ui.Px(this, 16);
            if (i > 0) { using var pen = new Pen(Theme.Sep, 1); g.DrawLine(pen, p + Ui.Px(this, 44), y, Width, y); }
            Ui.Glyph(g, r.Kind.StartsWith("Google"), p, y + (RowH - 28 * s) / 2, 28 * s);
            var x = p + Ui.Px(this, 44);
            Ui.Text(g, r.Email, Theme.Font(10), Theme.Text, new Rectangle(x, y + Ui.Px(this, 7), Width - x - p, Ui.Px(this, 22)), Theme.Card);
            Ui.Dot(g, x + 4 * s, y + 37 * s, 4 * s, Theme.Of(r.Tone));
            Ui.Text(g, r.Status, Theme.Font(9), Theme.Dim, new Rectangle(x + Ui.Px(this, 14), y + Ui.Px(this, 27), Width - x - p - Ui.Px(this, 14), Ui.Px(this, 20)), Theme.Card);
        }
    }
}

/// <summary>Owner-drawn recent-activity list (a ListBox underneath for scrolling and keyboard support).</summary>
sealed class ActivityList : ListBox
{
    public ActivityList()
    {
        DrawMode = DrawMode.OwnerDrawFixed; BorderStyle = BorderStyle.None; IntegralHeight = false;
        BackColor = Theme.Card; ForeColor = Theme.Text; AccessibleName = "Recent activity"; DoubleBuffered = true;
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); ItemHeight = Ui.Px(this, 30); Ui.DarkScroll(this); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); ItemHeight = Ui.Px(this, 30); }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        var g = e.Graphics;
        var sel = (e.State & DrawItemState.Selected) != 0 && Focused;
        var back = sel ? Color.FromArgb(0x3a, 0x3a, 0x3c) : Theme.Card;
        using (var b = new SolidBrush(back)) g.FillRectangle(b, e.Bounds);
        if (e.Index < 0) return;
        var line = (string)Items[e.Index];
        var split = line.IndexOf("  ", StringComparison.Ordinal);
        var (time, msg) = split > 0 ? (line[..split], line[(split + 2)..]) : ("", line);
        var p = Ui.Px(this, 16); var tw = Ui.Px(this, 72);
        Ui.Text(g, time, Theme.Font(9), Theme.Dim, new Rectangle(e.Bounds.X + p, e.Bounds.Y, tw, e.Bounds.Height), back);
        Ui.Text(g, msg, Theme.Font(10), Theme.Text, new Rectangle(e.Bounds.X + p + tw, e.Bounds.Y, e.Bounds.Width - p * 2 - tw, e.Bounds.Height), back);
    }
}

/// <summary>Dark, accent-highlighted tray menu.</summary>
sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    sealed class Colors : ProfessionalColorTable
    {
        public Colors() { UseSystemColors = false; }
        public override Color ToolStripDropDownBackground => Theme.Card;
        public override Color ImageMarginGradientBegin => Theme.Card;
        public override Color ImageMarginGradientMiddle => Theme.Card;
        public override Color ImageMarginGradientEnd => Theme.Card;
        public override Color MenuItemSelected => Theme.Accent;
        public override Color MenuItemSelectedGradientBegin => Theme.Accent;
        public override Color MenuItemSelectedGradientEnd => Theme.Accent;
        public override Color MenuItemBorder => Theme.Accent;
        public override Color MenuBorder => Theme.Sep;
        public override Color SeparatorDark => Theme.Sep;
        public override Color SeparatorLight => Theme.Sep;
    }

    public DarkMenuRenderer() : base(new Colors()) { RoundedEdges = false; }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = !e.Item.Enabled ? Theme.Dim : Color.White;
        base.OnRenderItemText(e);
    }
}
