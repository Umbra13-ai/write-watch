namespace WriteWatch.Core;

/// <summary>
/// Decides which app a program's writes count toward. Every process of the same program file name counts as one
/// app ("chrome.exe" for all Chrome processes). An app group from the settings counts every program under its folder
/// as one app instead, for example every Antigravity process. Names are matched ignoring case.
/// </summary>
public sealed class AppGrouper
{
    private readonly List<(string Name, string Folder)> _groups;

    public AppGrouper(IEnumerable<AppGroup> groups)
    {
        // Longest folder first, so a group for a subfolder wins over one for its parent.
        _groups = groups
            .Where(g => g.Name.Trim().Length > 0 && g.Folder.Trim().Length > 0)
            .Select(g => (g.Name.Trim(), NormalizeFolder(g.Folder)))
            .OrderByDescending(g => g.Item2.Length)
            .ToList();
    }

    /// <summary>The app key for a program. <paramref name="exe"/> is a full path when known, else just a file name.</summary>
    public string AppFor(string exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return UnknownApp;
        string trimmed = exe.Trim();
        if (Path.IsPathFullyQualified(trimmed))
        {
            foreach (var (name, folder) in _groups)
                if (trimmed.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return name;
        }
        return Path.GetFileName(trimmed).ToLowerInvariant() is { Length: > 0 } file ? file : UnknownApp;
    }

    /// <summary>The app name used for writes no process could be found for.</summary>
    public const string UnknownApp = "(unknown)";

    private static string NormalizeFolder(string folder)
    {
        string f = folder.Trim().Replace('/', '\\');
        return f.EndsWith('\\') ? f : f + "\\";
    }
}
