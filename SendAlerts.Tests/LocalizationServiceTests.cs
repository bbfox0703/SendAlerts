using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using SendAlerts.Resources;
using SendAlerts.Services;

namespace SendAlerts.Tests;

[Collection(GlobalStateCollection.Name)]
public sealed class LocalizationServiceTests : IDisposable
{
    private readonly LocalizationService _service = LocalizationService.Instance;
    private readonly CultureInfo _originalCulture = CultureInfo.CurrentCulture;
    private readonly CultureInfo _originalUiCulture = CultureInfo.CurrentUICulture;
    private readonly CultureInfo _originalServiceCulture = LocalizationService.Instance.CurrentCulture;

    public void Dispose()
    {
        _service.SetCulture(_originalServiceCulture);
        CultureInfo.CurrentCulture = _originalCulture;
        CultureInfo.CurrentUICulture = _originalUiCulture;
    }

    /// <summary>
    /// The strings of exactly one resx file, without fallback to English
    /// </summary>
    private static Dictionary<string, string> ReadStrings(CultureInfo culture)
    {
        var resources = Strings.ResourceManager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
        Assert.NotNull(resources);
        return resources.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
    }

    private static string Placeholders(string value)
        => string.Join(" ", Regex.Matches(value, @"\{\d+[^}]*\}").Select(m => m.Value).Distinct().Order(StringComparer.Ordinal));

    [Theory]
    [InlineData("zh-TW", "zh-TW")]
    [InlineData("zh-Hant", "zh-TW")]
    [InlineData("zh-CN", "en")]
    [InlineData("ja-JP", "ja")]
    [InlineData("en-GB", "en")]
    [InlineData("fr-FR", "en")]
    public void Initialize_Auto_ResolvesSystemLanguage(string systemLanguage, string expected)
    {
        foreach (var setting in new[] { null, "", "auto" })
        {
            CultureInfo.CurrentUICulture = new CultureInfo(systemLanguage);

            _service.Initialize(setting);

            Assert.Equal(expected, _service.CurrentLanguageCode);
        }
    }

    [Fact]
    public void Initialize_InvalidLanguage_UsesSystemLanguage()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("ja-JP");

        _service.Initialize("not a language!");

        Assert.Equal("ja", _service.CurrentLanguageCode);
    }

    [Theory]
    [InlineData("en", "Settings")]
    [InlineData("zh-TW", "設定")]
    [InlineData("ja", "設定")]
    [InlineData("fr", "Settings")] // Not translated: falls back to English
    public void Initialize_ExplicitLanguage_OverridesSystemLanguage(string setting, string expectedTitle)
    {
        CultureInfo.CurrentUICulture = new CultureInfo(setting == "ja" ? "en-US" : "ja-JP");

        _service.Initialize(setting);

        Assert.Equal(setting, _service.CurrentLanguageCode);
        Assert.Equal(setting, CultureInfo.CurrentUICulture.Name);
        Assert.Equal(expectedTitle, _service["Settings_Title"]);
    }

    [Fact]
    public void SetCulture_NotifiesAllBindings()
    {
        var names = new List<string?>();
        void Handler(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => names.Add(e.PropertyName);
        _service.PropertyChanged += Handler;
        try
        {
            _service.SetCulture(new CultureInfo("ja"));
        }
        finally
        {
            _service.PropertyChanged -= Handler;
        }

        Assert.Null(Assert.Single(names)); // null = every property changed
    }

    [Fact]
    public void GetString_UnknownKey_ReturnsKey()
    {
        Assert.Equal("No_Such_Key", _service.GetString("No_Such_Key"));
    }

    [Fact]
    public void GetString_WithArguments_FillsPlaceholders()
    {
        _service.Initialize("en");

        Assert.Equal("Loaded 3 items", _service.GetString("Msg_Loaded", 3));
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("zh-TW")]
    public void Resources_Translation_MatchesEnglish(string language)
    {
        var english = ReadStrings(CultureInfo.InvariantCulture);
        var translated = ReadStrings(new CultureInfo(language));

        Assert.NotEmpty(english);
        Assert.Equal(english.Keys.Order(StringComparer.Ordinal), translated.Keys.Order(StringComparer.Ordinal));
        Assert.Empty(english
            .Where(e => Placeholders(e.Value) != Placeholders(translated[e.Key]))
            .Select(e => $"{e.Key}: '{e.Value}' / '{translated[e.Key]}'"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ja")]
    [InlineData("zh-TW")]
    public void Resources_NoValueIsEmpty(string language)
    {
        Assert.Empty(ReadStrings(new CultureInfo(language)).Where(e => string.IsNullOrWhiteSpace(e.Value)).Select(e => e.Key));
    }

    [Fact]
    public void SupportedLanguages_EachHasResources()
    {
        foreach (var code in LocalizationService.SupportedLanguages.Select(l => l.Code).Where(c => c is not ("auto" or "en")))
            Assert.NotEmpty(ReadStrings(new CultureInfo(code)));
    }
}
