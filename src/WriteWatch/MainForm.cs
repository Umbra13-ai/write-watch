using System.Diagnostics;
using System.Globalization;
using System.Text;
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
    private readonly ListView _top = NewList(
        ("App", 130, HorizontalAlignment.Left),
        ("Written", 82, HorizontalAlignment.Right),
        ("Share", 66, HorizontalAlignment.Right),
        ("Last min", 98, HorizontalAlignment.Right),
        ("vs 7d avg", 92, HorizontalAlignment.Right),
        ("Avg write", 88, HorizontalAlignment.Right),
        ("Drive", 128, HorizontalAlignment.Left),
        ("Program", 410, HorizontalAlignment.Left));
    private readonly ListView _topFolders = NewList(
        ("Folder (last 24 hours)", 580, HorizontalAlignment.Left),
        ("Written", 95, HorizontalAlignment.Right),
        ("Share", 72, HorizontalAlignment.Right),
        ("Top app", 220, HorizontalAlignment.Left));
    private readonly TextBox _topDetail = ReadOnlyText();
    private readonly RadioButton _top5m = new() { Text = "Last 5 min", AutoSize = true };
    private readonly RadioButton _topHour = new() { Text = "Last hour", AutoSize = true, Checked = true };
    private readonly RadioButton _topToday = new() { Text = "Today", AutoSize = true };
    private readonly RadioButton _top24h = new() { Text = "Last 24 hours", AutoSize = true };
    private readonly RadioButton _topWeek = new() { Text = "Last 7 days", AutoSize = true };
    private readonly RadioButton _topMonth = new() { Text = "Last 30 days", AutoSize = true };
    private readonly ComboBox _topView = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Width = 175 };
    private readonly ComboBox _topDrive = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Width = 165 };
    private readonly TextBox _topFilter = new() { Width = 180, PlaceholderText = "Filter apps or folders..." };
    private readonly Button _topCopy = new() { Text = "Copy summary", AutoSize = true };
    private readonly Label _topSummary = new() { AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private readonly Label _modeBanner = new() { AutoSize = true, MaximumSize = new Size(1040, 0), Padding = new Padding(8), Margin = new Padding(0, 0, 0, 6) };
    private int _topSortCol = 1;
    private bool _topSortDesc = true;
    private readonly ContextMenuStrip _topMenu = new();

    // App history
    private readonly ComboBox _appPick = new() { DropDownStyle = ComboBoxStyle.DropDown, FlatStyle = FlatStyle.Flat, Width = 260, AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
    private readonly ComboBox _appRange = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Width = 210 };
    private readonly BarChart _appChart = new() { Dock = DockStyle.Fill, MinimumSize = new Size(300, 200) };
    private readonly TextBox _appDetails = ReadOnlyText();

    // Drives
    private readonly ListView _drives = NewList(
        ("Drive", 118, HorizontalAlignment.Left),
        ("Model", 155, HorizontalAlignment.Left),
        ("Type", 82, HorizontalAlignment.Left),
        ("Last min", 82, HorizontalAlignment.Right),
        ("Today", 72, HorizontalAlignment.Right),
        ("7d avg/day", 94, HorizontalAlignment.Right),
        ("Lifetime written", 118, HorizontalAlignment.Right),
        ("Lifetime read", 104, HorizontalAlignment.Right),
        ("Life used", 74, HorizontalAlignment.Right),
        ("Spare", 62, HorizontalAlignment.Right),
        ("Temp", 58, HorizontalAlignment.Right),
        ("Power-on hrs", 98, HorizontalAlignment.Right));
    private readonly BarChart _driveChart = new() { Dock = DockStyle.Fill, MinimumSize = new Size(300, 160) };
    private readonly TextBox _driveHistory = ReadOnlyText();
    private SplitContainer? _topSplit;
    private SplitContainer? _driveSplit;

    // Alerts
    private readonly ListView _alerts = NewList(
        ("Time", 130, HorizontalAlignment.Left),
        ("Rule", 170, HorizontalAlignment.Left),
        ("App or drive", 200, HorizontalAlignment.Left),
        ("Amount", 90, HorizontalAlignment.Right));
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
        ClientSize = new Size(1180, 740);
        MinimumSize = new Size(920, 620);
        StartPosition = FormStartPosition.CenterScreen;

        _settingsPage = new SettingsPage(engine) { Dock = DockStyle.Fill };
        _settingsPage.Saved += () => SettingsSaved?.Invoke();
        _tabs.Padding = new Point(10, 4);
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
        Shown += (_, _) =>
        {
            ApplyInitialLayout();
            RefreshCurrent();
        };
    }

    private bool _layoutApplied;
    private bool _driveSplitSized;
    private void ApplyInitialLayout()
    {
        if (_layoutApplied) return;
        _layoutApplied = true;
        if (_topSplit is not null && _topSplit.Height > 120)
            _topSplit.SplitterDistance = Math.Clamp((int)(_topSplit.Height * 0.66), _topSplit.Panel1MinSize, Math.Max(_topSplit.Panel1MinSize, _topSplit.Height - _topSplit.Panel2MinSize - _topSplit.SplitterWidth));
    }

    private void EnsureDriveSplitSized()
    {
        if (_driveSplitSized || _driveSplit is null || _driveSplit.Width <= 400) return;
        _driveSplitSized = true;
        _driveSplit.SplitterDistance = Math.Clamp((int)(_driveSplit.Width * 0.58), _driveSplit.Panel1MinSize, Math.Max(_driveSplit.Panel1MinSize, _driveSplit.Width - _driveSplit.Panel2MinSize - _driveSplit.SplitterWidth));
    }

    // ---- Building the pages ---------------------------------------------------------------------------------

    private Control BuildTop()
    {
        var rangeRow = WrapRow(new Label { Text = "Show:", AutoSize = true, Padding = new Padding(0, 4, 6, 0) },
            _top5m, _topHour, _topToday, _top24h, _topWeek, _topMonth);
        foreach (var rb in new[] { _top5m, _topHour, _topToday, _top24h, _topWeek, _topMonth })
            rb.CheckedChanged += (_, _) => { if (rb.Checked) RefreshTop(); };

        _topView.Items.AddRange(new object[] { "By app", "Top folders (24h)" });
        _topView.SelectedIndex = 0;
        _topView.SelectedIndexChanged += (_, _) => { ToggleTopView(); RefreshTop(); };

        _topDrive.Items.Add("All drives");
        _topDrive.SelectedIndex = 0;
        _topDrive.SelectedIndexChanged += (_, _) => RefreshTop();

        _topFilter.TextChanged += (_, _) => RefreshTop();
        _topCopy.Click += (_, _) => CopyTopSummary();

        var filterRow = WrapRow(
            new Label { Text = "View:", AutoSize = true, Padding = new Padding(0, 4, 4, 0) }, _topView,
            new Label { Text = "Drive:", AutoSize = true, Padding = new Padding(10, 4, 4, 0) }, _topDrive,
            new Label { Text = "Filter:", AutoSize = true, Padding = new Padding(10, 4, 4, 0) }, _topFilter,
            _topCopy);

        _top.DoubleClick += (_, _) => { if (SelectedTopApp() is { } app) OpenAppHistory(app); };
        _top.SelectedIndexChanged += (_, _) => RefreshTopDetail();
        _top.ColumnClick += (_, e) =>
        {
            if (_topSortCol == e.Column) _topSortDesc = !_topSortDesc;
            else { _topSortCol = e.Column; _topSortDesc = e.Column is >= 1 and <= 5; }
            RefreshTop();
        };
        BuildTopContextMenu();
        _top.ContextMenuStrip = _topMenu;

        _topFolders.Visible = false;
        _topFolders.DoubleClick += (_, _) =>
        {
            if (_topFolders.SelectedItems.Count > 0 && _topFolders.SelectedItems[0].Tag is string folder && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = false });
        };

        var listHost = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        listHost.Controls.Add(_top);
        listHost.Controls.Add(_topFolders);

        _topSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        _topSplit.Panel1.Controls.Add(listHost);
        _topSplit.Panel2.Controls.Add(_topDetail);

        var hint = new Label { Text = "Click an app for folders, extensions and parent programs. Double-click for history; click column headers to sort.", AutoSize = true, ForeColor = SystemColors.GrayText, Padding = new Padding(0, 4, 0, 0) };
        return Stack(_modeBanner, rangeRow, filterRow, Fill(_topSplit), _topSummary, hint);
    }

    private void BuildTopContextMenu()
    {
        var openHistory = new ToolStripMenuItem("Show app history");
        openHistory.Click += (_, _) => { if (SelectedTopApp() is { } app) OpenAppHistory(app); };
        var openFolder = new ToolStripMenuItem("Open top folder");
        openFolder.Click += (_, _) =>
        {
            if (SelectedTopApp() is { } app && _engine.TopFolderFor(app) is { } folder && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = false });
        };
        var copyPath = new ToolStripMenuItem("Copy program path");
        copyPath.Click += (_, _) =>
        {
            if (SelectedTopApp() is { } app && _engine.AppInfo(app)?.Paths.FirstOrDefault() is { Length: > 0 } path)
                Clipboard.SetText(path);
        };
        var toggleIgnore = new ToolStripMenuItem("Ignore app");
        toggleIgnore.Click += (_, _) =>
        {
            if (SelectedTopApp() is not { } app) return;
            var s = _engine.Settings;
            if (s.IsIgnored(app)) s.IgnoredApps.RemoveAll(a => string.Equals(a, app, StringComparison.OrdinalIgnoreCase));
            else s.IgnoredApps.Add(app);
            _engine.ApplySettings(s);
            RefreshTop();
        };
        _topMenu.Opening += (_, e) =>
        {
            if (SelectedTopApp() is not { } app) { e.Cancel = true; return; }
            openFolder.Enabled = _engine.TopFolderFor(app) is { } f && Directory.Exists(f);
            copyPath.Enabled = _engine.AppInfo(app)?.Paths.Count > 0;
            toggleIgnore.Text = _engine.Settings.IsIgnored(app) ? "Stop ignoring app" : "Ignore app";
        };
        _topMenu.Items.AddRange(new ToolStripItem[] { openHistory, openFolder, copyPath, new ToolStripSeparator(), toggleIgnore });
    }

    private void ToggleTopView()
    {
        bool foldersView = _topView.SelectedIndex == 1;
        _top.Visible = !foldersView;
        _topFolders.Visible = foldersView;
        _topDrive.Enabled = !foldersView;
        foreach (var rb in new[] { _top5m, _topHour, _topToday, _top24h, _topWeek, _topMonth }) rb.Enabled = !foldersView;
    }

    private string? SelectedTopApp() => _top.SelectedItems.Count > 0 ? _top.SelectedItems[0].Tag as string : null;

    private void CopyTopSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine(_topSummary.Text);
        sb.AppendLine();
        if (_topView.SelectedIndex == 1)
        {
            sb.AppendLine("Folder\tWritten (24h)\tShare\tTop app");
            foreach (ListViewItem item in _topFolders.Items.Cast<ListViewItem>().Take(30))
                sb.AppendLine(string.Join('\t', item.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(s => s.Text)));
        }
        else
        {
            sb.AppendLine("App\tWritten\tShare\tLast min\tvs 7d avg\tAvg write\tDrive\tProgram");
            foreach (ListViewItem item in _top.Items.Cast<ListViewItem>().Take(30))
                sb.AppendLine(string.Join('\t', item.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(s => s.Text)));
        }
        try { Clipboard.SetText(sb.ToString()); } catch (System.Runtime.InteropServices.ExternalException) { }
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
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 290 };
        split.Panel1.Controls.Add(_appChart);
        split.Panel2.Controls.Add(_appDetails);
        return Stack(top, Fill(split));
    }

    private Control BuildDrives()
    {
        _drives.SelectedIndexChanged += (_, _) => RefreshDriveChart();
        var caption = new Label { Text = "Daily writes to the selected drive, last 30 days (the drive's own counter, all programs):", AutoSize = true, Padding = new Padding(0, 8, 0, 4) };
        _driveSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
        _driveSplit.Panel1.Controls.Add(_driveChart);
        _driveSplit.Panel2.Controls.Add(_driveHistory);
        return Stack(Fixed(_drives, LogicalToDeviceUnits(145)), caption, Fill(_driveSplit));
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
            case 2: EnsureDriveSplitSized(); RefreshDrives(); break;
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

    private void SyncDriveFilter()
    {
        var desired = new List<object> { "All drives" };
        foreach (var d in _engine.Disks) desired.Add(d.Label);
        var current = _topDrive.Items.Cast<object>().ToList();
        if (desired.SequenceEqual(current)) return;
        string sel = _topDrive.Text;
        _topDrive.BeginUpdate();
        _topDrive.Items.Clear();
        _topDrive.Items.AddRange(desired.ToArray());
        int idx = desired.IndexOf(sel);
        _topDrive.SelectedIndex = idx >= 0 ? idx : 0;
        _topDrive.EndUpdate();
    }

    private sealed record TopRowData(
        string App, long Bytes, double SharePct, double LastMinBps, double? VsAvgPct, long AvgWriteBytes,
        string DriveText, string ProgramText, bool Ignored);

    private void RefreshTop()
    {
        SyncDriveFilter();
        string filterText = _topFilter.Text.Trim();
        if (_topView.SelectedIndex == 1)
        {
            RefreshTopFolders(filterText);
            return;
        }

        long now = _engine.NowMinute;
        long todayStart = MinuteClock.LocalDayStart(MinuteClock.LocalDay(now, _engine.Zone), _engine.Zone);
        long from = _top5m.Checked ? now - 4
            : _topHour.Checked ? now - 59
            : _topToday.Checked ? todayStart
            : _top24h.Checked ? now - 1439
            : _topWeek.Checked ? now - 7 * 1440 + 1
            : now - 30 * 1440 + 1;
        double windowMinutes = Math.Max(1, now - from + 1);
        bool showBaseline = _topToday.Checked || _top24h.Checked;

        int? diskFilter = null;
        if (_topDrive.SelectedIndex > 0 && _topDrive.SelectedIndex - 1 < _engine.Disks.Count)
            diskFilter = _engine.Disks[_topDrive.SelectedIndex - 1].Number;

        var totals = _engine.AppTotals(from, now + 1);
        var lastMin = _engine.AppTotals(now - 1, now + 1);
        var ops = _engine.AppWriteOpsTotals(from, now + 1);
        var avg7d = showBaseline ? _engine.AppSevenDayDailyAverage(now) : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        long all = 0;
        var rows = new List<TopRowData>();
        foreach (var (app, t) in totals)
        {
            long bytes = diskFilter is int df ? t.PerDisk.GetValueOrDefault(df) : t.Bytes;
            if (bytes <= 0) continue;
            all += bytes;
        }
        foreach (var (app, t) in totals)
        {
            long bytes = diskFilter is int df ? t.PerDisk.GetValueOrDefault(df) : t.Bytes;
            if (bytes <= 0) continue;
            var info = _engine.AppInfo(app);
            string program = info is null ? "" : (info.Product is null ? "" : info.Product + " — ") + string.Join("; ", info.Paths.Take(2));
            if (filterText.Length > 0 && !app.Contains(filterText, StringComparison.OrdinalIgnoreCase) && !program.Contains(filterText, StringComparison.OrdinalIgnoreCase))
                continue;

            double share = all > 0 ? bytes * 100.0 / all : 0;
            double bps = lastMin.TryGetValue(app, out var lm) ? (diskFilter is int df2 ? lm.PerDisk.GetValueOrDefault(df2) : lm.Bytes) / 120.0 : 0;
            double? vsAvg = null;
            if (showBaseline && avg7d.TryGetValue(app, out double baseDay) && baseDay >= Units.MB)
            {
                double expected = _topToday.Checked ? baseDay * Math.Max(windowMinutes / 1440.0, 1.0 / 24.0) : baseDay;
                if (expected > 0) vsAvg = (bytes - expected) * 100.0 / expected;
            }
            long opCount = ops.GetValueOrDefault(app);
            long avgWrite = opCount > 0 ? bytes / opCount : 0;

            string driveText = FormatDriveColumn(app, t, diskFilter);
            rows.Add(new TopRowData(app, bytes, share, bps, vsAvg, avgWrite, driveText, program, _engine.Settings.IsIgnored(app)));
        }

        IEnumerable<TopRowData> ordered = _topSortCol switch
        {
            0 => _topSortDesc ? rows.OrderByDescending(r => r.App, StringComparer.OrdinalIgnoreCase) : rows.OrderBy(r => r.App, StringComparer.OrdinalIgnoreCase),
            2 => _topSortDesc ? rows.OrderByDescending(r => r.SharePct) : rows.OrderBy(r => r.SharePct),
            3 => _topSortDesc ? rows.OrderByDescending(r => r.LastMinBps) : rows.OrderBy(r => r.LastMinBps),
            4 => _topSortDesc ? rows.OrderByDescending(r => r.VsAvgPct ?? double.MinValue) : rows.OrderBy(r => r.VsAvgPct ?? double.MaxValue),
            5 => _topSortDesc ? rows.OrderByDescending(r => r.AvgWriteBytes) : rows.OrderBy(r => r.AvgWriteBytes),
            6 => _topSortDesc ? rows.OrderByDescending(r => r.DriveText, StringComparer.OrdinalIgnoreCase) : rows.OrderBy(r => r.DriveText, StringComparer.OrdinalIgnoreCase),
            7 => _topSortDesc ? rows.OrderByDescending(r => r.ProgramText, StringComparer.OrdinalIgnoreCase) : rows.OrderBy(r => r.ProgramText, StringComparer.OrdinalIgnoreCase),
            _ => _topSortDesc ? rows.OrderByDescending(r => r.Bytes) : rows.OrderBy(r => r.Bytes),
        };

        string? selected = SelectedTopApp();
        _top.BeginUpdate();
        _top.Items.Clear();
        foreach (var r in ordered.Take(250))
        {
            string vsText = r.VsAvgPct is double d ? (d >= 0 ? "+" : "") + d.ToString("0", CultureInfo.InvariantCulture) + "%" : "—";
            var item = new ListViewItem(new[]
            {
                r.App,
                Units.FormatBytes(r.Bytes),
                all > 0 ? r.SharePct.ToString("0.0", CultureInfo.InvariantCulture) + "%" : "",
                r.LastMinBps >= 100 ? Units.FormatRate(r.LastMinBps) : "—",
                vsText,
                r.AvgWriteBytes > 0 ? Units.FormatBytes(r.AvgWriteBytes) : "—",
                r.DriveText,
                r.ProgramText,
            }) { Tag = r.App };
            if (r.Ignored) item.ForeColor = SystemColors.GrayText;
            _top.Items.Add(item);
            if (string.Equals(r.App, selected, StringComparison.OrdinalIgnoreCase)) item.Selected = true;
        }
        _top.EndUpdate();

        var drives = _engine.DriveTotals(from, now + 1);
        double windowHours = Math.Max(windowMinutes / 60.0, 1.0 / 60.0);
        string pace = windowHours >= 0.08 && all > 0 ? $" (pace ~{Units.FormatBytes((long)(all / windowHours))}/hr)" : "";
        string avgNote = "";
        if (showBaseline)
        {
            double totalAvg7d = avg7d.Values.Sum();
            if (totalAvg7d > 0) avgNote = $"   7d avg: {Units.FormatBytes((long)totalAvg7d)}/day.";
        }
        _topSummary.Text = $"All apps: {Units.FormatBytes(all)}{pace}.{avgNote}   Drives received: " +
            (drives.Count == 0 ? "not measured yet" : string.Join(", ", drives.OrderBy(kv => kv.Key).Select(kv => $"{_engine.DiskLabel(kv.Key)} {Units.FormatBytes(kv.Value)}"))) + ".";
        RefreshTopDetail();
    }

    private string FormatDriveColumn(string app, AlertRules.AppTotal t, int? diskFilter)
    {
        var vols = _engine.VolumesFor(app);
        if (diskFilter is null && vols.Count > 0)
        {
            string volStr = string.Join(", ", vols.Take(3).Select(v => v.Volume));
            var primaryDisk = t.PerDisk.OrderByDescending(kv => kv.Value).FirstOrDefault();
            return primaryDisk.Key >= 0 ? $"{volStr} (Disk {primaryDisk.Key})" : volStr;
        }
        var disks = diskFilter is int df
            ? t.PerDisk.Where(kv => kv.Key == df)
            : t.PerDisk.OrderByDescending(kv => kv.Value);
        return string.Join(", ", disks.Select(kv => kv.Key < 0 ? "not known" : _engine.DiskLabel(kv.Key)));
    }

    private void RefreshTopFolders(string filterText)
    {
        var folders = _engine.TopFoldersAll(200);
        long all = folders.Sum(f => f.Bytes);
        string? selected = _topFolders.SelectedItems.Count > 0 ? _topFolders.SelectedItems[0].Tag as string : null;
        _topFolders.BeginUpdate();
        _topFolders.Items.Clear();
        foreach (var (folder, bytes, topApp) in folders)
        {
            if (filterText.Length > 0 && !folder.Contains(filterText, StringComparison.OrdinalIgnoreCase) && !topApp.Contains(filterText, StringComparison.OrdinalIgnoreCase))
                continue;
            var item = new ListViewItem(new[]
            {
                folder,
                Units.FormatBytes(bytes),
                all > 0 ? (bytes * 100.0 / all).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "",
                topApp,
            }) { Tag = folder };
            _topFolders.Items.Add(item);
            if (string.Equals(folder, selected, StringComparison.OrdinalIgnoreCase)) item.Selected = true;
        }
        _topFolders.EndUpdate();
        _topSummary.Text = folders.Count == 0
            ? "Top folders (last 24 hours): no folder paths captured yet (available in Exact sensor mode)."
            : $"Top folders (last 24 hours): {folders.Count} folders totaling {Units.FormatBytes(all)}. Double-click a folder to open it.";
        _topDetail.Text = "Top folders view shows cumulative bytes written to each folder across all apps over the last 24 hours (exact sensor mode).";
    }

    private void RefreshTopDetail()
    {
        if (_topView.SelectedIndex == 1) return;
        string? app = SelectedTopApp();
        if (app is null)
        {
            _topDetail.Text = "Select an app above to inspect its program path, top folders, file extensions, drive volumes, and parent processes.";
            return;
        }
        long now = _engine.NowMinute;
        var info = _engine.AppInfo(app);
        long last24 = Total(app, now - 1439, now + 1);
        long ops24 = _engine.AppWriteOpsTotals(now - 1439, now + 1).GetValueOrDefault(app);
        var avg7d = _engine.AppSevenDayDailyAverage(now);
        var lines = new List<string>
        {
            $"{app}{(info?.Product is { } p ? $"  ({p})" : "")}" +
            (info?.Paths.Count > 0 ? $"   —   {string.Join("; ", info.Paths.Take(2))}" : ""),
        };

        var stats = new List<string> { $"Last 24h: {Units.FormatBytes(last24)}" };
        if (ops24 > 0) stats.Add($"{ops24:N0} writes (avg {Units.FormatBytes(last24 / ops24)}/write)");
        if (avg7d.TryGetValue(app, out double baseDay) && baseDay > 0) stats.Add($"7d avg: {Units.FormatBytes((long)baseDay)}/day");
        lines.Add(string.Join("   |   ", stats));

        var vols = _engine.VolumesFor(app);
        if (vols.Count > 0)
            lines.Add("Volumes (24h): " + string.Join(", ", vols.Select(v => $"{v.Volume} {Units.FormatBytes(v.Bytes)}")));

        var parents = _engine.ParentsFor(app, 5);
        if (parents.Count > 0)
            lines.Add("Spawned by (24h): " + string.Join(", ", parents.Select(x => $"{x.Parent} ({Units.FormatBytes(x.Bytes)})")));

        var exts = _engine.TopExtensionsFor(app, 6);
        if (exts.Count > 0)
            lines.Add("Top extensions (24h): " + string.Join(", ", exts.Select(x => $"{x.Extension} ({Units.FormatBytes(x.Bytes)})")));

        var folders = _engine.TopFoldersFor(app, 5);
        if (folders.Count > 0)
        {
            long fTotal = Math.Max(last24, folders.Sum(f => f.Bytes));
            lines.Add("Top folders (24h):");
            foreach (var (folder, bytes) in folders)
            {
                string pct = fTotal > 0 ? $" ({bytes * 100.0 / fTotal:0.0}%)" : "";
                lines.Add($"    {Units.FormatBytes(bytes),9}{pct,-8}  {folder}");
            }
        }
        _topDetail.Text = string.Join("\r\n", lines);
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
        long last24 = Total(app, now - 1439, now + 1);
        long ops24 = _engine.AppWriteOpsTotals(now - 1439, now + 1).GetValueOrDefault(app);
        var avg7d = _engine.AppSevenDayDailyAverage(now);
        var lines = new List<string>
        {
            $"{app}{(info?.Product is { } p ? "  (" + p + ")" : "")}",
            $"Last hour: {Units.FormatBytes(Total(app, now - 59, now + 1))}    Last 24 hours: {Units.FormatBytes(last24)}    Last 7 days: {Units.FormatBytes(Total(app, now - 7 * 1440 + 1, now + 1))}" +
                (avg7d.TryGetValue(app, out double bd) && bd > 0 ? $"    7d avg/day: {Units.FormatBytes((long)bd)}" : ""),
        };
        if (ops24 > 0)
            lines.Add($"Write pattern (last 24h): {ops24:N0} write ops, average {Units.FormatBytes(last24 / ops24)} per write");
        lines.Add("");
        lines.Add("Programs seen: " + (info is null || info.Paths.Count == 0 ? "(no full path known)" : string.Join("\r\n    ", info.Paths.Prepend(""))));

        var vols = _engine.VolumesFor(app);
        if (vols.Count > 0)
            lines.Add("Volumes (last 24h): " + string.Join(", ", vols.Select(v => $"{v.Volume} {Units.FormatBytes(v.Bytes)}")));
        var parents = _engine.ParentsFor(app, 5);
        if (parents.Count > 0)
            lines.Add("Spawned by (last 24h): " + string.Join(", ", parents.Select(x => $"{x.Parent} ({Units.FormatBytes(x.Bytes)})")));
        var exts = _engine.TopExtensionsFor(app, 6);
        if (exts.Count > 0)
            lines.Add("Top extensions (last 24h): " + string.Join(", ", exts.Select(x => $"{x.Extension} ({Units.FormatBytes(x.Bytes)})")));

        var folders = _engine.TopFoldersFor(app, 8);
        if (folders.Count > 0)
        {
            long fTotal = Math.Max(last24, folders.Sum(x => x.Bytes));
            lines.Add("Top folders (last 24 hours):");
            foreach (var (folder, bytes) in folders)
            {
                string pct = fTotal > 0 ? $" ({bytes * 100.0 / fTotal:0.0}%)" : "";
                lines.Add($"    {Units.FormatBytes(bytes),9}{pct,-8}  {folder}");
            }
        }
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
        var todayDate = MinuteClock.LocalDay(now, _engine.Zone);
        long todayStart = MinuteClock.LocalDayStart(todayDate, _engine.Zone);
        var lastMinute = _engine.DriveTotals(now - 1, now);
        var today = _engine.DriveTotals(todayStart, now + 1);
        var health = _engine.Health.ToDictionary(h => h.Health.Disk, h => h.Health);
        int? selected = _drives.SelectedItems.Count > 0 ? (int)_drives.SelectedItems[0].Tag! : null;
        _drives.BeginUpdate();
        _drives.Items.Clear();
        foreach (var d in _engine.Disks)
        {
            health.TryGetValue(d.Number, out var h);
            var daySeries7 = _engine.DaySeries(UsageStore.SeriesFilter.ForDrive(d.Number), todayDate.AddDays(-7), 7);
            int activeDays7 = daySeries7.Count(v => v > 0);
            double avg7 = activeDays7 > 0 ? (double)daySeries7.Sum() / activeDays7 : today.GetValueOrDefault(d.Number);
            var item = new ListViewItem(new[]
            {
                d.Label, d.Model, $"{d.BusType} {(d.IsSsd == true ? "SSD" : d.IsSsd == false ? "HDD" : "")}".Trim(),
                Units.FormatRate(lastMinute.GetValueOrDefault(d.Number) / 60.0),
                Units.FormatBytes(today.GetValueOrDefault(d.Number)),
                avg7 > 0 ? Units.FormatBytes((long)avg7) : "—",
                h is null ? "not available" : Units.FormatBytes(h.DataUnitsWrittenBytes),
                h is null ? "—" : Units.FormatBytes(h.DataUnitsReadBytes),
                h is null ? "" : h.PercentUsed + "%",
                h is null ? "" : h.AvailableSparePercent + "%",
                h?.TemperatureCelsius is int tc ? $"{tc}°C" : "",
                h is null ? "" : h.PowerOnHours.ToString("N0", CultureInfo.InvariantCulture),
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

        var lines = new List<string>();
        var currentHealth = _engine.Health.FirstOrDefault(h => h.Health.Disk == disk).Health;

        // Wear & pace projections from 7-day / 30-day history.
        var past7 = values.Skip(22).Take(7).ToArray();
        int days7 = past7.Count(v => v > 0);
        double avg7 = days7 > 0 ? (double)past7.Sum() / days7 : values[^1];
        int days30 = values.Count(v => v > 0);
        double avg30 = days30 > 0 ? (double)values.Sum() / days30 : 0;

        if (currentHealth is not null)
        {
            lines.Add("NVMe SMART Health Summary:");
            lines.Add($"  Temperature: {(currentHealth.TemperatureCelsius is int tc ? $"{tc} °C" : "n/a")}    " +
                      $"Available spare: {currentHealth.AvailableSparePercent}%" +
                      (currentHealth.AvailableSpareThresholdPercent > 0 ? $" (threshold {currentHealth.AvailableSpareThresholdPercent}%)" : ""));
            lines.Add($"  Critical warnings: {NvmeHealthLog.DescribeCriticalWarning(currentHealth.CriticalWarning)}");
            lines.Add($"  Lifetime written: {Units.FormatBytes(currentHealth.DataUnitsWrittenBytes)}    " +
                      $"Lifetime read: {Units.FormatBytes(currentHealth.DataUnitsReadBytes)}");
            if (currentHealth.HostWriteCommands > 0)
            {
                long avgCmd = currentHealth.DataUnitsWrittenBytes / currentHealth.HostWriteCommands;
                lines.Add($"  Host write commands: {currentHealth.HostWriteCommands:N0} (lifetime avg {Units.FormatBytes(avgCmd)}/cmd)");
            }
            lines.Add($"  Unsafe shutdowns: {currentHealth.UnsafeShutdowns:N0}    Media errors: {currentHealth.MediaErrors:N0}");
            lines.Add("");
        }

        if (avg7 > 0 || avg30 > 0)
        {
            double pace = avg7 > 0 ? avg7 : avg30;
            lines.Add("Write Pace & Endurance Projection:");
            if (avg7 > 0) lines.Add($"  7-day daily avg: {Units.FormatBytes((long)avg7)}/day    Projected 1-year: {Units.FormatBytes(NvmeHealthLog.ProjectedYearlyBytes(avg7))}");
            if (avg30 > 0) lines.Add($"  30-day daily avg: {Units.FormatBytes((long)avg30)}/day");
            if (currentHealth is not null && NvmeHealthLog.EstimatedYearsRemaining(currentHealth, pace) is double yrs)
                lines.Add($"  Estimated rated life left at current pace: {(yrs > 50 ? ">50 years" : $"{yrs:0.1} years")} ({100 - currentHealth.PercentUsed}% remaining)");
            lines.Add("");
        }

        var history = _engine.HealthHistory().Where(e => e.Health.Disk == disk).ToList();
        lines.Add("Lifetime writes reported by the SSD (TBW over time):");
        if (history.Count == 0)
            lines.Add(_engine.Status.Problems.FirstOrDefault(p => p.StartsWith("SSD lifetime", StringComparison.Ordinal)) ?? "No readings yet.");
        // One line per day: the last reading of each day.
        foreach (var e in history.GroupBy(e => TimeZoneInfo.ConvertTimeFromUtc(e.Health.ReadUtc, _engine.Zone).Date).Select(g => g.Last()).Reverse().Take(120))
        {
            string temp = e.Health.TemperatureCelsius is int tc ? $"   {tc}°C" : "";
            lines.Add($"{TimeZoneInfo.ConvertTimeFromUtc(e.Health.ReadUtc, _engine.Zone):yyyy-MM-dd}   {Units.FormatBytes(e.Health.DataUnitsWrittenBytes)} written   {e.Health.PercentUsed}% used{temp}");
        }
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

    private static ListView NewList(params (string Name, int Width, HorizontalAlignment Align)[] columns)
    {
        var lv = new ListView { View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, Dock = DockStyle.Fill };
        foreach (var (n, w, a) in columns) lv.Columns.Add(n, w, a);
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

    private static FlowLayoutPanel WrapRow(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 4) };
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
