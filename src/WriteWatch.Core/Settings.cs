using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WriteWatch.Core;

/// <summary>A per-app change to the alert limits. A null limit uses the general one; 0 turns that rule off for the app.</summary>
public sealed class AppOverride
{
    /// <summary>The app as shown in the list: an exe file name ("steam.exe") or an app group's name.</summary>
    public string App { get; set; } = "";
    public double? HourLimitGB { get; set; }
    public double? DayLimitGB { get; set; }
    public double? SustainedRateMBps { get; set; }
    public int? SustainedMinutes { get; set; }

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Counts every program under one folder as one app, for example all the processes of one product.</summary>
public sealed class AppGroup
{
    public string Name { get; set; } = "";
    public string Folder { get; set; } = "";

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>
/// Everything the user can set. Every limit and timing lives here; the defaults are the values below.
/// Stored as settings.json in the data folder. Fields this version doesn't know are kept when saving.
/// </summary>
public sealed class AppSettings
{
    public int Version { get; set; } = 1;

    // Alert rules (0 turns a rule off).
    public double AppHourLimitGB { get; set; } = 10;
    public double AppDayLimitGB { get; set; } = 50;
    public double SustainedRateMBps { get; set; } = 25;
    public int SustainedMinutes { get; set; } = 5;
    public double DriveDayLimitGB { get; set; } = 100;
    public double AlertCooldownHours { get; set; } = 6;

    public List<string> IgnoredApps { get; set; } = new();
    public List<AppOverride> AppOverrides { get; set; } = new();
    public List<AppGroup> AppGroups { get; set; } = new();

    // Measuring and saving.
    public int SampleSeconds { get; set; } = 5;
    public int SaveEveryMinutes { get; set; } = 10;
    public int HealthReadMinutes { get; set; } = 60;

    // How long history is kept.
    public int KeepMinuteDetailDays { get; set; } = 2;
    public int KeepHourlyDays { get; set; } = 90;
    public int KeepDailyDays { get; set; } = 730;
    public int KeepAlertDays { get; set; } = 365;

    // Where alerts go.
    public bool ShowNotifications { get; set; } = true;
    public bool WriteAlertNotes { get; set; }
    public string AlertNotesFolder { get; set; } = "";

    // Look. "System" follows Windows' app mode; "Light" or "Dark" fixes it.
    public string Theme { get; set; } = ThemeRules.Default.ToString();

    /// <summary>The theme as a choice; anything unknown reads as the default.</summary>
    [JsonIgnore] public ThemeChoice ThemeChoice => ThemeRules.Parse(Theme) ?? ThemeRules.Default;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public AppSettings Clone() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, SettingsStore.JsonOptions), SettingsStore.JsonOptions)!;

    /// <summary>The override for an app, matched by name ignoring case, or null.</summary>
    public AppOverride? OverrideFor(string app) =>
        AppOverrides.FirstOrDefault(o => string.Equals(o.App.Trim(), app, StringComparison.OrdinalIgnoreCase));

    public bool IsIgnored(string app) => IgnoredApps.Any(a => string.Equals(a.Trim(), app, StringComparison.OrdinalIgnoreCase));
}

/// <summary>One numeric setting's allowed range, used to check loaded and edited settings.</summary>
public sealed record SettingRange(string Name, double Min, double Max, Func<AppSettings, double> Get, Action<AppSettings, double> Set);

public static class SettingsRules
{
    /// <summary>The allowed range of every numeric setting. The settings page and the loader both use these.</summary>
    public static readonly IReadOnlyList<SettingRange> Ranges = new SettingRange[]
    {
        new(nameof(AppSettings.AppHourLimitGB), 0, 100_000, s => s.AppHourLimitGB, (s, v) => s.AppHourLimitGB = v),
        new(nameof(AppSettings.AppDayLimitGB), 0, 1_000_000, s => s.AppDayLimitGB, (s, v) => s.AppDayLimitGB = v),
        new(nameof(AppSettings.SustainedRateMBps), 0, 100_000, s => s.SustainedRateMBps, (s, v) => s.SustainedRateMBps = v),
        new(nameof(AppSettings.SustainedMinutes), 1, 1440, s => s.SustainedMinutes, (s, v) => s.SustainedMinutes = (int)v),
        new(nameof(AppSettings.DriveDayLimitGB), 0, 1_000_000, s => s.DriveDayLimitGB, (s, v) => s.DriveDayLimitGB = v),
        new(nameof(AppSettings.AlertCooldownHours), 0.1, 24 * 30, s => s.AlertCooldownHours, (s, v) => s.AlertCooldownHours = v),
        new(nameof(AppSettings.SampleSeconds), 1, 60, s => s.SampleSeconds, (s, v) => s.SampleSeconds = (int)v),
        new(nameof(AppSettings.SaveEveryMinutes), 1, 60, s => s.SaveEveryMinutes, (s, v) => s.SaveEveryMinutes = (int)v),
        new(nameof(AppSettings.HealthReadMinutes), 5, 24 * 60, s => s.HealthReadMinutes, (s, v) => s.HealthReadMinutes = (int)v),
        new(nameof(AppSettings.KeepMinuteDetailDays), 2, 14, s => s.KeepMinuteDetailDays, (s, v) => s.KeepMinuteDetailDays = (int)v),
        new(nameof(AppSettings.KeepHourlyDays), 7, 3650, s => s.KeepHourlyDays, (s, v) => s.KeepHourlyDays = (int)v),
        new(nameof(AppSettings.KeepDailyDays), 30, 36500, s => s.KeepDailyDays, (s, v) => s.KeepDailyDays = (int)v),
        new(nameof(AppSettings.KeepAlertDays), 1, 36500, s => s.KeepAlertDays, (s, v) => s.KeepAlertDays = (int)v),
    };

    /// <summary>
    /// Puts every out-of-range or unusable value back to its default and says what was changed.
    /// Whole-number settings given as fractions are rounded down by the loader before this runs.
    /// </summary>
    public static List<string> Normalize(AppSettings s)
    {
        var problems = new List<string>();
        var defaults = new AppSettings();
        foreach (var r in Ranges)
        {
            double v = r.Get(s);
            if (double.IsNaN(v) || v < r.Min || v > r.Max)
            {
                double d = r.Get(defaults);
                problems.Add($"{r.Name} was {Units.FormatNumber(v)}; it must be from {Units.FormatNumber(r.Min)} to {Units.FormatNumber(r.Max)}, so the default {Units.FormatNumber(d)} is used.");
                r.Set(s, d);
            }
        }
        s.IgnoredApps = (s.IgnoredApps ?? new()).Select(a => (a ?? "").Trim()).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        s.AppOverrides ??= new();
        if (s.AppOverrides.RemoveAll(o => o is null) > 0) problems.Add("Empty app overrides were dropped.");
        static bool Invalid(double? value, string setting)
        {
            if (value is not double n) return false;
            var range = Ranges.First(r => r.Name == setting);
            return !double.IsFinite(n) || n < range.Min || n > range.Max;
        }
        foreach (var o in s.AppOverrides.ToList())
        {
            o.App = (o.App ?? "").Trim();
            if (o.App.Length == 0) { s.AppOverrides.Remove(o); problems.Add("An app override with no app name was dropped."); continue; }
            bool hour = Invalid(o.HourLimitGB, nameof(AppSettings.AppHourLimitGB));
            bool day = Invalid(o.DayLimitGB, nameof(AppSettings.AppDayLimitGB));
            bool rate = Invalid(o.SustainedRateMBps, nameof(AppSettings.SustainedRateMBps));
            bool minutes = Invalid(o.SustainedMinutes, nameof(AppSettings.SustainedMinutes));
            if (hour || day || rate || minutes)
            {
                problems.Add($"The override for {o.App} had a negative or out-of-range value; those values now use the general limits.");
                if (hour) o.HourLimitGB = null;
                if (day) o.DayLimitGB = null;
                if (rate) o.SustainedRateMBps = null;
                if (minutes) o.SustainedMinutes = null;
            }
        }
        s.AppGroups ??= new();
        if (s.AppGroups.RemoveAll(g => g is null) > 0) problems.Add("Empty app groups were dropped.");
        foreach (var g in s.AppGroups.ToList())
        {
            g.Name = (g.Name ?? "").Trim();
            g.Folder = (g.Folder ?? "").Trim();
            if (g.Name.Length == 0 || g.Folder.Length == 0 || !Path.IsPathFullyQualified(g.Folder))
            {
                s.AppGroups.Remove(g);
                problems.Add($"The app group \"{g.Name}\" was dropped: it needs a name and a full folder path.");
            }
        }
        if (ThemeRules.Parse(s.Theme) is ThemeChoice theme) s.Theme = theme.ToString();
        else
        {
            problems.Add($"Theme was \"{s.Theme}\"; it must be System, Light or Dark, so {ThemeRules.Default} is used.");
            s.Theme = ThemeRules.Default.ToString();
        }
        s.AlertNotesFolder = (s.AlertNotesFolder ?? "").Trim();
        if (s.WriteAlertNotes && (s.AlertNotesFolder.Length == 0 || !Path.IsPathFullyQualified(s.AlertNotesFolder)))
        {
            s.WriteAlertNotes = false;
            problems.Add("Alert notes were turned off: the notes folder must be a full folder path.");
        }
        return problems;
    }
}

/// <summary>Reads and writes settings.json. Unknown fields survive a load and save.</summary>
public sealed class SettingsStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public string FilePath { get; }
    public SettingsStore(string dataDir) => FilePath = Path.Combine(dataDir, "settings.json");

    /// <summary>The problems found the last time settings were loaded (empty when the file was fine).</summary>
    public IReadOnlyList<string> LoadProblems { get; private set; } = Array.Empty<string>();

    public DateTime LastWriteUtc => File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;

    /// <summary>Loads settings; a missing file gives the defaults. A file that can't be read as settings gives the
    /// defaults and a problem message, and is left as it is so nothing the user wrote is lost.</summary>
    public AppSettings Load()
    {
        var problems = new List<string>();
        AppSettings s;
        if (!File.Exists(FilePath)) s = new AppSettings();
        else
        {
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(FilePath));
                if (node is not JsonObject obj) throw new JsonException("The file is not a JSON object.");
                RoundWholeNumbers(obj);
                s = obj.Deserialize<AppSettings>(JsonOptions) ?? new AppSettings();
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                problems.Add($"settings.json could not be read ({e.Message}); the default settings are in use until it is fixed or saved again.");
                s = new AppSettings();
            }
        }
        problems.AddRange(SettingsRules.Normalize(s));
        LoadProblems = problems;
        return s;
    }

    /// <summary>Checks and saves settings, replacing the file in one step. Returns the problems corrected first.</summary>
    public List<string> Save(AppSettings settings)
    {
        var problems = SettingsRules.Normalize(settings);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(tmp, FilePath, overwrite: true);
        return problems;
    }

    // Whole-number settings written as 2.5 by hand would otherwise fail the whole load.
    private static void RoundWholeNumbers(JsonObject obj)
    {
        foreach (var name in new[] { nameof(AppSettings.SustainedMinutes), nameof(AppSettings.SampleSeconds), nameof(AppSettings.SaveEveryMinutes),
                     nameof(AppSettings.HealthReadMinutes), nameof(AppSettings.KeepMinuteDetailDays), nameof(AppSettings.KeepHourlyDays),
                     nameof(AppSettings.KeepDailyDays), nameof(AppSettings.KeepAlertDays), nameof(AppSettings.Version) })
        {
            var key = obj.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (key is null || obj[key] is not JsonValue v) continue;
            if (v.TryGetValue<double>(out double d) && d != Math.Floor(d)) obj[key] = (int)Math.Floor(d);
        }
    }
}
