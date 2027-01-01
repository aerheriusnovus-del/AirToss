using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AirToss.Core;
using Xunit;

namespace AirToss.Tests;

[Collection("AirTossLocalizationSwitch")]
public sealed class LocalizationTests
{
    private static Dictionary<string, string> LoadResource(string name)
    {
        using var stream = typeof(L).Assembly.GetManifestResourceStream(name)!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    [Fact]
    public void EmbeddedDictionariesArePopulatedAndPlaceholdersMatch()
    {
        var en = LoadResource("AirToss.Core.Strings.en.json");
        var zh = LoadResource("AirToss.Core.Strings.zh.json");
        Assert.True(en.Count >= 300, $"Expected substantial English dictionary, got {en.Count}");
        Assert.True(zh.Count >= 200, $"Expected Chinese dictionary intact, got {zh.Count}");

        var ph = new Regex(@"\{\d+(?::[^}]+)?\}");
        foreach (var pair in en)
        {
            Assert.False(string.IsNullOrWhiteSpace(pair.Key));
            Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"Empty translation for {pair.Key}");
            Assert.Equal(
                ph.Matches(pair.Key).Select(m => m.Value.Split(':')[0]).OrderBy(x => x).ToArray(),
                ph.Matches(pair.Value).Select(m => m.Value.Split(':')[0]).OrderBy(x => x).ToArray());
        }
        foreach (var pair in zh)
        {
            Assert.False(string.IsNullOrWhiteSpace(pair.Key));
            Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"Empty zh translation for {pair.Key}");
        }
    }

    [Fact]
    public void RuntimeLanguageSwitchTranslatesBothDirectionsAndFiresEvent()
    {
        string before = L.CurrentLanguage;
        try
        {
            L.SetLanguage("zh");
            Assert.True(L.IsChinese);
            Assert.Equal("设置", L.Z("设置"));
            Assert.Equal("打开面板", L.Get("Open panel"));

            int changes = 0;
            void OnChange() => changes++;
            L.LanguageChanged += OnChange;
            try { L.SetLanguage("en"); }
            finally { L.LanguageChanged -= OnChange; }

            Assert.False(L.IsChinese);
            Assert.True(changes >= 1);
            Assert.Equal("Settings", L.Z("设置"));
            Assert.Equal("Open panel", L.Get("Open panel"));
        }
        finally
        {
            L.SetLanguage("en");
            Assert.False(L.IsChinese);
            _ = before;
        }
    }
}

[CollectionDefinition("AirTossLocalizationSwitch", DisableParallelization = true)]
public sealed class LocalizationSwitchCollectionDefinition
{
}
