using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WriteWatch.Core;
using WriteWatch.Core.Sensor;

namespace WriteWatch;

public static class Program
{
    // The installer's AppMutex waits on this name (default data folder); keep the two in step.
    private const string MutexBaseName = @"Local\WriteWatchSingleInstanceMutex";
    public const string AppName = Product.Name;

    public static string DefaultDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WriteWatch");

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int pid);

    [STAThread]
    public static int Main(string[] args)
    {
        // The sensor, started as SYSTEM by the "Write Watch Sensor" task: no window and no files.
        if (HasFlag(args, "--sensor"))
            return SensorHost.Run(CancellationToken.None, msg => Console.Error.WriteLine(msg));

        string dataDir = GetArgValue(args, "--data-dir") ?? DefaultDataDir;
        bool isDefaultData = GetArgValue(args, "--data-dir") is null;

        // Headless: measure for a set time and write a report. No window, tray icon or notifications.
        if (HasFlag(args, "--headless"))
        {
            AttachConsole(-1);
            return Headless.Run(dataDir,
                int.TryParse(GetArgValue(args, "--run-seconds"), out int secs) && secs > 0 ? secs : 300,
                GetArgValue(args, "--report"),
                HasFlag(args, "--no-sensor"));
        }

        string mutexName = isDefaultData ? MutexBaseName : MutexBaseName + "." + Hash(Path.GetFullPath(dataDir));
        using var mutex = new Mutex(true, mutexName, out bool first);
        if (!first)
        {
            // Already running: it shows its window when started again from the Start menu (see TrayApp's activation event).
            TrayApp.SignalRunningCopy(mutexName);
            return 0;
        }

        ApplicationConfiguration.Initialize();
        using var app = new TrayApp(dataDir, mutexName, showWindow: !HasFlag(args, "--tray"));
        Application.Run(app);
        return 0;
    }

    public static bool HasFlag(string[] args, string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

    public static string? GetArgValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s.ToLowerInvariant())))[..16];
}
