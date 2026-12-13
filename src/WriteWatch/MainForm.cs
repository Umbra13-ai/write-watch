using System.Diagnostics;
using System.Globalization;
using WriteWatch.Core;

namespace WriteWatch;

/// <summary>The main window: top writers, app history, drives, alerts, settings and help.</summary>
internal sealed class MainForm : Form
{
    private readonly WatchEngine _engine;
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 5000 };
    private readonly ToolStripStatusLabel _statusMode = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _statusSelf = new();
    private readonly ToolStripDropDownButton _statusProblems = new() { Visible = false };
    private bool _reallyClose;

    // Top writers
    private readonly ListView _top = NewList(("App", 200), ("Written", 90), ("Share", 60), ("Drive", 150), ("Program", 420));
    private readonly RadioButton _topHour = new() { Text = "Last hour", AutoSize = true, Checked = true };
    private readonly RadioButton _topToday = new() { Text = "Today", AutoSize = true };
    private readonly RadioButton _topWeek = new() { Text = "Last 7 days", AutoSize = true };
    private readonly Label _topSummary = new() { AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private readonly Label _modeBanner = new() { AutoSize = true, MaximumSize = new Size(900, 0), Padding = new Padding(8), Margin = new Padding(0, 0, 0, 6) };

    // App history
    private readonly ComboBox _appPick = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 260, AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
    private readonly ComboBox _appRange = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly BarChart _appChart = new() { Dock = DockStyle.Fill, MinimumSize = new Size(300, 200) };
    private readonly TextBox _appDetails = ReadOnlyText();

    // Drives
    private readonly ListView _drives = NewList(("Drive", 150), ("Model", 230), ("Type", 70), ("Last minute", 90), ("Today", 80), ("Last 7 days", 90), ("Lifetime written", 120), ("Life used", 70), ("Power-on hours", 100));
    private readonly BarChart _driveChart = new() { Dock = DockStyle.Fill, MinimumSize = new Size(300, 160) };
    private readonly TextBox _driveHistory = ReadOnlyText();

    // Alerts
    private readonly ListView _alerts = NewList(("Time", 130), ("Rule", 170), ("App or drive", 200), ("Amount", 90));
    private readonly TextBox _alertWhy = ReadOnlyText();
    private readonly Button _alertOpenApp = new() { Text = "Show this app's history", AutoSize = true, Enabled = false };

    private readonly SettingsPage _settingsPage;

    public event Action? AlertsSeen;

    /// <summary>Settings were saved from the Settings tab (the tray re-checks the theme).</summary>
    public event Action? SettingsSaved;

    /// <summary>The open tab, so a window rebuilt for a theme change opens where the old one was.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int SelectedPage { get => _tabs.SelectedIndex; set => _tabs.SelectedIndex = Math.Clamp(value, 0, _tabs.TabCount - 1); }

    public MainForm(WatchEngine engine)
    {
        _engine = engine;
        Text = Program.AppName;
        Icon = AppIcons.Load();
        AutoScaleMode = AutoScaleMode.Font;
        Font = new Font("Segoe UI", 9f);
        ClientSize = new Size(1040, 680);
        MinimumSize = new Size(760, 480);
        StartPosition = FormStartPosition.CenterScreen;

        _settingsPage = new SettingsPage(engine) { Dock = DockStyle.Fill };
        _settingsPage.Saved += () => SettingsSaved?.Invoke();
        _tabs.TabPages.Add(Page("Top writers", BuildTop()));
        _tabs.TabPages.Add(Page("App history", BuildAppHistory()));
        _tabs.TabPages.Add(Page("Drives", BuildDrives()));
        _tabs.TabPages.Add(Page("Alerts", BuildAlerts()));
        _tabs.TabPages.Add(Page("Settings", _settingsPage));
        _tabs.TabPages.Add(Page("Help", BuildHelp()));
        _tabs.SelectedIndexChanged += (_, _) => RefreshCurrent();

        var status = new StatusStrip { SizingGrip = false };
        status.Items.AddRange(new ToolStripItem[] { _statusMode, _statusProblems, _statusSelf });
        Controls.Add(_tabs);
        Controls.Add(status);

        _refresh.Tick += (_, _) => { if (Visible && WindowState != FormWindowState.Minimized) RefreshCurrent(); };
        _refresh.Start();
        Shown += (_, _) => RefreshCurrent();
    }

    // ---- Building the pages ---------------------------------------------------------------------------------

    private Control BuildTop()
    {
        var choose = Row(new Label { Text = "Show:", AutoSize = true, Padding = new Padding(0, 4, 6, 0) }, _topHour, _topToday, _topWeek);
        foreach (var rb in new[] { _topHour, _topToday, _topWeek }) rb.CheckedChanged += (_, _) => { if (rb.Checked) RefreshTop(); };
        _top.DoubleClick += (_, _) => { if (_top.SelectedItems.Count > 0) OpenAppHistory((string)_top.SelectedItems[0].Tag!); };
        var hint = new Label { Text = "Double-click an app to see its history.", AutoSize = true, ForeColor = SystemColors.GrayText, Padding = new Padding(0, 4, 0, 0) };
        return Stack(_modeBanner, choose, Fill(_top), _topSummary, hint);
    }

    private Control BuildAppHistory()
    {
        _appRange.Items.AddRange(new object[] { "Last 2 hours, by minute", "Last 7 days, by hour", "Last 90 days, by day" });
        _appRange.SelectedIndex = 1;
        _appRange.SelectedIndexChanged += (_, _) => RefreshAppHistory();
        _appPick.SelectedIndexChanged += (_, _) => RefreshAppHistory();
        _appPick.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) RefreshAppHistory(); };
        var top = Row(new Label { Text = "App:", AutoSize = true, Padding = new Padding(0, 4, 4, 0) }, _appPick,
            new Label { Text = "Range:", AutoSize = true, Padding = new Padding(16, 4, 4, 0) }, _appRange);
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 300 };
        split.Panel1.Controls.Add(_appChart);
        split.Panel2.Controls.Add(_appDetails);
        return Stack(top, Fill(split));
    }

    private Control BuildDrives()
    {
        _drives.SelectedIndexChanged += (_, _) => RefreshDriveChart();
        var caption = new Label { Text = "Daily writes to the selected drive, last 30 days (the drive's own counter, all programs):", AutoSize = true, Padding = new Padding(0, 8, 0, 4) };
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 600 };
        split.Panel1.Controls.Add(_driveChart);
        split.Panel2.Controls.Add(_driveHistory);
        return Stack(Fixed(_drives, LogicalToDeviceUnits(140)), caption, Fill(split));
    }

    private Control BuildAlerts()
    {
        _alerts.SelectedIndexChanged += (_, _) => ShowSelectedAlert();
        _alertOpenApp.Click += (_, _) =>
        {
            if (_alerts.SelectedItems.Count > 0 && _alerts.SelectedItems[0].Tag is WriteAlert a && a.Kind != AlertKind.DriveDay) OpenAppHistory(a.Subject);
        };
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 300 };
        split.Panel1.Controls.Add(_alerts);
        split.Panel2.Controls.Add(Stack(Fill(_alertWhy), _alertOpenApp));
        return split;
    }

    private Control BuildHelp()
    {
        string guide;
        using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("GUIDE.md"))
            guide = s is null ? "The guide is missing from this build." : new StreamReader(s).ReadToEnd();
        var v = typeof(MainForm).Assembly.GetName().Version;
        var about = new Label
        {
            AutoSize = true,
            Text = $"{Program.AppName} {v?.ToString(3)}. Copyright (c) 2026 Umbra. MIT License. Data folder: {_engine.DataDir}",
            Padding = new Padding(0, 0, 0, 6),
        };
        var open = new Button { Text = "Open data folder", AutoSize = true };
        open.Click += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_engine.DataDir}\"") { UseShellExecute = false });
        var text = ReadOnlyText();
        text.Text = guide.Replace("\r\n", "\n").Replace("\n", "\r\n");
        return Stack(Row(about, open), Fill(text));
    }

    // ---- Refreshing -----------------------------------------------------------------------------------------

    private void RefreshCurrent()
    {
        RefreshStatus();
        switch (_tabs.SelectedIndex)
        {
            case 0: RefreshTop(); break;
            case 1: RefreshAppHistory(); break;
            case 2: RefreshDrives(); break;
            case 3: RefreshAlerts(); AlertsSeen?.Invoke(); break;
        }
    }

    private void RefreshStatus()
    {
        var st = _engine.Status;
        _statusMode.Text = st.Mode switch
        {
            MeasurementMode.Exact => "Measuring: kernel disk events (exact).",
            MeasurementMode.Approximate => "Measuring: process write counters (approximate)." +
                (st.UnreadableProcesses > 0 ? $" {st.UnreadableProcesses} processes (mostly Windows services) can't be read without the sensor." : "") +
                (st.SensorProblem is null ? "" : " Sensor: " + st.SensorProblem),
            _ => "Starting...",
        } + (st.LastError is null ? "" : "  " + st.LastError);
        double hours = Math.Max((DateTime.UtcNow - st.StartedUtc).TotalHours, 1 / 60.0);
        _statusSelf.Text = $"{Product.Name} itself: {Units.FormatBytes(st.SelfWrittenBytes)} written since start (about {Units.FormatBytes((long)(st.SelfWrittenBytes / hours * 24))}/day)";
        _statusProblems.Visible = st.Problems.Count > 0;
        if (st.Problems.Count > 0)
        {
            _statusProblems.Text = st.Problems.Count == 1 ? "1 note" : $"{st.Problems.Count} notes";
            _statusProblems.DropDownItems.Clear();
            foreach (var p in st.Problems) _statusProblems.DropDownItems.Add(p);
        }

        bool exact = st.Mode == MeasurementMode.Exact;
        _modeBanner.BackColor = exact ? AppTheme.Colors.ExactBack : AppTheme.Colors.ApproxBack;
        _modeBanner.ForeColor = exact ? AppTheme.Colors.ExactText : AppTheme.Colors.ApproxText;
        _modeBanner.Text = exact
            ? "Exact: these are bytes that reached each disk, charged to the program that wrote them."
            : $"Approximate: the {Product.Name} sensor isn't running, so these are each program's own write counters. They also count " +
              "writes to network shares and pipes and data that never reached the disk, and can't say which drive. " +
              "Install with \"Measure exact disk writes\" ticked for exact numbers (see Help).";
    }

    private void RefreshTop()
    {
        long now = _engine.NowMinute;
        long from = _topHour.Checked ? now - 59
            : _topToday.Checked ? MinuteClock.LocalDayStart(MinuteClock.LocalDay(now, _engine.Zone), _engine.Zone)
            : now - 7 * 1440 + 1;
        var totals = _engine.AppTotals(from, now + 1);
        long all = totals.Values.Sum(t => t.Bytes);
        string? selected = _top.SelectedItems.Count > 0 ? (string)_top.SelectedItems[0].Tag! : null;
        _top.BeginUpdate();
        _top.Items.Clear();
        foreach (var (app, t) in totals.OrderByDescending(kv => kv.Value.Bytes).Take(200))
        {
            var info = _engine.AppInfo(app);
            string program = info is null ? "" : (info.Product is null ? "" : info.Product + "  ") + string.Join("; ", info.Paths.Take(2));
            var item = new ListViewItem(new[]
            {
                app, Units.FormatBytes(t.Bytes), all > 0 ? (t.Bytes * 100.0 / all).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "",
                string.Join(", ", t.PerDisk.OrderByDescending(kv => kv.Value).Select(kv => kv.Key < 0 ? "not known" : _engine.DiskLabel(kv.Key))), program,
            }) { Tag = app };
            if (_engine.Settings.IsIgnored(app)) item.ForeColor = SystemColors.GrayText;
            _top.Items.Add(item);
            if (app == selected) item.Selected = true;
        }
        _top.EndUpdate();
        var drives = _engine.DriveTotals(from, now + 1);
        _topSummary.Text = $"All apps: {Units.FormatBytes(all)}.   Drives received: " +
            (drives.Count == 0 ? "not measured yet" : string.Join(", ", drives.OrderBy(kv => kv.Key).Select(kv => $"{_engine.DiskLabel(kv.Key)} {Units.FormatBytes(kv.Value)}"))) + ".";
    }

    private void RefreshAppHistory()
    {
        // Keep the list of apps current without losing what the user typed.
        string typed = _appPick.Text;
        long now = _engine.NowMinute;
        var apps = _engine.AppTotals(now - 7 * 1440, now + 1).OrderByDescending(kv => kv.Value.Bytes).Select(kv => kv.Key).ToList();
        if (!apps.SequenceEqual(_appPick.Items.Cast<string>()))
        {
            _appPick.BeginUpdate();
            _appPick.Items.Clear();
            _appPick.Items.AddRange(apps.Cast<object>().ToArray());
            _appPick.EndUpdate();
            _appPick.Text = typed;
        }
        string app = _appPick.Text.Trim();
        if (app.Length == 0 && apps.Count > 0) { app = apps[0]; _appPick.Text = app; }
        if (app.Length == 0) { _appChart.SetData(Array.Empty<long>(), Array.Empty<string>()); _appDetails.Text = ""; return; }

        var f = UsageStore.SeriesFilter.ForApp(app);
        var lim = AlertRules.LimitsFor(_engine.Settings, app);
        long[] values;
        string[] labels;
        long? limit = null;
        string? limitText = null;
        switch (_appRange.SelectedIndex)
        {
            case 0:
                values = _engine.MinuteSeries(f, now, 120);
                labels = Enumerable.Range(0, 120).Select(i => LocalTime(now - 119 + i).ToString("HH:mm", CultureInfo.InvariantCulture)).ToArray();
                if (lim.SustainedBytesPerSecond > 0) { limit = (long)(lim.SustainedBytesPerSecond * 60); limitText = $"sustained limit {Units.FormatRate(lim.SustainedBytesPerSecond)}"; }
                break;
            case 2:
                var today = MinuteClock.LocalDay(now, _engine.Zone);
                values = _engine.DaySeries(f, today.AddDays(-89), 90);
                labels = Enumerable.Range(0, 90).Select(i => today.AddDays(-89 + i).ToString("MMM d", CultureInfo.InvariantCulture)).ToArray();
                if (lim.DayBytes > 0) { limit = lim.DayBytes; limitText = $"daily limit {Units.FormatBytes(lim.DayBytes)}"; }
                break;
            default:
                long firstHour = MinuteClock.HourStart(now) - 167 * 60;
                values = _engine.HourSeries(f, firstHour, 168);
                labels = Enumerable.Range(0, 168).Select(i => LocalTime(firstHour + i * 60).ToString("ddd HH:mm", CultureInfo.InvariantCulture)).ToArray();
                if (lim.HourBytes > 0) { limit = lim.HourBytes; limitText = $"hourly limit {Units.FormatBytes(lim.HourBytes)}"; }
                break;
        }
        _appChart.SetData(values, labels, limit, limitText);

        var info = _engine.AppInfo(app);
        var s = _engine.Settings;
        var lines = new List<string>
        {
            $"{app}{(info?.Product is { } p ? "  (" + p + ")" : "")}",
            $"Last hour: {Units.FormatBytes(Total(app, now - 59, now + 1))}    Last 24 hours: {Units.FormatBytes(Total(app, now - 1439, now + 1))}    Last 7 days: {Units.FormatBytes(Total(app, now - 7 * 1440 + 1, now + 1))}",
            "",
            "Programs seen: " + (info is null || info.Paths.Count == 0 ? "(no full path known)" : string.Join("\r\n    ", info.Paths.Prepend(""))),
        };
        if (_engine.TopFolderFor(app) is { } folder) lines.Add("Busiest folder (last 24 hours): " + folder);
        lines.Add("");
        lines.Add(s.IsIgnored(app) ? "Alerts: off for this app (it is on the ignore list)."
            : $"Alert limits: {Describe(lim.HourBytes)} per hour, {Describe(lim.DayBytes)} per day, " +
              (lim.SustainedBytesPerSecond > 0 ? $"{Units.FormatRate(lim.SustainedBytesPerSecond)} for {lim.SustainedMinutes} minutes" : "sustained rate off") +
              (s.OverrideFor(app) is null ? " (the general limits)." : " (this app's own limits)."));
        _appDetails.Text = string.Join("\r\n", lines);
    }

    private long Total(string app, long from, long to) => _engine.AppTotals(from, to).TryGetValue(app, out var t) ? t.Bytes : 0;
    private static string Describe(long bytes) => bytes > 0 ? Units.FormatBytes(bytes) : "off";

    private void RefreshDrives()
    {
        long now = _engine.NowMinute;
        long todayStart = MinuteClock.LocalDayStart(MinuteClock.LocalDay(now, _engine.Zone), _engine.Zone);
        var lastMinute = _engine.DriveTotals(now - 1, now);
        var today = _engine.DriveTotals(todayStart, now + 1);
        var week = _engine.DriveTotals(now - 7 * 1440 + 1, now + 1);
        var health = _engine.Health.ToDictionary(h => h.Health.Disk, h => h.Health);
        int? selected = _drives.SelectedItems.Count > 0 ? (int)_drives.SelectedItems[0].Tag! : null;
        _drives.BeginUpdate();
        _drives.Items.Clear();
        foreach (var d in _engine.Disks)
        {
            health.TryGetValue(d.Number, out var h);
            var item = new ListViewItem(new[]
            {
                d.Label, d.Model, $"{d.BusType} {(d.IsSsd == true ? "SSD" : d.IsSsd == false ? "HDD" : "")}".Trim(),
                Units.FormatRate(lastMinute.GetValueOrDefault(d.Number) / 60.0), Units.FormatBytes(today.GetValueOrDefault(d.Number)),
                Units.FormatBytes(week.GetValueOrDefault(d.Number)),
                h is null ? "not available" : Units.FormatBytes(h.DataUnitsWrittenBytes),
                h is null ? "" : h.PercentUsed + "%", h is null ? "" : h.PowerOnHours.ToString("N0", CultureInfo.InvariantCulture),
            }) { Tag = d.Number };
            _drives.Items.Add(item);
            if (d.Number == selected) item.Selected = true;
        }
        if (_drives.SelectedItems.Count == 0 && _drives.Items.Count > 0) _drives.Items[0].Selected = true;
        _drives.EndUpdate();
        RefreshDriveChart();
    }

    private void RefreshDriveChart()
    {
        if (_drives.SelectedItems.Count == 0) return;
        int disk = (int)_drives.SelectedItems[0].Tag!;
        long now = _engine.NowMinute;
        var today = MinuteClock.LocalDay(now, _engine.Zone);
        var values = _engine.DaySeries(UsageStore.SeriesFilter.ForDrive(disk), today.AddDays(-29), 30);
        var labels = Enumerable.Range(0, 30).Select(i => today.AddDays(-29 + i).ToString("MMM d", CultureInfo.InvariantCulture)).ToArray();
        long limit = Units.GigabytesToBytes(_engine.Settings.DriveDayLimitGB);
        _driveChart.SetData(values, labels, limit, limit > 0 ? $"daily drive limit {Units.FormatBytes(limit)}" : null);

        var history = _engine.HealthHistory().Where(e => e.Health.Disk == disk).ToList();
        var lines = new List<string> { "Lifetime writes reported by the SSD (TBW over time):", "" };
        if (history.Count == 0)
            lines.Add(_engine.Status.Problems.FirstOrDefault(p => p.StartsWith("SSD lifetime", StringComparison.Ordinal)) ?? "No readings yet.");
        // One line per day: the last reading of each day.
        foreach (var e in history.GroupBy(e => TimeZoneInfo.ConvertTimeFromUtc(e.Health.ReadUtc, _engine.Zone).Date).Select(g => g.Last()).Reverse().Take(120))
            lines.Add($"{TimeZoneInfo.ConvertTimeFromUtc(e.Health.ReadUtc, _engine.Zone):yyyy-MM-dd}   {Units.FormatBytes(e.Health.DataUnitsWrittenBytes)} written   {e.Health.PercentUsed}% used");
        _driveHistory.Text = string.Join("\r\n", lines);
    }

    private void RefreshAlerts()
    {
        var alerts = _engine.Alerts;
        string? selected = _alerts.SelectedItems.Count > 0 ? ((WriteAlert)_alerts.SelectedItems[0].Tag!).Id : null;
        _alerts.BeginUpdate();
        _alerts.Items.Clear();
        foreach (var a in alerts.Take(1000))
        {
            var item = new ListViewItem(new[]
            {
                TimeZoneInfo.ConvertTimeFromUtc(a.TimeUtc, _engine.Zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                AlertNotes.RuleName(a.Kind), a.Subject, Units.FormatBytes(a.Bytes),
            }) { Tag = a };
            _alerts.Items.Add(item);
            if (a.Id == selected) item.Selected = true;
        }
        _alerts.EndUpdate();
        if (alerts.Count == 0) _alertWhy.Text = "No alerts yet. When an app or drive passes a limit, the alert and the reason appear here.";
    }

    private void ShowSelectedAlert()
    {
        if (_alerts.SelectedItems.Count == 0 || _alerts.SelectedItems[0].Tag is not WriteAlert a) { _alertOpenApp.Enabled = false; return; }
        _alertWhy.Text = $"{a.Title}\r\n\r\n{a.Why}";
        _alertOpenApp.Enabled = a.Kind != AlertKind.DriveDay;
    }

    // ---- Called by the tray -----------------------------------------------------------------------------------

    public void OnNewAlert() { if (Visible && _tabs.SelectedIndex == 3) RefreshAlerts(); }

    public void ShowAlert(WriteAlert alert)
    {
        _tabs.SelectedIndex = 3;
        RefreshAlerts();
        foreach (ListViewItem item in _alerts.Items)
            if (item.Tag is WriteAlert a && a.Id == alert.Id) { item.Selected = true; item.EnsureVisible(); }
        AlertsSeen?.Invoke();
    }

    private void OpenAppHistory(string app)
    {
        _appPick.Text = app;
        _tabs.SelectedIndex = 1;
        RefreshAppHistory();
    }

    public void CloseForReal() { _reallyClose = true; Close(); }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        AppTheme.StyleTitleBar(this);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing the window keeps Write Watch running in the tray; Quit is on the tray menu.
        if (!_reallyClose && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
        _refresh.Stop();
        base.OnFormClosing(e);
    }

    // ---- Layout helpers ---------------------------------------------------------------------------------------

    private DateTime LocalTime(long minute) => TimeZoneInfo.ConvertTimeFromUtc(MinuteClock.ToUtc(minute), _engine.Zone);

    private static TabPage Page(string title, Control content)
    {
        var p = new TabPage(title) { Padding = new Padding(10) };
        content.Dock = DockStyle.Fill;
        p.Controls.Add(content);
        return p;
    }

    private static ListView NewList(params (string Name, int Width)[] columns)
    {
        var lv = new ListView { View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, Dock = DockStyle.Fill };
        foreach (var (n, w) in columns) lv.Columns.Add(n, w);
        return lv;
    }

    private static TextBox ReadOnlyText() => new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
        BackColor = SystemColors.Window, Font = new Font("Segoe UI", 9.5f),
    };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 6) };
        row.Controls.AddRange(controls);
        return row;
    }

    private sealed class FillMarker : Panel { }
    private sealed class FixedMarker : Panel { }

    private static Control Fill(Control c) { var p = new FillMarker { Dock = DockStyle.Fill, Margin = Padding.Empty }; c.Dock = DockStyle.Fill; p.Controls.Add(c); return p; }
    private static Control Fixed(Control c, int height) { var p = new FixedMarker { Dock = DockStyle.Fill, Margin = Padding.Empty, Tag = height }; c.Dock = DockStyle.Fill; p.Controls.Add(c); return p; }

    /// <summary>Stacks controls top to bottom; ones wrapped in Fill share the spare height, Fixed ones get their height.</summary>
    private static TableLayoutPanel Stack(params Control[] controls)
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = controls.Length };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        int fills = controls.Count(c => c is FillMarker);
        foreach (var c in controls)
        {
            t.RowStyles.Add(c switch
            {
                FillMarker => new RowStyle(SizeType.Percent, 100f / Math.Max(fills, 1)),
                FixedMarker f => new RowStyle(SizeType.Absolute, (int)f.Tag!),
                _ => new RowStyle(SizeType.AutoSize),
            });
            if (c is not FillMarker and not FixedMarker) c.Dock = DockStyle.Fill;
            t.Controls.Add(c);
        }
        return t;
    }
}
