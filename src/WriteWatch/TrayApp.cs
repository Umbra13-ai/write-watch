using System.Drawing.Drawing2D;
using Microsoft.Win32;
using WriteWatch.Core;

namespace WriteWatch;

/// <summary>The tray icon, notifications, and the window. Lives for as long as the app runs.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly WatchEngine _engine;
    private readonly NotifyIcon _tray;
    private readonly Icon _normalIcon;
    private readonly Icon _alertIcon;
    private readonly SynchronizationContext _ui;
    private readonly EventWaitHandle _showSignal;
    private readonly Thread _showListener;
    private readonly System.Windows.Forms.Timer _tooltipTimer;
    private MainForm? _window;
    private WriteAlert? _lastShown;
    private volatile bool _closing;

    public TrayApp(string dataDir, string mutexName, bool showWindow)
    {
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _engine = new WatchEngine(new EngineOptions { DataDir = dataDir, UseSensor = true });
        _normalIcon = AppIcons.Load();
        _alertIcon = AppIcons.WithAlertDot(_normalIcon);

        AppTheme.Apply(_engine.Settings.ThemeChoice, force: true);
        _tray = new NotifyIcon { Icon = _normalIcon, Text = Program.AppName, Visible = true, ContextMenuStrip = NewMenu() };
        _tray.DoubleClick += (_, _) => ShowWindow(null);
        _tray.BalloonTipClicked += (_, _) => ShowWindow(_lastShown);

        _engine.AlertRaised += a => _ui.Post(_ => OnAlert(a), null);
        // Windows' app mode can change while running; "System" follows it straight away.
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _engine.Start();

        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, mutexName + ".Show");
        _showListener = new Thread(() =>
        {
            while (_showSignal.WaitOne() && !_closing) _ui.Post(_ => ShowWindow(null), null);
        }) { IsBackground = true, Name = "Show window" };
        _showListener.Start();

        _tooltipTimer = new System.Windows.Forms.Timer { Interval = 15_000 };
        _tooltipTimer.Tick += (_, _) => UpdateTooltip();
        _tooltipTimer.Start();
        UpdateTooltip();

        if (showWindow) ShowWindow(null);
    }

    /// <summary>Asks the copy already running to show its window.</summary>
    public static void SignalRunningCopy(string mutexName)
    {
        if (EventWaitHandle.TryOpenExisting(mutexName + ".Show", out var ev)) { using (ev) ev.Set(); }
    }

    private ContextMenuStrip NewMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add($"Open {Product.Name}", null, (_, _) => ShowWindow(null));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Quit());
        return menu;
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) =>
        _ui.Post(_ => ApplyTheme(), null);

    /// <summary>
    /// Re-checks the theme (after Windows' setting or ours changed). Controls take their colors when they are made,
    /// so on a change the tray menu and an open window are rebuilt in place: same tab, size and position.
    /// </summary>
    private void ApplyTheme()
    {
        if (_closing || !AppTheme.Apply(_engine.Settings.ThemeChoice)) return;
        var oldMenu = _tray.ContextMenuStrip;
        _tray.ContextMenuStrip = NewMenu();
        oldMenu?.Dispose();

        if (_window is null || _window.IsDisposed) return;
        var old = _window;
        bool visible = old.Visible;
        var state = old.WindowState;
        var bounds = state == FormWindowState.Normal ? old.Bounds : old.RestoreBounds;
        int page = old.SelectedPage;
        _window = null;
        old.CloseForReal();
        old.Dispose();
        if (!visible) return;
        var fresh = CreateWindow();
        fresh.StartPosition = FormStartPosition.Manual;
        fresh.Bounds = bounds;
        fresh.SelectedPage = page;
        fresh.Show();
        if (state == FormWindowState.Maximized) fresh.WindowState = state;
    }

    private MainForm CreateWindow()
    {
        _window = new MainForm(_engine);
        _window.AlertsSeen += () => _tray.Icon = _normalIcon;
        // Deferred: the theme change rebuilds the window, which must not happen inside its own Save click.
        _window.SettingsSaved += () => _ui.Post(_ => ApplyTheme(), null);
        return _window;
    }

    private void OnAlert(WriteAlert a)
    {
        _tray.Icon = _alertIcon;
        _window?.OnNewAlert();
        if (!_engine.Settings.ShowNotifications) return;
        _lastShown = a;
        // Windows shows this as a notification; clicking it opens the alert's details.
        string text = a.Why.Length > 200 ? a.Why[..197] + "..." : a.Why;
        _tray.ShowBalloonTip(10_000, Trim(a.Title, 63), text + " Click for details.", ToolTipIcon.Warning);
    }

    private void UpdateTooltip()
    {
        var st = _engine.Status;
        string mode = st.Mode switch { MeasurementMode.Exact => "exact", MeasurementMode.Approximate => "approximate", _ => "starting" };
        long now = _engine.NowMinute;
        long today = MinuteClock.LocalDayStart(MinuteClock.LocalDay(now, _engine.Zone), _engine.Zone);
        long all = _engine.DriveTotals(today, now + 1).Values.Sum();
        _tray.Text = Trim($"{Program.AppName} ({mode})\nDrives today: {Units.FormatBytes(all)}", 127);
    }

    public void ShowWindow(WriteAlert? alert)
    {
        if (_window is null || _window.IsDisposed) CreateWindow();
        _window!.Show();
        if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
        _window.Activate();
        if (alert is not null) _window.ShowAlert(alert);
    }

    private void Quit()
    {
        _closing = true;
        _tooltipTimer.Stop();
        _window?.CloseForReal();
        _tray.Visible = false;
        _showSignal.Set();
        ExitThread();
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closing = true;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _engine.Dispose();
            _tray.Dispose();
            _tooltipTimer.Dispose();
            _showSignal.Dispose();
            _normalIcon.Dispose();
            _alertIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>The app icon, and the tray's alert version of it (the same icon with a red dot).</summary>
internal static class AppIcons
{
    public static Icon Load()
    {
        using var s = typeof(AppIcons).Assembly.GetManifestResourceStream("writewatch.ico")
                      ?? throw new InvalidOperationException("The app icon is missing from the build.");
        return new Icon(s, SystemInformation.SmallIconSize);
    }

    public static Icon WithAlertDot(Icon baseIcon)
    {
        var size = SystemInformation.SmallIconSize;
        using var bmp = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawIcon(baseIcon, new Rectangle(Point.Empty, size));
            float d = size.Width * 0.5f;
            var r = new RectangleF(size.Width - d, 0, d, d);
            using var red = new SolidBrush(Color.FromArgb(220, 38, 38));
            using var ring = new Pen(Color.White, Math.Max(1f, size.Width / 16f));
            g.FillEllipse(red, r);
            g.DrawEllipse(ring, r);
        }
        IntPtr h = bmp.GetHicon();
        using var temp = Icon.FromHandle(h);
        var copy = (Icon)temp.Clone();
        DestroyIcon(h);
        return copy;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
