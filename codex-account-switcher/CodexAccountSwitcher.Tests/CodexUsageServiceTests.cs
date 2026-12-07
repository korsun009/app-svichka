using System.Net;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

public sealed class CodexUsageServiceTests : IDisposable
{
    private readonly string _root;
    private readonly string _authPath;

    public CodexUsageServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "codex-usage-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _authPath = Path.Combine(_root, "auth.json");
        File.WriteAllText(_authPath, """{"tokens":{"access_token":"fake-access-token","account_id":"fake-account"}}""");
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(100, 0)]
    public async Task MonthlyWindowSurvivesCacheAndKeepsBankedCountSeparate(int used, int banked)
    {
        var snapshot = await FetchAsync($$$"""
            {"plan_type":"free","rate_limit":{"primary_window":{"used_percent":{{{used}}},"limit_window_seconds":2592000,
            "reset_at":1799183460},"secondary_window":null},"rate_limit_reset_credits":{"available_count":{{{banked}}}}}
            """);
        Assert.True(snapshot.Success);
        var db = new SqliteAppDatabase(Path.Combine(_root, "limits.db"));
        db.SaveLimits(_root, "free", "credential", snapshot);
        db.SaveLimits(_root, "free", "credential", CodexUsageResult.Failed("fixture"), retainPrior: true);
        var cached = db.ReadLimits(_root)["free"];
        Assert.NotNull(cached.Monthly);
        Assert.Equal(100 - used, cached.Monthly.PercentLeft);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1799183460), cached.Monthly.ResetAt);
        Assert.Equal(banked, cached.Banked?.AvailableCount);
        Assert.Null(cached.FiveHour);
        Assert.Null(cached.Weekly);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task UnknownDurationRemainsDistinguishableFromAnEmptyWindow(int banked)
    {
        var snapshot = await FetchAsync($$$"""
            {"plan_type":"free","rate_limit":{"primary_window":{"used_percent":33,"limit_window_seconds":86400}},
            "rate_limit_reset_credits":{"available_count":{{{banked}}}}}
            """);
        Assert.True(snapshot.Success);
        Assert.True(snapshot.HasUnrecognizedWindows);
        Assert.Equal(banked, snapshot.Banked?.AvailableCount);
    }

    [Fact]
    public async Task LegacyRootWindowsDoNotImportReviewQuotas()
    {
        var result = await FetchAsync("""
            {"plan_type":"free","primary_window":null,"secondary_window":null,
            "code_review_rate_limit":{"primary_window":{"used_percent":17,"limit_window_seconds":2592000}}}
            """);
        Assert.True(result.Success);
        Assert.Null(result.Monthly);
        Assert.False(result.HasUnrecognizedWindows);
    }

    [Theory]
    [InlineData("""{"limit_name":"bimonthly","used_percent":17}""")]
    [InlineData("""{"used_percent":17,"reset_at":1799183460}""")]
    [InlineData("""{"used_percent":17,"limit_window_seconds":34560000,"limit_name":"monthly"}""")]
    public async Task UnknownPrimaryWithSeparateBankedCreditCannotMasqueradeAsEmptyOrMonthly(string primary)
    {
        var result = await FetchAsync($$$"""
            {"plan_type":"free","rate_limit":{"primary_window":{{{primary}}},"secondary_window":null},
            "rate_limit_reset_credits":{"available_count":1}}
            """);
        Assert.True(result.Success);
        Assert.Null(result.Monthly);
        Assert.True(result.HasUnrecognizedWindows);
        Assert.Equal(1, result.Banked?.AvailableCount);
    }

    [Fact]
    public void ReadsAStoredFourPointZeroSnapshotWithoutMonthlyFields()
    {
        const string old = """
            {"Success":true,"FiveHour":null,"Weekly":{"PercentLeft":62,"ResetAt":null},"FetchedAt":null,"Message":"",
            "PlanName":"Plus","Retryable":false,"Banked":null,"AccountFingerprint":null}
            """;
        var snapshot = System.Text.Json.JsonSerializer.Deserialize<CodexUsageResult>(old)!;
        Assert.Null(snapshot.Monthly);
        Assert.False(snapshot.HasUnrecognizedWindows);
        Assert.Equal(62, snapshot.Weekly?.PercentLeft);
    }

    [Fact]
    public async Task WeeklyPrimaryWindowIsNotReportedAsFiveHour()
    {
        var result = await FetchAsync("""
            {
              "rate_limit": {
                "primary_window": {
                  "used_percent": 38,
                  "limit_window_seconds": 604800,
                  "reset_at": "2026-08-12T05:00:00Z"
                },
                "secondary_window": null
              }
            }
            """);

        Assert.True(result.Success);
        Assert.Null(result.FiveHour);
        Assert.Equal(62, result.Weekly?.PercentLeft);
    }

    [Fact]
    public async Task ClassifiesWindowsByDurationInsteadOfPrimaryPosition()
    {
        var result = await FetchAsync("""
            {
              "rate_limit": {
                "primary_window": {
                  "percent_left": 73,
                  "limit_window_seconds": 18000,
                  "reset_at": 1785924000
                },
                "secondary_window": {
                  "remaining_percent": 41,
                  "limit_window_seconds": 604800,
                  "reset_at": 1786489200000
                }
              }
            }
            """);

        Assert.True(result.Success);
        Assert.Equal(73, result.FiveHour?.PercentLeft);
        Assert.Equal(41, result.Weekly?.PercentLeft);
    }

    [Fact]
    public async Task DoesNotGuessUnknownPrimaryWindow()
    {
        var result = await FetchAsync("""
            {
              "primary_window": {
                "percent_left": 91,
                "reset_at": "2026-08-05T10:00:00Z"
              }
            }
            """);

        Assert.False(result.Success);
        Assert.Null(result.FiveHour);
        Assert.Null(result.Weekly);
    }

    [Fact]
    public async Task SupportsAppServerWindowDurationMinutes()
    {
        var result = await FetchAsync("""
            {
              "rateLimits": {
                "primary": {
                  "usedPercent": 5,
                  "windowDurationMins": 300,
                  "resetsAt": "2026-08-05T12:00:00Z"
                },
                "secondary": {
                  "usedPercent": 20,
                  "windowDurationMins": 10080,
                  "resetsAt": "2026-08-12T12:00:00Z"
                }
              }
            }
            """);

        Assert.True(result.Success);
        Assert.Equal(95, result.FiveHour?.PercentLeft);
        Assert.Equal(80, result.Weekly?.PercentLeft);
    }

    [Fact]
    public async Task MainQuotaWinsOverAdditionalModelQuotas()
    {
        var result = await FetchAsync("""
            {
              "additional_rate_limits": [{"rate_limit": {"primary_window":
                {"used_percent": 99, "limit_window_seconds": 18000, "reset_at": 1785924000}}}],
              "rate_limit": {"primary_window": {"used_percent": 36, "limit_window_seconds": 18000}}
            }
            """);
        Assert.Equal(64, result.FiveHour?.PercentLeft);
    }

    [Fact]
    public async Task InvalidResetAndNonFinitePercentageDoNotDestroyOtherWindows()
    {
        var result = await FetchAsync("""
            {"rate_limit":{
              "primary_window":{"used_percent":"NaN","limit_window_seconds":18000,"reset_at":9223372036854775807},
              "secondary_window":{"used_percent":17,"limit_window_seconds":604800,"reset_at":"1785924000"}
            }}
            """);
        Assert.True(result.Success);
        Assert.NotNull(result.FiveHour);
        Assert.Null(result.FiveHour.PercentLeft);
        Assert.Null(result.FiveHour.ResetAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1785924000), result.Weekly?.ResetAt);
    }

    [Fact]
    public async Task PreservesAnExhaustedWindowAndAWindowWithoutMetadata()
    {
        var result = await FetchAsync("""
            {"plan_type":"pro","rate_limit":{
              "primary_window":{"used_percent":100,"limit_window_seconds":604800},
              "secondary_window":{"limit_window_seconds":18000}
            }}
            """);

        Assert.True(result.Success);
        Assert.Equal(0, result.Weekly?.PercentLeft);
        Assert.Null(result.Weekly!.ResetAt);
        Assert.Equal(new CodexUsageWindow(null, null), result.FiveHour);
    }

    [Theory]
    [InlineData("prolite", "Pro 100")]
    [InlineData("promax", "Pro 500")]
    [InlineData("pro", "Pro 200")]
    [InlineData("team", "Business")]
    [InlineData("self_serve_business_usage_based", "Business")]
    [InlineData("self_serve_business_prolite", "Business Premium")]
    [InlineData("business", "Enterprise")]
    [InlineData("enterprise_cbp_automation", "Enterprise (Automation)")]
    [InlineData("sci", "Academic Researchers")]
    [InlineData("sci_plus", "Academic Researchers Plus")]
    [InlineData("plus", "Plus")]
    [InlineData("education", "Edu")]
    [InlineData("edu", "Edu")]
    [InlineData("edu_plus", "Edu Plus")]
    [InlineData("edu_pro", "Edu Pro")]
    [InlineData("business_premium", null)]
    [InlineData("unrecognised", null)]
    [InlineData(null, null)]
    public async Task PlanNameComesFromAnExplicitRecognisedMainPlan(string? code, string? expected)
    {
        var result = await FetchAsync(System.Text.Json.JsonSerializer.Serialize(new
        {
            plan_type = code,
            rate_limit = new { primary_window = (object?)null, secondary_window = (object?)null },
            additional_rate_limits = new[] { new { plan_type = "prolite" } }
        }));

        Assert.True(result.Success);
        Assert.Equal(expected, result.PlanName);
    }

    [Theory]
    [InlineData("""{"plan_type":"prolite"}""")]
    [InlineData("""{"plan_type":"prolite","rate_limit":null}""")]
    [InlineData("""{"plan_type":"prolite","rate_limit":{"allowed":true,"limit_reached":false}}""")]
    [InlineData("""{"plan_type":"prolite","rate_limit":{"allowed":false,"limit_reached":true,"secondary_window":null}}""")]
    [InlineData("""{"plan_type":"prolite","code_review_rate_limit":{"weekly":{"used_percent":10}}}""")]
    public async Task ConfirmedPlanWithoutMainWindowsClearsOldWindows(string payload)
    {
        var database = new SqliteAppDatabase(Path.Combine(_root, "switcher.db"));
        var prior = CodexUsageResult.Succeeded(null, new CodexUsageWindow(73, null), DateTimeOffset.UtcNow);
        database.SaveLimits(_root, "profile", "credential", prior);
        var result = await FetchAsync(payload);
        database.SaveLimits(_root, "profile", "credential", result, result.Retryable);

        var stored = Assert.Single(database.ReadLimits(_root)).Value;
        Assert.True(stored.Success);
        Assert.Equal("Pro 100", stored.PlanName);
        Assert.NotNull(stored.FetchedAt);
        Assert.Null(stored.FiveHour);
        Assert.Null(stored.Weekly);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"plan_type":"","rate_limit":null}""")]
    [InlineData("""{"plan_type":"prolite","rate_limit":42}""")]
    [InlineData("""{"plan_type":"prolite","rate_limit":{"unexpected":42}}""")]
    [InlineData("""{"plan_type":"prolite","rate_limit":{"allowed":true,"limit_reached":false,"primary_window":{}}}""")]
    public async Task MalformedPayloadPreservesLastGoodSnapshot(string payload)
    {
        var database = new SqliteAppDatabase(Path.Combine(_root, "switcher.db"));
        var prior = CodexUsageResult.Succeeded(null, new CodexUsageWindow(73, null), DateTimeOffset.UtcNow)
            with { PlanName = "Plus" };
        database.SaveLimits(_root, "profile", "credential", prior);
        var failed = await FetchAsync(payload);
        database.SaveLimits(_root, "profile", "credential", failed, failed.Retryable);

        var stored = Assert.Single(database.ReadLimits(_root)).Value;
        Assert.False(stored.Success);
        Assert.True(stored.Retryable);
        Assert.Equal(prior.PlanName, stored.PlanName);
        Assert.Equal(prior.FetchedAt, stored.FetchedAt);
        Assert.Equal(prior.Weekly, stored.Weekly);
    }

    [Fact]
    public async Task UnknownPlanWithoutLimitsReplacesPriorPaidPlan()
    {
        var database = new SqliteAppDatabase(Path.Combine(_root, "switcher.db"));
        var prior = CodexUsageResult.Succeeded(null, null, DateTimeOffset.UtcNow) with { PlanName = "Pro 100" };
        database.SaveLimits(_root, "profile", "credential", prior);
        var result = await FetchAsync("""{"plan_type":"future-tier","rate_limit":null}""");
        database.SaveLimits(_root, "profile", "credential", result, result.Retryable);
        var stored = Assert.Single(database.ReadLimits(_root)).Value;
        Assert.True(stored.Success);
        Assert.Null(stored.PlanName);
    }

    [Fact]
    public async Task ExplicitlyAbsentWindowsAreAValidResponse()
    {
        var result = await FetchAsync("""
            {"rate_limit":{"primary_window":null,"secondary_window":null}}
            """);

        Assert.True(result.Success);
        Assert.NotNull(result.FetchedAt);
        Assert.Null(result.FiveHour);
        Assert.Null(result.Weekly);
    }

    [Fact]
    public async Task AdditionalModelLimitsDoNotActAsMissingMainLimits()
    {
        var result = await FetchAsync("""
            {"rate_limit": null, "additional_rate_limits":[{"rate_limit":{"primary_window":
              {"used_percent":7,"limit_window_seconds":18000}}}]}
            """);

        Assert.False(result.Success);
        Assert.True(result.Retryable);
        Assert.Null(result.FiveHour);
    }

    [Fact]
    public async Task UnrecognisedSuccessfulResponsesAllowKeepingSameProfileCache()
    {
        var result = await FetchAsync("""{"rate_limit":{"unexpected":42}}""");

        Assert.False(result.Success);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task ConfirmedWeeklyOnlyResponseReplacesTheOldFiveHourCache()
    {
        var database = new SqliteAppDatabase(Path.Combine(_root, "switcher.db"));
        var expired = DateTimeOffset.UtcNow.AddDays(-1);
        database.SaveLimits(_root, "first", "credential",
            CodexUsageResult.Succeeded(new CodexUsageWindow(90, expired), new CodexUsageWindow(45, expired), expired));
        database.SaveLimits(_root, "other", "other credential",
            CodexUsageResult.Succeeded(new CodexUsageWindow(31, expired), null, expired));

        var updated = await FetchAsync("""
            {"rate_limit":{"primary_window":{"used_percent":38,"limit_window_seconds":604800},"secondary_window":null}}
            """);
        database.SaveLimits(_root, "first", "credential", updated, retainPrior: true);
        var transient = await FetchAsync("""{"rate_limit":{"unexpected":true}}""");
        database.SaveLimits(_root, "first", "credential", transient, retainPrior: transient.Retryable);

        var cached = database.ReadLimits(_root);
        Assert.False(cached["first"].Success);
        Assert.Null(cached["first"].FiveHour);
        Assert.Equal(62, cached["first"].Weekly?.PercentLeft);
        Assert.Equal(updated.FetchedAt, cached["first"].FetchedAt);
        Assert.Equal(31, cached["other"].FiveHour?.PercentLeft);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task<CodexUsageResult> FetchAsync(string responseJson)
    {
        using var client = new HttpClient(new StaticHandler(responseJson));
        return await new CodexUsageService(client).FetchAsync(_authPath, CancellationToken.None);
    }

    private sealed class StaticHandler(string responseJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson)
            });
        }
    }
}
