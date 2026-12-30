using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace RimSphere.Client;

// The game supplies this flag from LanguageDatabase in the client assembly.
internal static partial class RimText
{
    [ThreadStatic] internal static bool Chinese;
}

public sealed class LocalizationTests
{
    [Theory]
    [InlineData("ChineseSimplified (简体中文)", true)]
    [InlineData("ChineseTraditional (繁體中文)", true)]
    [InlineData("ChineseSimplified", true)]
    [InlineData("ChineseTraditional", true)]
    [InlineData("English", false)]
    [InlineData("German (Deutsch)", false)]
    [InlineData("Japanese (日本語)", false)]
    [InlineData(null, false)]
    public void SelectsLanguageFromGameFolder(string? folder, bool expected)
    {
        RimText.Chinese = RimText.UsesChinese(folder);
        Assert.Equal(expected, RimText.Chinese);
        Assert.Equal(expected ? "加入他人殖民地" : "Join a colony", RimText.Get("加入他人殖民地"));
    }

    [Fact]
    public void SystemMessagesPreserveNamesAndFieldOrder()
    {
        const string zh = "求援殖民地：森林 {1} · Northstar";
        const string en = "Colony requesting help: 森林 {1} · Northstar";
        RimText.Chinese = false;
        Assert.Equal(en, RimText.Received(zh));
        Assert.Equal("Fire at Alex", RimText.Received("射击 Alex"));
        Assert.Equal("陌生内容 Alex {0}", RimText.Received("陌生内容 Alex {0}"));
        RimText.Chinese = true;
        Assert.Equal(zh, RimText.Received(en));
        Assert.Equal("射击 Alex", RimText.Received("Fire at Alex"));
    }

    [Fact]
    public void AllTranslationsRetainFormatArguments()
    {
        using var stream = typeof(RimText).Assembly.GetManifestResourceStream("RimSphere.English.json");
        var dictionary = JsonSerializer.Deserialize<Dictionary<string, string>>(stream!)!;
        Assert.NotEmpty(dictionary);
        static IEnumerable<string> Fields(string s) =>
            Regex.Matches(s, @"\{\d+[^{}]*\}").Select(m => m.Value).Order();
        foreach (var (key, value) in dictionary)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), key);
            Assert.Equal(Fields(key), Fields(value));
        }
    }
}
