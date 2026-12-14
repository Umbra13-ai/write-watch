using System.Globalization;
using System.Text;

namespace WriteWatch.Core;

/// <summary>
/// health.tsv: one line per reading of an SSD's lifetime counters, so the lifetime writes (TBW) can be shown over time.
/// A line is added only when the drive's counter has moved since the last line for that drive.
/// Columns: UTC time, disk number, serial, model, lifetime bytes written, lifetime bytes read, percent used,
/// power-on hours, available spare percent.
/// </summary>
public sealed class HealthLog
{
    public sealed record Entry(DriveHealth Health, string Serial, string Model);

    public string FilePath { get; }
    public HealthLog(string dataDir) => FilePath = Path.Combine(dataDir, "health.tsv");

    public static string ToLine(Entry e)
    {
        var c = CultureInfo.InvariantCulture;
        var h = e.Health;
        return string.Join('\t',
            h.ReadUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", c), h.Disk.ToString(c), Clean(e.Serial), Clean(e.Model),
            h.DataUnitsWrittenBytes.ToString(c), h.DataUnitsReadBytes.ToString(c), h.PercentUsed.ToString(c),
            h.PowerOnHours.ToString(c), h.AvailableSparePercent.ToString(c),
            h.TemperatureCelsius is int tc ? tc.ToString(c) : "",
            h.CriticalWarning.ToString(c), h.AvailableSpareThresholdPercent.ToString(c),
            h.HostWriteCommands.ToString(c), h.HostReadCommands.ToString(c),
            h.UnsafeShutdowns.ToString(c), h.MediaErrors.ToString(c));
    }

    public static bool TryParse(string line, out Entry? entry)
    {
        entry = null;
        var p = line.Split('\t');
        var c = CultureInfo.InvariantCulture;
        if (p.Length != 9 && p.Length != 16) return false;
        if (!DateTime.TryParseExact(p[0], "yyyy-MM-ddTHH:mm:ssZ", c, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)) return false;
        if (!int.TryParse(p[1], NumberStyles.None, c, out int disk)) return false;
        if (!long.TryParse(p[4], NumberStyles.None, c, out long written) || !long.TryParse(p[5], NumberStyles.None, c, out long read)) return false;
        if (!int.TryParse(p[6], NumberStyles.None, c, out int used) || !long.TryParse(p[7], NumberStyles.None, c, out long hours) || !int.TryParse(p[8], NumberStyles.None, c, out int spare)) return false;
        int? tempC = null;
        int crit = 0, spareThresh = 0;
        long hostWriteCmds = 0, hostReadCmds = 0, unsafeShutdowns = 0, mediaErrors = 0;
        if (p.Length == 16)
        {
            if (p[9].Length > 0)
            {
                if (!int.TryParse(p[9], NumberStyles.AllowLeadingSign, c, out int tc)) return false;
                tempC = tc;
            }
            if (!int.TryParse(p[10], NumberStyles.None, c, out crit)
                || !int.TryParse(p[11], NumberStyles.None, c, out spareThresh)
                || !long.TryParse(p[12], NumberStyles.None, c, out hostWriteCmds)
                || !long.TryParse(p[13], NumberStyles.None, c, out hostReadCmds)
                || !long.TryParse(p[14], NumberStyles.None, c, out unsafeShutdowns)
                || !long.TryParse(p[15], NumberStyles.None, c, out mediaErrors))
                return false;
        }
        entry = new Entry(new DriveHealth(disk, t, written, read, used, hours, spare, tempC, crit, spareThresh, hostWriteCmds, hostReadCmds, unsafeShutdowns, mediaErrors), p[2], p[3]);
        return true;
    }

    /// <summary>Every readable line, oldest first.</summary>
    public List<Entry> ReadAll()
    {
        var list = new List<Entry>();
        if (!File.Exists(FilePath)) return list;
        foreach (var line in File.ReadLines(FilePath))
            if (TryParse(line, out var e)) list.Add(e!);
        return list;
    }

    /// <summary>Adds readings whose lifetime-written counter changed since the last line for the same drive (by serial).</summary>
    public int AppendChanged(IEnumerable<Entry> readings)
    {
        var last = ReadAll().GroupBy(e => e.Serial + "|" + e.Health.Disk).ToDictionary(g => g.Key, g => g.Last());
        var lines = new StringBuilder();
        int n = 0;
        foreach (var r in readings)
        {
            if (last.TryGetValue(r.Serial + "|" + r.Health.Disk, out var prev) && prev.Health.DataUnitsWrittenBytes == r.Health.DataUnitsWrittenBytes) continue;
            lines.Append(ToLine(r)).Append('\n');
            n++;
        }
        if (n > 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.AppendAllText(FilePath, lines.ToString(), new UTF8Encoding(false));
        }
        return n;
    }

    /// <summary>Drops lines older than the cutoff; rewrites the file only when there is something to drop.</summary>
    public void PruneBefore(DateTime cutoffUtc)
    {
        var all = ReadAll();
        var keep = all.Where(e => e.Health.ReadUtc >= cutoffUtc).ToList();
        if (keep.Count == all.Count) return;
        string tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, string.Concat(keep.Select(e => ToLine(e) + "\n")), new UTF8Encoding(false));
        File.Move(tmp, FilePath, overwrite: true);
    }

    private static string Clean(string s) => s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
}
