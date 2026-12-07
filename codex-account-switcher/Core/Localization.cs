using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public enum AppLanguage
{
    Russian,
    English,
    Chinese,
}

public sealed record LanguageOption(AppLanguage Language, string DisplayName);

public static class Localizer
{
    internal const string AppName = "Svichka";

    private static readonly IReadOnlyDictionary<string, string> Russian = Load("ru");
    private static readonly IReadOnlyDictionary<string, string> English = Load("en");
    private static readonly IReadOnlyDictionary<string, string> Chinese = Load("zh");

    public static IReadOnlyList<LanguageOption> Options { get; } =
    [
        new(AppLanguage.Russian, Russian["languageName"]),
        new(AppLanguage.English, English["languageName"]),
        new(AppLanguage.Chinese, Chinese["languageName"]),
    ];

    public static AppLanguage FromStorage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return AppLanguage.Russian;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "ru" or "russian" or "русский" => AppLanguage.Russian,
            "en" or "english" => AppLanguage.English,
            "zh" or "chinese" or "中文" => AppLanguage.Chinese,
            _ when Enum.TryParse<AppLanguage>(value, ignoreCase: true, out var parsed) => parsed,
            _ => AppLanguage.Russian,
        };
    }

    public static string ToStorage(AppLanguage language)
    {
        return language switch
        {
            AppLanguage.English => "en",
            AppLanguage.Chinese => "zh",
            _ => "ru",
        };
    }

    public static string Get(AppLanguage language, string key)
    {
        var dictionary = language switch
        {
            AppLanguage.English => English,
            AppLanguage.Chinese => Chinese,
            _ => Russian,
        };

        if (dictionary.TryGetValue(key, out var value))
        {
            return value;
        }

        return Russian.TryGetValue(key, out var fallback) ? fallback : key;
    }

    public static string Format(AppLanguage language, string key, params object?[] args)
    {
        return string.Format(Get(language, key), args);
    }

    private static IReadOnlyDictionary<string, string> Load(string code)
    {
        using var stream = typeof(Localizer).Assembly.GetManifestResourceStream($"svichka-locale-{code}.json")
            ?? throw new InvalidOperationException($"Missing locale resource: {code}");
        using var document = JsonDocument.Parse(stream);
        var strings = document.RootElement.GetProperty("legacy").EnumerateObject().ToDictionary(
            item => item.Name,
            item => item.Value.GetString()!.Replace("{{appName}}", AppName, StringComparison.Ordinal),
            StringComparer.Ordinal);
        strings.Add("languageName", document.RootElement.GetProperty("languages").GetProperty(code).GetString()!);
        return strings;
    }
}
