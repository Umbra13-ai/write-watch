using System.Globalization;
using Microsoft.Win32;
using WriteWatch.Core;

namespace WriteWatch;

/// <summary>The Settings tab. Every limit and timing in Write Watch is set here.</summary>
internal sealed class SettingsPage : UserControl
{
    /// <summary>Plain words for each numeric setting: what it is, and its unit.</summary>
    private static readonly Dictionary<string, (string Label, string Unit, int Decimals)> Words = new()
    {
        [nameof(AppSettings.AppHourLimitGB)] = ("Alert when an app writes more than", "GB in an hour (0 = off)", 1),
        [nameof(AppSettings.AppDayLimitGB)] = ("Alert when an app writes more than", "GB in 24 hours (0 = off)", 1),
        [nameof(AppSettings.SustainedRateMBps)] = ("Alert when an app keeps writing faster than", "MB/s (0 = off)", 1),
        [nameof(AppSettings.SustainedMinutes)] = ("...for at least", "minutes in a row", 0),
        [nameof(AppSettings.DriveDayLimitGB)] = ("Alert when a drive takes more than", "GB in 24 hours, all apps (0 = off)", 1),
        [nameof(AppSettings.AlertCooldownHours)] = ("Don't alert again for the same app and rule for", "hours", 1),
        [nameof(AppSettings.SampleSeconds)] = ("Measure every", "seconds", 0),
        [nameof(AppSettings.SaveEveryMinutes)] = ("Save history to disk every", "minutes", 0),
        [nameof(AppSettings.HealthReadMinutes)] = ("Read the SSD's lifetime counters every", "minutes", 0),
        [nameof(AppSettings.KeepMinuteDetailDays)] = ("Keep per-minute detail for", "days", 0),
        [nameof(AppSettings.KeepHourlyDays)] = ("Keep hourly history for", "days", 0),
        [nameof(AppSettings.KeepDailyDays)] = ("Keep daily history and SSD readings for", "days", 0),
        [nameof(AppSettings.KeepAlertDays)] = ("Keep alert history for", "days", 0),
    };

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    /// <summary>The same value name the installer writes, so this switch and setup agree.</summary>
    private const string RunValue = Product.Name;

    private readonly WatchEngine _engine;

    /// <summary>Raised after settings are saved.</summary>
    public event Action? Saved;

    private static readonly (ThemeChoice Choice, string Text)[] ThemeNames =
    {
        (ThemeChoice.System, "System (follow Windows' app mode)"),
        (ThemeChoice.Light, "Light"),
        (ThemeChoice.Dark, "Dark"),
    };
    private readonly Dictionary<string, NumericUpDown> _numbers = new();
    private readonly TextBox _ignored = new() { Multiline = true, ScrollBars = ScrollBars.Vertical, Height = 80, Width = 420 };
    private readonly DataGridView _overrides = Grid(("App", 170), ("Per hour (GB)", 100), ("Per day (GB)", 100), ("Rate (MB/s)", 90), ("For minutes", 90));
    private readonly DataGridView _groups = Grid(("Name", 170), ("Folder", 400));
    private readonly CheckBox _notify = new() { Text = "Show Windows notifications for alerts", AutoSize = true };
    private readonly CheckBox _notes = new() { Text = "Also write each alert as a Markdown note into this folder:", AutoSize = true };
    private readonly TextBox _notesFolder = new() { Width = 420 };
    private readonly CheckBox _startup = new() { Text = $"Start {Product.Name} in the tray when I sign in", AutoSize = true };
    private readonly ComboBox _theme = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly Label _result = new() { AutoSize = true, MaximumSize = new Size(800, 0) };

    public SettingsPage(WatchEngine engine)
    {
        _engine = engine;
        AutoScroll = true;
        var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Dock = DockStyle.Top, Padding = new Padding(4) };

        void Heading(string text)
        {
            var l = new Label { Text = text, AutoSize = true, Font = new Font(Font, FontStyle.Bold), Padding = new Padding(0, 12, 0, 4) };
            t.Controls.Add(l);
            t.SetColumnSpan(l, 3);
        }
        void Full(Control c) { t.Controls.Add(c); t.SetColumnSpan(c, 3); }
        void Number(string name)
        {
            var (label, unit, decimals) = Words[name];
            var range = SettingsRules.Ranges.Single(r => r.Name == name);
            var n = new NumericUpDown { Minimum = (decimal)range.Min, Maximum = (decimal)range.Max, DecimalPlaces = decimals, Width = 90, Increment = decimals > 0 ? 0.5m : 1 };
            _numbers[name] = n;
            t.Controls.Add(new Label { Text = label, AutoSize = true, Padding = new Padding(0, 5, 6, 0) });
            t.Controls.Add(n);
            t.Controls.Add(new Label { Text = unit, AutoSize = true, Padding = new Padding(0, 5, 0, 0) });
        }

        Heading("Alerts");
        foreach (var name in new[] { nameof(AppSettings.AppHourLimitGB), nameof(AppSettings.AppDayLimitGB), nameof(AppSettings.SustainedRateMBps),
                     nameof(AppSettings.SustainedMinutes), nameof(AppSettings.DriveDayLimitGB), nameof(AppSettings.AlertCooldownHours) }) Number(name);
        Full(_notify);
        Full(_notes);
        var browse = new Button { Text = "Choose...", AutoSize = true };
        browse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { InitialDirectory = _notesFolder.Text, Description = "Folder for alert notes" };
            if (dlg.ShowDialog(this) == DialogResult.OK) _notesFolder.Text = dlg.SelectedPath;
        };
        var notesRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        notesRow.Controls.AddRange(new Control[] { _notesFolder, browse });
        Full(notesRow);

        Heading("Apps to ignore (no alerts; still measured). One per line, as shown in Top writers, e.g. steam.exe");
        Full(_ignored);
        Heading("Per-app limits (leave a cell empty to use the general limit; 0 turns that rule off for the app)");
        Full(_overrides);
        Heading("App groups: count every program under a folder as one app (e.g. all of one product's processes)");
        Full(_groups);

        Heading("Measuring and history");
        foreach (var name in new[] { nameof(AppSettings.SampleSeconds), nameof(AppSettings.SaveEveryMinutes), nameof(AppSettings.HealthReadMinutes),
                     nameof(AppSettings.KeepMinuteDetailDays), nameof(AppSettings.KeepHourlyDays), nameof(AppSettings.KeepDailyDays), nameof(AppSettings.KeepAlertDays) }) Number(name);
        Full(_startup);

        Heading("Look");
        _theme.Items.AddRange(ThemeNames.Select(n => (object)n.Text).ToArray());
        t.Controls.Add(new Label { Text = "Theme", AutoSize = true, Padding = new Padding(0, 5, 6, 0) });
        t.Controls.Add(_theme);
        t.SetColumnSpan(_theme, 2);

        var save = new Button { Text = "Save settings", AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
        var reset = new Button { Text = "Put back the defaults", AutoSize = true, Margin = new Padding(8, 12, 0, 0) };
        save.Click += (_, _) => Save();
        reset.Click += (_, _) => { Show(new AppSettings()); _result.ForeColor = SystemColors.ControlText; _result.Text = "Defaults shown. Save settings to use them."; };
        var buttons = new FlowLayoutPanel { AutoSize = true };
        buttons.Controls.AddRange(new Control[] { save, reset });
        Full(buttons);
        Full(_result);

        Controls.Add(t);
        Show(engine.Settings);
    }

    private void Show(AppSettings s)
    {
        foreach (var r in SettingsRules.Ranges) _numbers[r.Name].Value = Math.Clamp((decimal)r.Get(s), _numbers[r.Name].Minimum, _numbers[r.Name].Maximum);
        _ignored.Text = string.Join("\r\n", s.IgnoredApps);
        _overrides.Rows.Clear();
        foreach (var o in s.AppOverrides)
            _overrides.Rows.Add(o.App, Num(o.HourLimitGB), Num(o.DayLimitGB), Num(o.SustainedRateMBps), o.SustainedMinutes?.ToString(CultureInfo.InvariantCulture) ?? "");
        _groups.Rows.Clear();
        foreach (var g in s.AppGroups) _groups.Rows.Add(g.Name, g.Folder);
        _notify.Checked = s.ShowNotifications;
        _notes.Checked = s.WriteAlertNotes;
        _notesFolder.Text = s.AlertNotesFolder;
        _theme.SelectedIndex = Array.FindIndex(ThemeNames, n => n.Choice == s.ThemeChoice);
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        _startup.Checked = run?.GetValue(RunValue) is string;
    }

    private void Save()
    {
        var s = _engine.Settings; // keeps fields this page doesn't show
        foreach (var r in SettingsRules.Ranges) r.Set(s, (double)_numbers[r.Name].Value);
        s.IgnoredApps = _ignored.Lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

        var errors = new List<string>();
        s.AppOverrides = new List<AppOverride>();
        foreach (DataGridViewRow row in _overrides.Rows)
        {
            if (row.IsNewRow) continue;
            string app = Cell(row, 0);
            if (app.Length == 0) continue;
            var o = s.AppOverrides.FirstOrDefault(x => x.App.Equals(app, StringComparison.OrdinalIgnoreCase)) ?? new AppOverride { App = app };
            o.HourLimitGB = ParseOptional(Cell(row, 1), app, "per hour", errors);
            o.DayLimitGB = ParseOptional(Cell(row, 2), app, "per day", errors);
            o.SustainedRateMBps = ParseOptional(Cell(row, 3), app, "rate", errors);
            double? minutes = ParseOptional(Cell(row, 4), app, "minutes", errors);
            o.SustainedMinutes = minutes is double m ? (int)m : null;
            if (!s.AppOverrides.Contains(o)) s.AppOverrides.Add(o);
        }
        s.AppGroups = new List<AppGroup>();
        foreach (DataGridViewRow row in _groups.Rows)
        {
            if (row.IsNewRow || (Cell(row, 0).Length == 0 && Cell(row, 1).Length == 0)) continue;
            s.AppGroups.Add(new AppGroup { Name = Cell(row, 0), Folder = Cell(row, 1) });
        }
        s.ShowNotifications = _notify.Checked;
        s.WriteAlertNotes = _notes.Checked;
        s.AlertNotesFolder = _notesFolder.Text.Trim();
        s.Theme = ThemeNames[Math.Max(_theme.SelectedIndex, 0)].Choice.ToString();
        if (s.WriteAlertNotes && !Directory.Exists(s.AlertNotesFolder)) errors.Add($"The notes folder doesn't exist: {s.AlertNotesFolder}");

        if (errors.Count > 0)
        {
            _result.ForeColor = AppTheme.Colors.Bad;
            _result.Text = "Not saved: " + string.Join(" ", errors);
            return;
        }
        var corrections = _engine.ApplySettings(s);
        SetStartup(_startup.Checked);
        Show(_engine.Settings);
        _result.ForeColor = corrections.Count == 0 ? AppTheme.Colors.Good : AppTheme.Colors.Warn;
        _result.Text = corrections.Count == 0 ? $"Saved at {DateTime.Now:HH:mm:ss}." : "Saved, with corrections: " + string.Join(" ", corrections);
        Saved?.Invoke();
    }

    private static void SetStartup(bool on)
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) run.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --tray");
        else if (run.GetValue(RunValue) is not null) run.DeleteValue(RunValue);
    }

    private static double? ParseOptional(string text, string app, string what, List<string> errors)
    {
        if (text.Length == 0) return null;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double v) && v >= 0) return v;
        errors.Add($"{app}: \"{text}\" is not a number of 0 or more ({what}).");
        return null;
    }

    private static string Num(double? v) => v?.ToString("0.###", CultureInfo.CurrentCulture) ?? "";
    private static string Cell(DataGridViewRow row, int i) => (row.Cells[i].Value?.ToString() ?? "").Trim();

    private static DataGridView Grid(params (string Name, int Width)[] columns)
    {
        var g = new DataGridView
        {
            Height = 120, Width = 620, AllowUserToAddRows = true, AllowUserToDeleteRows = true, RowHeadersWidth = 24,
            BackgroundColor = SystemColors.Window, ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
        };
        foreach (var (n, w) in columns) g.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = n, Width = w });
        return g;
    }
}
