using WriteWatch.Core;
using Xunit;

namespace WriteWatch.Tests;

public class ThemeTests
{
    [Theory]
    [InlineData(ThemeChoice.System, true, false)]
    [InlineData(ThemeChoice.System, false, true)]
    [InlineData(ThemeChoice.System, null, false)] // Windows doesn't say: light, as Windows itself does
    [InlineData(ThemeChoice.Light, false, false)]
    [InlineData(ThemeChoice.Light, true, false)]
    [InlineData(ThemeChoice.Dark, true, true)]
    [InlineData(ThemeChoice.Dark, null, true)]
    public void UseDark_FollowsTheChoiceAndWindowsAppMode(ThemeChoice choice, bool? windowsLight, bool expectDark) =>
        Assert.Equal(expectDark, ThemeRules.UseDark(choice, windowsLight));

    [Theory]
    [InlineData("System", ThemeChoice.System)]
    [InlineData("dark", ThemeChoice.Dark)]
    [InlineData(" LIGHT ", ThemeChoice.Light)]
    public void Parse_IgnoresCaseAndSpaces(string text, ThemeChoice expected) => Assert.Equal(expected, ThemeRules.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Blue")]
    [InlineData("2")] // a number is not a theme name, even though the enum has a value 2
    public void Parse_UnknownIsNull(string? text) => Assert.Null(ThemeRules.Parse(text));

    [Fact]
    public void Default_IsSystem() => Assert.Equal(ThemeChoice.System, new AppSettings().ThemeChoice);

    [Fact]
    public void Load_UnknownTheme_UsesSystemAndSaysWhy()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "settings.json"), "{ \"Theme\": \"Purple\", \"AppHourLimitGB\": 3 }");
        var store = new SettingsStore(dir.Path);
        var s = store.Load();
        Assert.Equal("System", s.Theme);
        Assert.Equal(3, s.AppHourLimitGB);
        Assert.Contains(store.LoadProblems, p => p.Contains("Theme was \"Purple\"") && p.Contains("System, Light or Dark"));
    }

    [Fact]
    public void SaveAndLoad_KeepsTheChoice_WrittenInItsOwnSpelling()
    {
        using var dir = new TempDir();
        var store = new SettingsStore(dir.Path);
        store.Save(new AppSettings { Theme = "dark" });
        Assert.Contains("\"Theme\": \"Dark\"", File.ReadAllText(store.FilePath));
        var back = store.Load();
        Assert.Equal(ThemeChoice.Dark, back.ThemeChoice);
        Assert.Empty(store.LoadProblems);
    }
}
