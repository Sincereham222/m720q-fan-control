using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace M720qFanControl.Tray;

/// <summary>
/// Tray icon + flyout. Runs unelevated: it reads status.json and writes config.json; the SYSTEM
/// service does all hardware access.
/// </summary>
sealed class TrayApp : ApplicationContext
{
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    readonly Mutex _single;
    readonly NotifyIcon _icon = new();
    readonly Flyout _flyout;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    readonly History _history = new();
    readonly ContextMenuStrip _menu = new();

    FanConfig _config = new();
    DateTime _configStamp;
    FanStatus? _status;
    DateTime _statusStamp;
    ServiceState _svc = ServiceState.NotInstalled;
    int _svcCheckCountdown;
    DateTime _flyoutHiddenAt;
    string _iconKey = "";
    string _message = "";
    DateTime _messageUntil;

    public const string ShowEventName = @"Local\M720qFanTrayShow";
    readonly EventWaitHandle _showEvent;
    readonly RegisteredWaitHandle _showWait;

    public bool SetupRunning { get; private set; }

    public TrayApp(Mutex single)
    {
        _single = single;
        _flyout = new Flyout(this);
        _ = _flyout.Handle;   // create now so BeginInvoke works and first show is instant

        BuildMenu();
        _icon.ContextMenuStrip = _menu;
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleFlyout(); };
        _icon.Visible = true;

        _timer.Tick += (_, _) => Poll();
        Poll();
        _timer.Start();

        // a second launch of the exe opens this instance's panel
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent,
            (_, _) => _flyout.BeginInvoke(() => { if (!_flyout.Visible) ToggleFlyout(); else _flyout.Activate(); }), null, -1, false);

        // first run from the download folder: open the panel so the Install button is visible
        if (_svc == ServiceState.NotInstalled) _flyout.BeginInvoke(() => ToggleFlyout());
    }

    // ---------- menu ----------
    void BuildMenu()
    {
        _menu.Items.Add(new ToolStripMenuItem("Open", null, (_, _) => ToggleFlyout()) { Font = new Font(_menu.Font, FontStyle.Bold) });
        _menu.Items.Add(new ToolStripSeparator());
        AddChoice("BIOS automatic", c => c.Mode == "auto", c => c.Mode = "auto");
        foreach (var p in FanConfig.BuiltInProfiles)
            AddChoice($"Curve: {char.ToUpperInvariant(p[0])}{p[1..]}", c => c.Mode == "curve" && c.Profile == p, c => { c.Mode = "curve"; c.Profile = p; });
        AddChoice("Fixed", c => c.Mode == "fixed", c => c.Mode = "fixed");
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("Quit tray", null, (_, _) => Quit()));
        _menu.Opening += (_, _) =>
        {
            foreach (var item in _menu.Items.OfType<ToolStripMenuItem>())
                if (item.Tag is Func<FanConfig, bool> isOn) item.Checked = isOn(_config);
        };
    }

    void AddChoice(string label, Func<FanConfig, bool> isOn, Action<FanConfig> apply) =>
        _menu.Items.Add(new ToolStripMenuItem(label, null, (_, _) => UpdateConfig(apply)) { Tag = isOn });

    // ---------- flyout ----------
    void ToggleFlyout()
    {
        if (_flyout.Visible) { _flyout.Hide(); FlyoutHidden(); return; }
        // the click that deactivated (and hid) the flyout shouldn't reopen it
        if ((DateTime.UtcNow - _flyoutHiddenAt).TotalMilliseconds < 250) return;
        PushToFlyout();
        _flyout.ShowNearTray();
    }

    public void FlyoutHidden() => _flyoutHiddenAt = DateTime.UtcNow;

    // ---------- polling ----------
    void Poll()
    {
        // config (skip while the user is dragging something, so their edit isn't replaced)
        try
        {
            var fi = new FileInfo(Paths.Config);
            if (fi.Exists && fi.LastWriteTimeUtc != _configStamp)
            {
                _config = FanConfig.Load(Paths.Config);
                _configStamp = fi.LastWriteTimeUtc;
            }
        }
        catch { /* keep the last good config; the service reports the error in status.note */ }

        // status
        try
        {
            var fi = new FileInfo(Paths.Status);
            if (fi.Exists && fi.LastWriteTimeUtc != _statusStamp && FanStatus.TryRead(Paths.Status) is { } s)
            {
                _status = s; _statusStamp = fi.LastWriteTimeUtc;
                _history.Add(s);
            }
        }
        catch { }

        if (--_svcCheckCountdown <= 0)
        {
            _svcCheckCountdown = 3;
            _svc = QueryService();
        }

        UpdateIcon();
        PushToFlyout();
    }

    bool StatusFresh => _status is { } s && (DateTime.Now - s.Time).TotalSeconds < Math.Max(15, s.PollSeconds * 4);

    static ServiceState QueryService()
    {
        try
        {
            using var sc = new ServiceController(Paths.ServiceName);
            return sc.Status == ServiceControllerStatus.Running ? ServiceState.Running : ServiceState.Stopped;
        }
        catch (InvalidOperationException) { return ServiceState.NotInstalled; }
    }

    void PushToFlyout()
    {
        var msg = DateTime.UtcNow < _messageUntil ? _message : "";
        _flyout.UpdateData(_config, _status, StatusFresh, _svc, _history, msg);
    }

    // ---------- tray icon ----------
    void UpdateIcon()
    {
        bool fresh = StatusFresh;
        string text; Color color; string tip;
        if (!fresh || _status is null)
        {
            text = "!"; color = Theme.Warn;
            tip = _svc == ServiceState.NotInstalled ? "M720q Fan Control: service not installed" : "M720q Fan Control: service not running";
        }
        else
        {
            var s = _status;
            text = $"{s.Cpu:0}";
            color = Theme.TempColor(s.Cpu);
            var what = s.Emergency ? "EMERGENCY 100%" : s.Mode switch
            {
                "auto" => "BIOS automatic",
                "fixed" => $"Fixed {_config.FixedPercent:0}%",
                _ => $"Curve: {s.Profile}",
            };
            tip = $"CPU {s.Cpu:0}°C · {s.Rpm} rpm · {s.DutyPercent:0}%\n{what}";
        }
        _icon.Text = tip.Length > 127 ? tip[..127] : tip;

        var key = $"{text}|{color.ToArgb()}|{_icon.GetHashCode()}";
        if (key == _iconKey) return;
        _iconKey = key;
        var old = _icon.Icon;
        _icon.Icon = RenderIcon(text, color);
        old?.Dispose();
    }

    static Icon RenderIcon(string text, Color color)
    {
        int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            float px = size * (text.Length >= 3 ? 0.60f : 0.80f);
            using var font = new Font("Segoe UI Semibold", px, FontStyle.Regular, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var brush = new SolidBrush(color);
            g.DrawString(text, font, brush, new RectangleF(-size * 0.2f, 0, size * 1.4f, size + size * 0.06f), sf);
        }
        var h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); }
        finally { DestroyIcon(h); }
    }

    // ---------- actions ----------
    /// <summary>Applies a change to config.json (written in place: users may write that file only).</summary>
    public void UpdateConfig(Action<FanConfig> change)
    {
        var next = _config.Clone();
        change(next);
        try
        {
            var json = next.ToJson();
            FanConfig.Parse(json);   // never write something the service would reject
            if (!File.Exists(Paths.Config)) throw new FileNotFoundException("Install the service first.");
            File.WriteAllText(Paths.Config, json);
            _config = next;
            _configStamp = new FileInfo(Paths.Config).LastWriteTimeUtc;
        }
        catch (Exception e)
        {
            ShowError(e is UnauthorizedAccessException ? "Can't save settings: no write access to config.json. Use Repair." : "Can't save settings: " + e.Message);
        }
        PushToFlyout();
    }

    public void ShowError(string message)
    {
        _message = message;
        _messageUntil = DateTime.UtcNow.AddSeconds(8);
        PushToFlyout();
    }

    /// <summary>Runs this exe elevated with --install / --uninstall.</summary>
    public async void RunSetup(bool install)
    {
        if (SetupRunning) return;
        var exe = Environment.ProcessPath!;
        Process? p;
        try
        {
            p = Process.Start(new ProcessStartInfo(exe, (install ? "--install" : "--uninstall") + " --gui") { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception) { return; }   // UAC prompt cancelled
        if (p is null) return;

        SetupRunning = true; PushToFlyout();
        await Task.Run(p.WaitForExit);
        int code = p.ExitCode;
        p.Dispose();
        SetupRunning = false;

        if (code != 0) { _svcCheckCountdown = 0; Poll(); return; }   // the installer showed the error
        if (!install) { Quit(); return; }

        // installed: continue from the installed copy if we were started from elsewhere
        if (!string.Equals(Path.GetFullPath(exe), Path.GetFullPath(Paths.InstalledExe), StringComparison.OrdinalIgnoreCase))
        {
            ReleaseSingleInstance();
            Process.Start(new ProcessStartInfo(Paths.InstalledExe) { UseShellExecute = true });
            Quit();
            return;
        }
        _svcCheckCountdown = 0; _configStamp = default; Poll();
    }

    void ReleaseSingleInstance()
    {
        try { _single.ReleaseMutex(); } catch { }
        _single.Dispose();
    }

    public void Quit()
    {
        _timer.Stop();
        _icon.Visible = false;
        _flyout.Close();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _showWait.Unregister(null); _showEvent.Dispose(); _icon.Dispose(); _flyout.Dispose(); _timer.Dispose(); _menu.Dispose(); }
        base.Dispose(disposing);
    }
}
