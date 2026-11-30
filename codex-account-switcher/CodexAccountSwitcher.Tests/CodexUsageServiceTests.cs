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
