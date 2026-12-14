using System.Diagnostics;
using System.Text.Json;

namespace WriteWatch.Core;

/// <summary>What is known about one app: the programs seen for it and when.</summary>
public sealed class AppInfo
{
    public string App { get; set; } = "";
    /// <summary>Program paths seen for this app, most recent first (at most <see cref="AppCatalog.MaxPaths"/>).</summary>
    public List<string> Paths { get; set; } = new();
    /// <summary>The product name from the program's file details, when it has one.</summary>
    public string? Product { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
}

/// <summary>The apps seen so far, saved as apps.json. Saved only when something new was learned.</summary>
public sealed class AppCatalog
{
    public const int MaxPaths = 5;
    private readonly string _path;
    private readonly Dictionary<string, AppInfo> _apps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _productCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;

    public AppCatalog(string dataDir) => _path = Path.Combine(dataDir, "apps.json");

    public void Load()
    {
        _apps.Clear();
        if (!File.Exists(_path)) return;
        try
        {
            var list = JsonSerializer.Deserialize<List<AppInfo>>(File.ReadAllText(_path)) ?? new();
            foreach (var a in list.Where(a => a.App.Length > 0)) _apps[a.App] = a;
        }
        catch (JsonException e)
        {
            // A damaged catalog only loses program paths; it is rebuilt as apps write. The status line shows this.
            LoadProblem = $"apps.json could not be read ({e.Message}); program paths are being collected again.";
        }
    }

    /// <summary>Why apps.json couldn't be read at start, or null.</summary>
    public string? LoadProblem { get; private set; }

    /// <summary>Records that <paramref name="exe"/> wrote as part of <paramref name="app"/>.</summary>
    public void Seen(string app, string exe, DateTime utc)
    {
        if (!_apps.TryGetValue(app, out var info))
        {
            _apps[app] = info = new AppInfo { App = app, FirstSeenUtc = utc };
            _dirty = true;
        }
        // Last-seen times are saved at the next save; they don't make the catalog dirty by themselves.
        info.LastSeenUtc = utc;
        if (Path.IsPathFullyQualified(exe))
        {
            int i = info.Paths.FindIndex(p => string.Equals(p, exe, StringComparison.OrdinalIgnoreCase));
            if (i != 0)
            {
                if (i > 0) info.Paths.RemoveAt(i);
                info.Paths.Insert(0, exe);
                if (info.Paths.Count > MaxPaths) info.Paths.RemoveRange(MaxPaths, info.Paths.Count - MaxPaths);
                _dirty = true;
            }
            if (info.Product is null && ProductOf(exe) is { } product) { info.Product = product; _dirty = true; }
        }
    }

    public AppInfo? Get(string app)
    {
        if (_apps.TryGetValue(app, out var a) && a.Paths.Count > 0) return a;
        if (!app.Contains('.') && _apps.TryGetValue(app + ".exe", out var exeInfo) && exeInfo.Paths.Count > 0) return exeInfo;
        return a;
    }
    public IReadOnlyList<string> PathsFor(string app) => Get(app)?.Paths ?? (IReadOnlyList<string>)Array.Empty<string>();
    public IEnumerable<AppInfo> All => _apps.Values;

    /// <summary>Saves when something new was learned. Returns true if the file was written.</summary>
    public bool SaveIfChanged()
    {
        if (!_dirty) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_apps.Values.OrderBy(a => a.App).ToList(), new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _path, overwrite: true);
        _dirty = false;
        return true;
    }

    private string? ProductOf(string exe)
    {
        if (_productCache.TryGetValue(exe, out var cached)) return cached;
        string? product = null;
        try
        {
            var v = FileVersionInfo.GetVersionInfo(exe);
            product = string.IsNullOrWhiteSpace(v.ProductName) ? (string.IsNullOrWhiteSpace(v.FileDescription) ? null : v.FileDescription.Trim()) : v.ProductName.Trim();
        }
        catch (Exception e) when (e is FileNotFoundException or UnauthorizedAccessException or IOException) { }
        _productCache[exe] = product;
        return product;
    }
}
