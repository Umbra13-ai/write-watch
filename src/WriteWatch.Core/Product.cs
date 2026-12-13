namespace WriteWatch.Core;

/// <summary>
/// The product's display name, in one place. The installer has its own copy (MyAppName in WriteWatch.iss);
/// keep the two the same. Internal names (WriteWatch.exe, the WriteWatch data folder, pipe and mutex names) are
/// identifiers, not display text, and stay as they are.
/// </summary>
public static class Product
{
    public const string Name = "Write Watch";

    /// <summary>The scheduled task setup creates for the sensor (SensorTask in WriteWatch.iss).</summary>
    public const string SensorTaskName = Name + " Sensor";
}
