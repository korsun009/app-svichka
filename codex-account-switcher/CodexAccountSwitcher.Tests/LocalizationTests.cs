using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

public sealed class LocalizationTests
{
    [Theory]
    [InlineData("ru", AppLanguage.Russian)]
    [InlineData("en", AppLanguage.English)]
    [InlineData("zh", AppLanguage.Chinese)]
    [InlineData("unknown", AppLanguage.Russian)]
    public void FromStorageNormalizesLanguageCodes(string value, AppLanguage expected)
    {
        Assert.Equal(expected, Localizer.FromStorage(value));
    }

    [Theory]
    [InlineData(AppLanguage.Russian, "Аккаунты Codex")]
    [InlineData(AppLanguage.English, "Codex Accounts")]
    [InlineData(AppLanguage.Chinese, "Codex 账号")]
    public void LocalizesTheAppSubtitleAndKeepsTheProductName(AppLanguage language, string subtitle)
    {
        Assert.Equal("Svichka", Localizer.Get(language, "app.title"));
        Assert.Equal(subtitle, Localizer.Get(language, "app.subtitle"));
        Assert.Contains("Svichka", Localizer.Get(language, "instructions.header"));
    }

    [Fact]
    public void LocalizerFallsBackToRussianForUnknownKeys()
    {
        Assert.Equal("missing.key", Localizer.Get(AppLanguage.English, "missing.key"));
    }
}
