using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using M720qFanControl.Setup;

namespace M720qFanControl.Tray;

enum ServiceState { NotInstalled, Stopped, Running }

/// <summary>The panel that pops up above the tray icon (Windows 11 flyout style).</summary>
sealed class Flyout : Form
{
    const int W = 392, H = 564, Pad = 16;
    static readonly string[] ModeKeys = ["auto", "curve", "fixed"];

    readonly TrayApp _app;
    readonly FlatButton _gear = new() { Subtle = true, Glyph = "\uE713" };
    readonly Segmented _mode = new() { Items = ["BIOS", "Curve", "Fixed"] };
    readonly Segmented _profile = new() { Compact = true };
    readonly FlatButton _reset = new() { Glyph = "\uE72C" };
    readonly CurveEditor _curve = new();
    readonly Slider _fixed = new() { Minimum = 20, Maximum = 100, Step = 1 };
    readonly Slider _minDuty = new() { Minimum = FanConfig.MinDutyLow, Maximum = FanConfig.MinDutyHigh, Step = 1 };
    readonly Slider _emergency = new() { Minimum = FanConfig.EmergencyLow, Maximum = FanConfig.EmergencyHigh, Step = 1 };
    readonly Toggle _startup = new();
    readonly FlatButton _openFolder = new() { Text = "Data folder", Glyph = "\uE838" };
    readonly FlatButton _uninstall = new() { Text = "Uninstall", Glyph = "\uE74D" };
    readonly FlatButton _quit = new() { Text = "Quit tray", Glyph = "\uE7E8" };
    readonly FlatButton _action = new() { Primary = true };
    readonly ToolTip _tips = new();

    bool _settings;
    FanConfig _config = new();
    FanStatus? _status;
    bool _fresh;
    ServiceState _svc;
    string _footerOverride = "";
    History _history = new();

    float S => DeviceDpi / 96f;

    public Flyout(TrayApp app)
    {
        _app = app;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Theme.Background;
        ForeColor = Theme.Text;
        KeyPreview = true;
        Text = "M720q Fan Control";
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);

        Controls.AddRange([_gear, _mode, _profile, _reset, _curve, _fixed, _minDuty, _emergency, _startup, _openFolder, _uninstall, _quit, _action]);
        _tips.SetToolTip(_reset, "Reset this curve to its default");
        _tips.SetToolTip(_gear, "Settings");
        _tips.SetToolTip(_curve, "Drag points to edit · double-click to add · right-click to remove");

        _gear.Click += (_, _) => { _settings = !_settings; _gear.Glyph = _settings ? "\uE72B" : "\uE713"; _tips.SetToolTip(_gear, _settings ? "Back" : "Settings"); Relayout(); };
        _mode.SelectionChanged += (_, _) =>
        {
            var m = ModeKeys[_mode.SelectedIndex];
            _app.UpdateConfig(c =>
            {
                c.Mode = m;
                if (m == "curve" && !c.Profiles.ContainsKey(c.Profile)) c.Profile = c.Profiles.Keys.First();
            });
        };
        _profile.SelectionChanged += (_, _) =>
        {
            var name = SelectedProfile();
            _app.UpdateConfig(c => { c.Mode = "curve"; c.Profile = name; });
        };
        _curve.Committed += (_, _) =>
        {
            var name = SelectedProfile();
            var pts = _curve.GetPoints();
            _app.UpdateConfig(c => c.Profiles[name] = pts);
        };
        _reset.Click += (_, _) =>
        {
            var name = SelectedProfile();
            if (FanConfig.DefaultProfiles().TryGetValue(name, out var def)) _app.UpdateConfig(c => c.Profiles[name] = def);
        };
        _fixed.ValueChanged += (_, _) => Invalidate(ContentRect);
        _fixed.Committed += (_, _) => _app.UpdateConfig(c => { c.Mode = "fixed"; c.FixedPercent = _fixed.Value; });
        _minDuty.ValueChanged += (_, _) => { _curve.MinPercent = _minDuty.Value; _curve.Invalidate(); Invalidate(); };
        _minDuty.Committed += (_, _) => _app.UpdateConfig(c => c.MinPercent = _minDuty.Value);
        _emergency.ValueChanged += (_, _) => Invalidate();
        _emergency.Committed += (_, _) => _app.UpdateConfig(c => c.EmergencyTemp = _emergency.Value);
        _startup.CheckedChanged += (_, _) =>
        {
            try { Installer.SetRunAtLogon(_startup.Checked); }
            catch (Exception e) { _startup.Checked = Installer.RunAtLogon; _app.ShowError("Couldn't change startup setting: " + e.Message); }
        };
        _openFolder.Click += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Paths.DataDir}\"") { UseShellExecute = true });
        _uninstall.Click += (_, _) =>
        {
            Hide();
            if (MessageBox.Show("Remove the M720q Fan Control service and tray app?\n\nThe fan goes back to BIOS control.",
                    "Uninstall M720q Fan Control", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                _app.RunSetup(install: false);
        };
        _quit.Click += (_, _) => _app.Quit();
        _action.Click += (_, _) => _app.RunSetup(install: true);

        DpiChanged += (_, _) => Relayout();
        Relayout();
    }

    // ---------- window chrome ----------
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80;          // WS_EX_TOOLWINDOW: no taskbar / Alt+Tab entry
            cp.ClassStyle |= 0x20000;    // CS_DROPSHADOW
            return cp;
        }
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1, round = 2, border = ColorTranslator.ToWin32(Theme.Stroke);
        DwmSetWindowAttribute(Handle, 20, ref dark, 4);      // DWMWA_USE_IMMERSIVE_DARK_MODE
        DwmSetWindowAttribute(Handle, 33, ref round, 4);     // DWMWA_WINDOW_CORNER_PREFERENCE = round
        DwmSetWindowAttribute(Handle, 34, ref border, 4);    // DWMWA_BORDER_COLOR
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (_curve.IsEditing) return;
        Hide();
        _app.FlyoutHidden();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) { Hide(); _app.FlyoutHidden(); e.Handled = true; }
        base.OnKeyDown(e);
    }

    public void ShowNearTray()
    {
        var screen = Screen.FromPoint(Cursor.Position);
        var wa = screen.WorkingArea; var b = screen.Bounds;
        // size for the target monitor's DPI before placing
        Relayout();
        int m = (int)(12 * S);
        int x = wa.Right - Width - m, y = wa.Bottom - Height - m;
        if (wa.Top > b.Top) y = wa.Top + m;                  // taskbar at the top
        else if (wa.Left > b.Left) x = wa.Left + m;          // taskbar on the left
        Location = new Point(x, y);
        _settings = false; _gear.Glyph = "\uE713";
        SyncControls();
        Relayout();
        Show();
        Activate();
        _mode.Focus();
    }

    // ---------- data ----------
    public void UpdateData(FanConfig config, FanStatus? status, bool fresh, ServiceState svc, History history, string footerOverride)
    {
        _config = config; _status = status; _fresh = fresh; _svc = svc; _history = history; _footerOverride = footerOverride;
        if (!Visible) return;
        SyncControls();
        Invalidate();
    }

    string SelectedProfile() =>
        _profile.SelectedIndex >= 0 && _profile.SelectedIndex < _profileNames.Length ? _profileNames[_profile.SelectedIndex] : _config.Profile;

    void SyncControls()
    {
        _mode.SelectedIndex = Array.IndexOf(ModeKeys, _config.Mode);

        var names = FanConfig.BuiltInProfiles.Where(_config.Profiles.ContainsKey)
            .Concat(_config.Profiles.Keys.Where(k => !FanConfig.BuiltInProfiles.Contains(k))).Take(5).ToArray();
        var labels = names.Select(n => char.ToUpperInvariant(n[0]) + n[1..]).ToArray();
        if (!_profile.Items.SequenceEqual(labels, StringComparer.Ordinal)) _profile.Items = labels;
        _profileNames = names;
        int pi = Array.IndexOf(names, _config.Profile);
        _profile.SelectedIndex = pi >= 0 ? pi : 0;
        _reset.Enabled = FanConfig.BuiltInProfiles.Contains(SelectedProfile());

        if (!_curve.IsEditing && _config.Profiles.TryGetValue(SelectedProfile(), out var pts)) _curve.SetPoints(pts);
        _curve.MinPercent = _minDuty.Dragging ? _minDuty.Value : _config.MinPercent;
        _curve.EmergencyTemp = _config.EmergencyTemp;
        _curve.Inactive = _config.Mode != "curve";
        _curve.Live = _fresh && _status is { CurveTemp: { } t } && _status.Mode == "curve" && !_status.Emergency
            ? (t, _status.TargetPercent ?? _status.DutyPercent) : null;
        _curve.Invalidate();

        _fixed.Minimum = _config.MinPercent;
        if (!_fixed.Dragging) _fixed.Value = Math.Max(_config.FixedPercent, _config.MinPercent);
        if (!_minDuty.Dragging) _minDuty.Value = _config.MinPercent;
        if (!_emergency.Dragging) _emergency.Value = _config.EmergencyTemp;
        _startup.Checked = Installer.RunAtLogon;
        _startup.Enabled = File.Exists(Paths.InstalledExe);
        _uninstall.Enabled = _svc != ServiceState.NotInstalled;

        _action.Visible = _svc != ServiceState.Running || !_fresh;
        _action.Text = _app.SetupRunning ? "Working…" : _svc == ServiceState.NotInstalled ? "Install" : "Repair";
        _action.Enabled = !_app.SetupRunning;
        LayoutFooterButton();

        // show the panel for the current mode (it can change from the tray menu or a hand edit)
        bool curve = _config.Mode == "curve", fixd = _config.Mode == "fixed";
        if (!_settings && (_curve.Visible != curve || _fixed.Visible != fixd)) Relayout();
    }

    string[] _profileNames = [];   // keys for the capitalised labels shown in _profile

    // ---------- layout ----------
    RectangleF R(float x, float y, float w, float h) => new(x * S, y * S, w * S, h * S);
    Rectangle RI(float x, float y, float w, float h) => Rectangle.Round(R(x, y, w, h));
    Rectangle ContentRect => RI(0, 172, W, 336);

    void Relayout()
    {
        ClientSize = new Size((int)(W * S), (int)(H * S));
        _gear.Bounds = RI(W - Pad - 34, 12, 34, 34);
        _mode.Bounds = RI(Pad, 176, W - 2 * Pad, 36);
        _profile.Bounds = RI(Pad, 224, W - 2 * Pad - 42, 32);
        _reset.Bounds = RI(W - Pad - 34, 224, 34, 32);
        _curve.Bounds = RI(Pad, 264, W - 2 * Pad, 236);
        _fixed.Bounds = RI(Pad - 4, 300, W - 2 * Pad + 8, 36);

        _minDuty.Bounds = RI(Pad - 4, 198, W - 2 * Pad + 8, 32);
        _emergency.Bounds = RI(Pad - 4, 278, W - 2 * Pad + 8, 32);
        _startup.Bounds = RI(W - Pad - 60, 334, 60, 32);
        _openFolder.Bounds = RI(Pad, 384, (W - 2 * Pad - 8) / 2f, 34);
        _uninstall.Bounds = RI(Pad + (W - 2 * Pad - 8) / 2f + 8, 384, (W - 2 * Pad - 8) / 2f, 34);
        _quit.Bounds = RI(Pad, 426, W - 2 * Pad, 34);
        LayoutFooterButton();

        bool curve = _config.Mode == "curve", fixd = _config.Mode == "fixed";
        _mode.Visible = !_settings;
        _profile.Visible = _reset.Visible = _curve.Visible = !_settings && curve;
        _fixed.Visible = !_settings && fixd;
        _minDuty.Visible = _emergency.Visible = _startup.Visible = _openFolder.Visible = _uninstall.Visible = _quit.Visible = _settings;
        Invalidate();
    }

    void LayoutFooterButton()
    {
        var w = Math.Max(88 * S, Draw.Measure(_action.Text, Theme.Semibold(13 * S)).Width + 28 * S);
        _action.Bounds = new Rectangle((int)(W * S - Pad * S - w), (int)(522 * S), (int)w, (int)(32 * S));
    }

    // ---------- painting ----------
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Draw.Smooth(g);
        g.Clear(Theme.Background);

        // header
        Draw.Text(g, _settings ? "Settings" : "Fan Control", Theme.Semibold(18 * S), Theme.Text, R(Pad, 12, 240, 24));
        Draw.Text(g, Subtitle(), Theme.Font(12 * S), Theme.TextDim, R(Pad, 37, W - 2 * Pad - 40, 16));

        // stat tiles
        float tw = (W - 2 * Pad - 16) / 3f;
        var s = _fresh ? _status : null;
        DrawTile(g, R(Pad, 64, tw, 98), "CPU", s is null ? "--" : $"{s.Cpu:0}", "°C",
            s is null ? Theme.TextDim : Theme.TempColor(s.Cpu), _history.Cpu, 8);
        DrawTile(g, R(Pad + tw + 8, 64, tw, 98), "Fan", s is null ? "--" : $"{s.Rpm:#,0}", "rpm",
            Theme.Text, _history.Rpm, 600);
        DrawTile(g, R(Pad + 2 * (tw + 8), 64, tw, 98), "Duty", s is null ? "--" : $"{s.DutyPercent:0}", "%",
            Theme.Text, _history.Duty, 10);

        if (_settings) PaintSettings(g);
        else if (_config.Mode == "fixed") PaintFixed(g);
        else if (_config.Mode == "auto") PaintAuto(g);

        // footer
        using (var sep = new Pen(Theme.Stroke, 1)) g.DrawLine(sep, 0, 512 * S, Width, 512 * S);
        var (dot, text) = Footer();
        float dy = 538 * S;
        using (var b = new SolidBrush(dot)) g.FillEllipse(b, Pad * S, dy - 4 * S, 8 * S, 8 * S);
        float textRight = _action.Visible ? _action.Left - 10 * S : Width - Pad * S;
        Draw.Text(g, text, Theme.Font(12 * S), Theme.TextDim, new RectangleF((Pad + 16) * S, 522 * S, textRight - (Pad + 16) * S, 32 * S),
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
    }

    string Subtitle()
    {
        if (_settings) return "Applies to all modes";
        var what = _config.Mode switch
        {
            "auto" => "BIOS automatic",
            "fixed" => $"Fixed at {_config.FixedPercent:0}%",
            _ => $"Curve · {Cap(_config.Profile)}",
        };
        if (_fresh && _status is { } s)
        {
            if (s.Emergency) return what + "  ·  emergency override";
            return what + (s.Control == "manual" ? "  ·  app in control" : "  ·  BIOS in control");
        }
        return what;
    }

    static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    (Color, string) Footer()
    {
        if (_footerOverride.Length > 0) return (Theme.Warn, _footerOverride);
        if (_svc == ServiceState.NotInstalled)
            return (Theme.Warn, _fresh ? "Old PowerShell version is running. Install to upgrade." : "Service not installed.");
        if (_svc == ServiceState.Stopped || !_fresh) return (Theme.Warn, "Service is not running.");
        var s = _status!;
        if (s.Emergency) return (Theme.Hot, $"Emergency: CPU at or above {_config.EmergencyTemp:0}°C, fan at 100%.");
        if (s.Note.Length > 0) return (Theme.Warn, Cap(s.Note));
        return (Theme.Good, $"Service running · ambient {s.Ambient:0}°C · hottest core {s.CpuHot:0}°C");
    }

    void DrawTile(Graphics g, RectangleF r, string label, string value, string unit, Color valueColor,
        IReadOnlyList<double> series, double minSpan)
    {
        Draw.FillRound(g, r, 8 * S, Theme.Card);
        Draw.StrokeRound(g, r, 8 * S, Theme.Stroke);
        Draw.Text(g, label, Theme.Font(12 * S), Theme.TextDim, new RectangleF(r.X + 12 * S, r.Y + 8 * S, r.Width - 16 * S, 16 * S));
        var vf = Theme.Semibold(26 * S);
        var vs = Draw.Measure(value, vf);
        Draw.Text(g, value, vf, valueColor, new RectangleF(r.X + 10 * S, r.Y + 26 * S, vs.Width + 4, 34 * S));
        Draw.Text(g, unit, Theme.Font(12 * S), Theme.TextDim, new RectangleF(r.X + 10 * S + vs.Width + 3 * S, r.Y + 38 * S, 40 * S, 18 * S));

        // sparkline
        if (series.Count < 2) return;
        var area = new RectangleF(r.X + 1, r.Bottom - 30 * S, r.Width - 2, 26 * S);
        // scale to the recent data, but never to less than minSpan so sensor noise stays flat
        double max = series.Max(), min = series.Min();
        if (max - min < minSpan) { double mid = (max + min) / 2; min = mid - minSpan / 2; max = mid + minSpan / 2; }
        double padding = (max - min) * 0.1; min -= padding; max += padding;
        var pts = new PointF[series.Count];
        for (int i = 0; i < series.Count; i++)
        {
            float x = area.Left + (float)i / (History.Capacity - 1) * area.Width + (History.Capacity - series.Count) * area.Width / (History.Capacity - 1);
            float y = area.Bottom - (float)((series[i] - min) / (max - min)) * area.Height;
            pts[i] = new PointF(x, y);
        }
        var c = valueColor == Theme.Text ? Theme.Accent : valueColor;
        var state = g.Save();
        using (var clip = Draw.Round(r, 8 * S)) g.SetClip(clip);
        var poly = pts.Concat([new PointF(pts[^1].X, r.Bottom), new PointF(pts[0].X, r.Bottom)]).ToArray();
        using (var fill = new LinearGradientBrush(new RectangleF(area.X, area.Y - 1, area.Width, area.Height + 6 * S),
                   Theme.WithAlpha(c, 60), Theme.WithAlpha(c, 0), LinearGradientMode.Vertical))
            g.FillPolygon(fill, poly);
        using (var pen = new Pen(Theme.WithAlpha(c, 200), 1.5f * S) { LineJoin = LineJoin.Round })
            g.DrawLines(pen, pts);
        g.Restore(state);
    }

    void PaintFixed(Graphics g)
    {
        var big = Theme.Semibold(44 * S);
        var v = $"{_fixed.Value:0}";
        var size = Draw.Measure(v, big);
        Draw.Text(g, v, big, Theme.Text, new RectangleF(Pad * S - 2 * S, 226 * S, size.Width + 4, 60 * S));
        Draw.Text(g, "%", Theme.Font(20 * S), Theme.TextDim, new RectangleF(Pad * S + size.Width, 246 * S, 40 * S, 30 * S));
        Draw.Text(g, "Fixed fan duty", Theme.Font(12 * S), Theme.TextDim, R(W / 2f, 236, W / 2f - Pad, 20), TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        if (_fresh && _status is { Mode: "fixed" } s)
            Draw.Text(g, $"{s.Rpm:#,0} rpm now", Theme.Font(12 * S), Theme.TextFaint, R(W / 2f, 256, W / 2f - Pad, 20), TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        var lf = Theme.Font(11 * S);
        Draw.Text(g, $"{_fixed.Minimum:0}%", lf, Theme.TextFaint, R(Pad, 338, 60, 16));
        Draw.Text(g, "100%", lf, Theme.TextFaint, R(W - Pad - 60, 338, 60, 16), TextFormatFlags.Right);
        Draw.Text(g, $"The fan holds this speed whatever the temperature. If the CPU reaches {_config.EmergencyTemp:0}°C it still goes to 100% until it cools by 5°C.",
            Theme.Font(12 * S), Theme.TextDim, R(Pad, 370, W - 2 * Pad, 60), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak);
    }

    void PaintAuto(Graphics g)
    {
        var card = R(Pad, 228, W - 2 * Pad, 104);
        Draw.FillRound(g, card, 8 * S, Theme.Card);
        Draw.StrokeRound(g, card, 8 * S, Theme.Stroke);
        Draw.Fan(g, new PointF((Pad + 30) * S, 259 * S), 14 * S, Theme.Accent);
        Draw.Text(g, "Lenovo BIOS is in control", Theme.Semibold(14 * S), Theme.Text, R(Pad + 56, 244, W - 2 * Pad - 70, 30));
        Draw.Text(g, "The firmware's own fan curve is used, exactly as without this app. Choose Curve or Fixed above to take over.",
            Theme.Font(12 * S), Theme.TextDim, R(Pad + 16, 282, W - 2 * Pad - 32, 60), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak);
    }

    void PaintSettings(Graphics g)
    {
        var lbl = Theme.Font(13 * S); var val = Theme.Semibold(13 * S);
        Draw.Text(g, "Minimum fan duty", lbl, Theme.Text, R(Pad, 176, 240, 22));
        Draw.Text(g, $"{_minDuty.Value:0}%", val, Theme.Text, R(W - Pad - 80, 176, 80, 22), TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        Draw.Text(g, "Never slower than this, in Curve and Fixed mode.", Theme.Font(11 * S), Theme.TextFaint, R(Pad, 230, W - 2 * Pad, 16));

        Draw.Text(g, "Emergency full speed at", lbl, Theme.Text, R(Pad, 256, 240, 22));
        Draw.Text(g, $"{_emergency.Value:0}°C", val, Theme.Hot, R(W - Pad - 80, 256, 80, 22), TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        Draw.Text(g, "100% until the CPU is 5°C cooler, whatever the mode.", Theme.Font(11 * S), Theme.TextFaint, R(Pad, 310, W - 2 * Pad, 16));

        Draw.Text(g, "Start tray at sign-in", lbl, _startup.Enabled ? Theme.Text : Theme.TextFaint, R(Pad, 334, 240, 32));
        using (var sep = new Pen(Theme.Stroke, 1)) g.DrawLine(sep, Pad * S, 374 * S, (W - Pad) * S, 374 * S);

        Draw.Text(g, $"M720q Fan Control {Application.ProductVersion.Split('+')[0]}  ·  NCT6686D via PawnIO", Theme.Font(11 * S), Theme.TextFaint,
            R(Pad, 470, W - 2 * Pad, 16));
        Draw.Text(g, "Not affiliated with Lenovo. Use at your own risk.", Theme.Font(11 * S), Theme.TextFaint, R(Pad, 487, W - 2 * Pad, 16));
    }
}

/// <summary>Recent samples for the sparklines (one per service update).</summary>
sealed class History
{
    public const int Capacity = 90;
    readonly List<double> _cpu = [], _rpm = [], _duty = [];
    DateTime _last;
    public IReadOnlyList<double> Cpu => _cpu;
    public IReadOnlyList<double> Rpm => _rpm;
    public IReadOnlyList<double> Duty => _duty;

    public void Add(FanStatus s)
    {
        if (s.Time == _last) return;
        _last = s.Time;
        Push(_cpu, s.Cpu); Push(_rpm, s.Rpm); Push(_duty, s.DutyPercent);
    }

    static void Push(List<double> l, double v) { l.Add(v); if (l.Count > Capacity) l.RemoveAt(0); }
}
