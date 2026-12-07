using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public sealed record BankedReset(DateTimeOffset? GrantedAt, DateTimeOffset? ExpiresAt);
public sealed record BankedResets(int AvailableCount, IReadOnlyList<BankedReset>? Credits)
{
    // One refresh may straddle redemption or expiry. Keep authoritative grant dates only in this observation.
    [System.Text.Json.Serialization.JsonIgnore]
    internal DateTimeOffset[] ObservedGrants { get; init; } = [];
}

public sealed partial class CodexUsageService
{
    private static readonly Uri CreditsEndpoint = new("https://chatgpt.com/backend-api/wham/rate-limit-reset-credits");

    private async Task<BankedResets?> ReadBankedResetsAsync(JsonElement usage, AuthReadResult auth, bool trackGrants, CancellationToken token)
    {
        var available = -1;
        if (usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("rate_limit_reset_credits", out var summary) &&
            TryCount(summary, out var countFromUsage)) available = countFromUsage;
        if (available == 0 && !trackGrants) return new(0, []);
        BankedResets? Summary() => available < 0 ? null : new(available, null);

        // Detail lookup is read-only. Keep the independent usage summary on denial or schema drift.
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, CreditsEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
            request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", auth.AccountId);
            using var response = await _httpClient.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return Summary();
            using var details = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            var root = details.RootElement;
            if (!TryCount(root, out var count) || !root.TryGetProperty("credits", out var list) ||
                list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 2000) return Summary();
            var credits = list.EnumerateArray().Where(item => GetString(item, "status") == "available")
                .Select(item => new BankedReset(CreditTime(item, "granted_at"), CreditTime(item, "expires_at"))).ToArray();
            return new(count, credits) { ObservedGrants = list.EnumerateArray()
                .Select(item => CreditTime(item, "granted_at")).OfType<DateTimeOffset>().ToArray() };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return Summary();
        }
    }

    private static bool TryCount(JsonElement element, out int count)
    {
        count = 0;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty("available_count", out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out count) && count >= 0;
    }

    private static DateTimeOffset? CreditTime(JsonElement item, string field)
    {
        var s = GetString(item, field);
        if (s is null || !System.Text.RegularExpressions.Regex.IsMatch(s, @"(Z|[+-]\d\d:\d\d)$")) return null;
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant)
            ? instant.ToUniversalTime() : null;
    }
}

