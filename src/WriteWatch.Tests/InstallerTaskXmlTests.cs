using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace WriteWatch.Tests;

/// <summary>
/// The sensor task's XML is built inside the Inno Setup script, so these tests read it from there.
/// An earlier build of setup failed on a real install because the XML declared encoding="UTF-8", which Task Scheduler
/// rejects ("unable to switch the encoding") once it has read the file into UTF-16 text.
/// </summary>
public class InstallerTaskXmlTests
{
    private const string ExampleExePath = @"C:\Program Files\Write Watch\WriteWatch.exe";

    [Fact]
    public void SensorTaskXmlHasNoEncodingDeclaration()
    {
        string xml = SensorTaskXmlFromSetupScript();
        Assert.DoesNotContain("<?xml", xml, StringComparison.Ordinal);
        Assert.StartsWith("<Task ", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void TaskSchedulerAcceptsTheSensorTaskXmlAsASystemBootTask()
    {
        // Parses the definition with Task Scheduler itself without registering anything (needs no admin rights).
        Type? serviceType = Type.GetTypeFromProgID("Schedule.Service");
        Assert.NotNull(serviceType);
        dynamic service = Activator.CreateInstance(serviceType!)!;
        service.Connect();
        dynamic task = service.NewTask(0);

        task.XmlText = SensorTaskXmlFromSetupScript();

        Assert.Equal("SYSTEM", (string)task.Principal.UserId, ignoreCase: true);
        Assert.Equal(1, (int)task.Triggers.Count);
        Assert.Equal(8, (int)task.Triggers.Item(1).Type); // TASK_TRIGGER_BOOT
        Assert.Equal($"\"{ExampleExePath}\"", (string)task.Actions.Item(1).Path);
        Assert.Equal("--sensor", (string)task.Actions.Item(1).Arguments);
    }

    /// <summary>Rebuilds the string SensorTaskXml() returns in WriteWatch.iss, with an example install path.</summary>
    private static string SensorTaskXmlFromSetupScript()
    {
        string script = File.ReadAllText(Path.Combine(RepoRoot(), "src", "installer", "WriteWatch.iss"));
        int start = script.IndexOf("function SensorTaskXml", StringComparison.Ordinal);
        Assert.True(start >= 0, "SensorTaskXml() not found in WriteWatch.iss");
        int body = script.IndexOf("Result :=", start, StringComparison.Ordinal);
        int end = script.IndexOf("end;", body, StringComparison.Ordinal);
        string expression = script[(body + "Result :=".Length)..end];

        var xml = new StringBuilder();
        foreach (Match m in Regex.Matches(expression, @"'((?:[^']|'')*)'|#13#10|XmlEscape\(ExpandConstant\('[^']*'\)\)"))
        {
            if (m.Value == "#13#10") xml.Append("\r\n");
            else if (m.Value.StartsWith("XmlEscape", StringComparison.Ordinal)) xml.Append(ExampleExePath);
            else xml.Append(m.Groups[1].Value.Replace("''", "'"));
        }
        return xml.ToString();
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "src", "installer", "WriteWatch.iss"))) return dir.FullName;
        throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
