using System.Globalization;
using System.Text;
using WriteWatch.Core;

namespace WriteWatch;

/// <summary>
/// The --headless mode: runs the monitor with no window for a set time, then writes a plain-text report of what it
/// measured and any alerts. Used for checks and troubleshooting; it never shows notifications.
/// </summary>
internal static class Headless
{
    public static int Run(string dataDir, int seconds, string? reportPath, bool noSensor)
    {
        var alerts = new List<WriteAlert>();
        var started = DateTime.UtcNow;
        using var engine = new WatchEngine(new EngineOptions { DataDir = dataDir, UseSensor = !noSensor });
        engine.AlertRaised += a => { lock (alerts) alerts.Add(a); Console.WriteLine("ALERT: " + a.Why); };
        engine.Start();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        engine.Tick();
        engine.Save();

        List<WriteAlert> captured;
        lock (alerts) captured = alerts.ToList();
        string report = Report(engine, started, captured);
        Console.WriteLine(report);
        if (reportPath is not null) File.WriteAllText(reportPath, report);
        return 0;
    }

    private static string Report(WatchEngine engine, DateTime startedUtc, List<WriteAlert> alerts)
    {
        var c = CultureInfo.InvariantCulture;
        var st = engine.Status;
        var sb = new StringBuilder();
        long now = engine.NowMinute;
        long runStart = MinuteClock.ToMinute(startedUtc);
        double runSeconds = (DateTime.UtcNow - startedUtc).TotalSeconds;

        sb.AppendLine($"{Product.Name} headless report, {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", c)} local");
        sb.AppendLine($"Measured with: {st.Source}");
        if (st.SensorProblem is not null) sb.AppendLine($"Sensor: {st.SensorProblem}");
        if (st.LastError is not null) sb.AppendLine($"Last error: {st.LastError}");
        if (st.UnreadableProcesses > 0) sb.AppendLine($"Processes whose counters Windows does not show without administrator rights (mostly services and system processes): {st.UnreadableProcesses}. Their writes are missing from the app list but are in the drive totals.");
        sb.AppendLine($"Ran for {runSeconds:0} s. {Product.Name} itself wrote {Units.FormatBytes(st.SelfWrittenBytes)} in that time " +
                      $"(about {Units.FormatBytes((long)(st.SelfWrittenBytes / Math.Max(runSeconds, 1) * 86400))} per day at this rate).");
        foreach (var p in st.Problems) sb.AppendLine("Note: " + p);
        sb.AppendLine();

        sb.AppendLine("Top writers during this run:");
        AppendTop(sb, engine, engine.AppTotals(runStart, now + 1), 15);
        sb.AppendLine();
        sb.AppendLine("Top writers in the last 24 hours (from saved history and this run):");
        AppendTop(sb, engine, engine.AppTotals(now - 1439, now + 1), 15);
        sb.AppendLine();

        sb.AppendLine("Drives (each drive's own counter):");
        var run = engine.DriveTotals(runStart, now + 1);
        foreach (var d in engine.Disks)
            sb.AppendLine($"  {d.Label}: {d.Model} {d.BusType} {(d.IsSsd == true ? "SSD" : d.IsSsd == false ? "HDD" : "")}, " +
                          $"{Units.FormatBytes(run.GetValueOrDefault(d.Number))} written during this run");
        foreach (var (h, disk) in engine.Health)
        {
            string temp = h.TemperatureCelsius is int tc ? $", {tc} C" : "";
            string warn = h.CriticalWarning != 0 ? $", warning: {NvmeHealthLog.DescribeCriticalWarning(h.CriticalWarning)}" : "";
            sb.AppendLine($"  Disk {h.Disk} lifetime: {Units.FormatBytes(h.DataUnitsWrittenBytes)} written, {Units.FormatBytes(h.DataUnitsReadBytes)} read, {h.PercentUsed}% of rated life used, {h.AvailableSparePercent}% spare{temp}, {h.PowerOnHours} power-on hours, {h.MediaErrors} media errors{warn}");
        }
        sb.AppendLine();

        var topFolders = engine.TopFoldersAll(10);
        if (topFolders.Count > 0)
        {
            sb.AppendLine("Top written folders (last 24 hours):");
            foreach (var (folder, bytes, topApp) in topFolders)
                sb.AppendLine($"  {Units.FormatBytes(bytes),10}  {topApp,-18}  {folder}");
            sb.AppendLine();
        }

        sb.AppendLine(alerts.Count == 0 ? "Alerts: none." : $"Alerts ({alerts.Count}):");
        foreach (var a in alerts) sb.AppendLine($"  [{AlertNotes.RuleName(a.Kind)}] {a.Why}");
        return sb.ToString();
    }

    private static void AppendTop(StringBuilder sb, WatchEngine engine, Dictionary<string, AlertRules.AppTotal> totals, int count)
    {
        if (totals.Count == 0) { sb.AppendLine("  (nothing measured)"); return; }
        foreach (var (app, t) in totals.OrderByDescending(kv => kv.Value.Bytes).Take(count))
        {
            var info = engine.AppInfo(app);
            string path = info?.Paths.FirstOrDefault() ?? "";
            sb.AppendLine($"  {Units.FormatBytes(t.Bytes),10}  {app}  {path}");
        }
    }
}
