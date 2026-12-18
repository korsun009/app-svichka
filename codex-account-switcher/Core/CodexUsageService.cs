using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public sealed partial class CodexUsageService
{
    private static readonly Uri UsageEndpoint = new("https://chatgpt.com/backend-api/wham/usage");
    private static readonly HttpClient DefaultClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12)
    };
    private readonly HttpClient _httpClient;

    public CodexUsageService()
        : this(DefaultClient)
    {
    }

    public CodexUsageService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<CodexUsageResult> FetchAsync(string authJsonPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(authJsonPath))
        {
            return CodexUsageResult.Failed("В выбранной папке Codex Home нет auth.json для активного входа.");
        }

        try
        {
            return await FetchAsync(await File.ReadAllBytesAsync(authJsonPath, cancellationToken), cancellationToken);
        }
        catch (IOException ex)
        {
            return CodexUsageResult.Failed($"Не удалось прочитать auth.json: {ex.Message}");
        }
    }

    public async Task<CodexUsageResult> FetchAsync(ReadOnlyMemory<byte> authDocument, CancellationToken cancellationToken, bool trackGrants = false)
    {
        var auth = ReadAuth(authDocument.Span);
        if (!auth.Success)
        {
            return CodexUsageResult.Failed(auth.ErrorMessage);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, UsageEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", auth.AccountId);
        request.Headers.UserAgent.ParseAdd("CodexAccountSwitcher/" + typeof(CodexUsageService).Assembly.GetName().Version!.ToString(2));

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return CodexUsageResult.Failed("Codex не принял текущий токен. Откройте Codex под этим профилем, дождитесь обновления входа и попробуйте снова.")
                with { LoginRequired = true, AccessTokenExpired = await UsageTokenRenewal.IsExpiredResponseAsync(response, cancellationToken) };
        }

        if (!response.IsSuccessStatusCode)
        {
            return CodexUsageResult.Failed($"Не удалось получить лимиты (HTTP {(int)response.StatusCode}).") with
            {
                Retryable = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
            };
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var planCode = GetString(document.RootElement, "plan_type");
        var windows = ParseUsageWindows(document.RootElement, !string.IsNullOrWhiteSpace(planCode));
        var banked = await ReadBankedResetsAsync(document.RootElement, auth, trackGrants, cancellationToken);
        if (windows.FiveHour is null && windows.Weekly is null && windows.Monthly is null && !windows.ValidWithoutKnownWindow && banked is null)
        {
            // A successful HTTP status can carry a changed or incomplete schema.
            // Keep the last known windows, with a warning, for the same login.
            return CodexUsageResult.Failed("Ответ usage endpoint получен, но поля лимитов Codex в нём не распознаны.")
                with { Retryable = true };
        }

        return CodexUsageResult.Succeeded(windows.FiveHour, windows.Weekly, DateTimeOffset.UtcNow)
            with { PlanName = ReadPlanName(planCode), Banked = banked, Monthly = windows.Monthly,
                HasUnrecognizedWindows = windows.HasUnrecognizedWindows,
                AccountFingerprint = Fingerprint(auth.AccountId) };
    }

    private static string Fingerprint(string accountId) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(accountId)));

    internal static string? ReadFingerprint(byte[] document)
    {
        var auth = ReadAuth(document);
        return auth.Success ? Fingerprint(auth.AccountId) : null;
    }

    // Mirrors the Codex status labels for RateLimitStatusPayload.plan_type.
    private static string? ReadPlanName(string? code) =>
        code switch
        {
            "free" => "Free",
            "go" => "Go",
            "plus" => "Plus",
            "prolite" => "Pro 100",
            "promax" => "Pro 500",
            "pro" => "Pro 200",
            "team" or "self_serve_business_usage_based" => "Business",
            "self_serve_business_prolite" => "Business Premium",
            "enterprise_cbp_automation" => "Enterprise (Automation)",
            "business" or "enterprise" or "ent26" or "enterprise_cbp_usage_based" => "Enterprise",
            "edu" or "education" => "Edu",
            "edu_plus" => "Edu Plus",
            "edu_pro" => "Edu Pro",
            "sci" => "Academic Researchers",
            "sci_plus" => "Academic Researchers Plus",
            _ => null
        };

    internal static AuthReadResult ReadAuth(ReadOnlySpan<byte> authDocument)
    {
        try
        {
            using var document = JsonDocument.Parse(authDocument.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return AuthReadResult.Failed("auth.json имеет неожиданный формат.");
            var tokens = root.TryGetProperty("tokens", out var tokenNode) ? tokenNode : root;
            var accessToken = GetString(tokens, "access_token") ?? GetString(root, "access_token");
            var accountId = GetString(tokens, "account_id") ?? GetString(root, "account_id");

            if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(accountId))
            {
                return AuthReadResult.Failed("В auth.json не найдены access_token и account_id. Проверьте, что включено file-backed хранение входа.");
            }

            return AuthReadResult.Succeeded(accessToken, accountId);
        }
        catch (JsonException)
        {
            return AuthReadResult.Failed("auth.json повреждён или имеет неожиданный формат.");
        }
    }

    private static (CodexUsageWindow? FiveHour, CodexUsageWindow? Weekly, CodexUsageWindow? Monthly,
        bool HasUnrecognizedWindows, bool ValidWithoutKnownWindow) ParseUsageWindows(JsonElement root, bool hasPlanCode)
    {
        var candidates = new List<CandidateWindow>();
        var scope = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "rate_limit", "rateLimits", "rateLimit" })
            {
                if (!root.TryGetProperty(key, out var primary))
                    continue;
                if (primary.ValueKind != JsonValueKind.Object)
                    return (null, null, null, false, hasPlanCode && primary.ValueKind == JsonValueKind.Null);
                scope = primary;
                break;
            }
        }

        // WHAM can omit the main limits while returning unrelated model or review quotas.
        // Older responses have their main windows directly at the root.
        if (scope.ValueKind == JsonValueKind.Object && scope.Equals(root))
        {
            var main = root.EnumerateObject().Where(p => p.Name is "five_hour" or "weekly" or "monthly"
                or "primary_window" or "secondary_window" or "primary" or "secondary").ToArray();
            if (main.Length == 0 && hasPlanCode) return (null, null, null, false, true);
            if (main.Length == 0) CollectCandidates(root, "", candidates);
            foreach (var member in main) CollectCandidates(member.Value, member.Name, candidates);
        }
        else CollectCandidates(scope, "", candidates);

        var fiveHour = PickWindow(candidates, UsagePeriod.FiveHour);
        var weekly = PickWindow(candidates, UsagePeriod.Weekly);
        var monthly = PickWindow(candidates, UsagePeriod.Monthly);
        var unknown = candidates.Any(c => c.Period == UsagePeriod.Unknown);
        var explicitlyAbsent = scope.ValueKind == JsonValueKind.Object &&
            (BothNull(scope, "primary_window", "secondary_window") || BothNull(scope, "primary", "secondary") ||
             (IsBoolean(scope, "allowed") && IsBoolean(scope, "limit_reached") &&
              IsAbsentOrNull(scope, "primary_window") && IsAbsentOrNull(scope, "secondary_window")));
        return (fiveHour, weekly, monthly, unknown, explicitlyAbsent || candidates.Any(c => c.DurationSeconds > 0));
    }

    private static bool IsBoolean(JsonElement scope, string key) =>
        scope.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private static bool IsAbsentOrNull(JsonElement scope, string key) =>
        !scope.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null;

    private static bool BothNull(JsonElement scope, string primary, string secondary) =>
        scope.TryGetProperty(primary, out var first) && first.ValueKind == JsonValueKind.Null &&
        scope.TryGetProperty(secondary, out var second) && second.ValueKind == JsonValueKind.Null;

    private static void CollectCandidates(JsonElement element, string path, List<CandidateWindow> candidates)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var percentLeft = GetNumber(element, "percent_left")
                    ?? GetNumber(element, "percentLeft")
                    ?? GetNumber(element, "remaining_percent")
                    ?? GetNumber(element, "remainingPercent")
                    ?? ComplementPercent(GetNumber(element, "used_percent") ?? GetNumber(element, "usedPercent"));
                var resetAt = GetResetAt(element);
                var duration = GetWindowSeconds(element);
                var label = GetString(element, "limit_name")
                    ?? GetString(element, "limitName")
                    ?? GetString(element, "label");

                if (percentLeft is not null || resetAt is not null || duration is not null || label is not null ||
                    path.EndsWith(".five_hour", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".weekly", StringComparison.OrdinalIgnoreCase) || path is "five_hour" or "weekly" or "monthly")
                {
                    candidates.Add(new CandidateWindow(path, label, percentLeft is { } percent ? Math.Clamp(percent, 0, 100) : null, resetAt, duration));
                }

                foreach (var property in element.EnumerateObject())
                {
                    // These windows belong to individual models, not to the profile's main Codex quota.
                    if (property.Name is not ("additional_rate_limits" or "additionalRateLimits" or "code_review_rate_limit" or "codeReviewRateLimit" or "rate_limit_reset_credits"))
                        CollectCandidates(property.Value, JoinPath(path, property.Name), candidates);
                }

                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    CollectCandidates(item, $"{path}[{index++}]", candidates);
                }

                break;
        }
    }

    private enum UsagePeriod { Unknown, FiveHour, Weekly, Monthly }

    private static UsagePeriod PeriodName(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "five_hour" or "five-hour" or "5_hour" or "5-hour" or "5 hours" => UsagePeriod.FiveHour,
        "weekly" or "week" => UsagePeriod.Weekly,
        "monthly" or "month" => UsagePeriod.Monthly,
        _ => UsagePeriod.Unknown
    };

    private static CodexUsageWindow? PickWindow(IEnumerable<CandidateWindow> candidates, UsagePeriod period)
    {
        var match = candidates.Where(c => c.Period == period)
            .OrderByDescending(c => c.DurationSeconds.HasValue).ThenByDescending(Completeness).FirstOrDefault();
        return match is null ? null : new CodexUsageWindow(match.PercentLeft, match.ResetAt);
    }

    private static int Completeness(CandidateWindow candidate)
    {
        return (candidate.PercentLeft is null ? 0 : 1) + (candidate.ResetAt is null ? 0 : 1);
    }

    private static string JoinPath(string path, string name)
    {
        return string.IsNullOrWhiteSpace(path) ? name : $"{path}.{name}";
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    private static double? GetNumber(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        var parsed = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var number) => (double?)number,
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => (double?)number,
            _ => null
        };
        return parsed is { } numberValue && double.IsFinite(numberValue) ? numberValue : null;
    }

    private static double? ComplementPercent(double? usedPercent)
    {
        return usedPercent is null ? null : Math.Clamp(100D - usedPercent.Value, 0D, 100D);
    }

    private static DateTimeOffset? GetResetAt(JsonElement element)
    {
        foreach (var propertyName in new[] { "reset_at", "resets_at", "next_reset_at", "reset_time", "resetAt", "resetsAt" })
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var value))
            {
                continue;
            }

            long unix = 0;
            var isUnix = value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out unix);
            if (value.ValueKind == JsonValueKind.String)
            {
                isUnix = long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out unix);
                if (!isUnix && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsed))
                    return parsed;
            }

            if (isUnix)
            {
                if (unix is > 10_000_000_000 and <= 253_402_300_799_999)
                    return DateTimeOffset.FromUnixTimeMilliseconds(unix);
                if (unix is > 0 and <= 10_000_000_000)
                    return DateTimeOffset.FromUnixTimeSeconds(unix);
            }
        }

        return null;
    }

    private static double? GetWindowSeconds(JsonElement element)
    {
        var seconds = GetNumber(element, "limit_window_seconds")
            ?? GetNumber(element, "window_duration_seconds")
            ?? GetNumber(element, "windowDurationSeconds");
        if (seconds.HasValue) return seconds;

        var minutes = GetNumber(element, "limit_window_minutes")
            ?? GetNumber(element, "window_duration_mins")
            ?? GetNumber(element, "windowDurationMins");
        return minutes * 60;
    }

    private sealed record CandidateWindow(
        string Path,
        string? Label,
        double? PercentLeft,
        DateTimeOffset? ResetAt,
        double? DurationSeconds)
    {
        public UsagePeriod Period
        {
            get
            {
                if (DurationSeconds is { } seconds)
                {
                    if (Math.Abs(seconds - TimeSpan.FromHours(5).TotalSeconds) <= 60) return UsagePeriod.FiveHour;
                    if (Math.Abs(seconds - TimeSpan.FromDays(7).TotalSeconds) <= 60) return UsagePeriod.Weekly;
                    if (Math.Abs(seconds - TimeSpan.FromDays(30).TotalSeconds) <= 60) return UsagePeriod.Monthly;
                    return UsagePeriod.Unknown;
                }
                var namedPeriod = PeriodName(Path[(Path.LastIndexOf('.') + 1)..]);
                return namedPeriod == UsagePeriod.Unknown ? PeriodName(Label) : namedPeriod;
            }
        }
    }

    internal sealed record AuthReadResult(bool Success, string AccessToken, string AccountId, string ErrorMessage)
    {
        public static AuthReadResult Succeeded(string accessToken, string accountId) => new(true, accessToken, accountId, "");

        public static AuthReadResult Failed(string message) => new(false, "", "", message);
    }
}

public sealed record CodexUsageResult(
    bool Success,
    CodexUsageWindow? FiveHour,
    CodexUsageWindow? Weekly,
    DateTimeOffset? FetchedAt,
    string Message)
{
    public CodexUsageWindow? Monthly { get; init; }
    public bool HasUnrecognizedWindows { get; init; }
    public string? PlanName { get; init; }
    public bool LoginRequired { get; init; }
    internal bool IsFresh(DateTimeOffset now) => Success && FetchedAt is { } time && time <= now &&
        now - time <= TimeSpan.FromMinutes(1);

    internal CodexUsageResult KeepLastGood(CodexUsageResult old) => this with
    {
        FiveHour = old.FiveHour, Weekly = old.Weekly, Monthly = old.Monthly,
        HasUnrecognizedWindows = old.HasUnrecognizedWindows, FetchedAt = old.FetchedAt,
        PlanName = old.PlanName, Banked = old.Banked, AccountFingerprint = old.AccountFingerprint
    };

    internal bool AccessTokenExpired { get; init; }
    public bool Retryable { get; init; }
    public BankedResets? Banked { get; init; }
    public string? AccountFingerprint { get; init; }

    public static CodexUsageResult Succeeded(CodexUsageWindow? fiveHour, CodexUsageWindow? weekly, DateTimeOffset fetchedAt)
    {
        return new CodexUsageResult(true, fiveHour, weekly, fetchedAt, "Лимиты обновлены.");
    }

    public static CodexUsageResult Failed(string message)
    {
        return new CodexUsageResult(false, null, null, null, message);
    }
}

public sealed record CodexUsageWindow(double? PercentLeft, DateTimeOffset? ResetAt);
