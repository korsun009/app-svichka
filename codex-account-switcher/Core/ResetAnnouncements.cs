using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CodexAccountSwitcher.Core;

internal sealed record ResetText(string Text, string? Href = null);
internal sealed record ResetAnnouncement(string Id, string ScheduledUtc, string Probability, string Kind,
    Dictionary<string, ResetText[]> Messages, string Execution, string Placement)
{
    internal DateTimeOffset StartsAt => DateTimeOffset.Parse(ScheduledUtc, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
internal sealed record ResetFeed(int SchemaVersion, int Revision, ResetAnnouncement[] Announcements)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 12
    };
    internal static readonly Lazy<ResetFeed> Bundled = new(() =>
    {
        using var stream = typeof(ResetFeed).Assembly.GetManifestResourceStream("codex-reset-announcements.json")!;
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    });
    private static InvalidDataException Invalid() => new("Invalid reset announcement feed.");

    internal static ResetFeed Parse(string raw)
    {
        if (Encoding.UTF8.GetByteCount(raw) > 65536) throw Invalid();
        using var document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 12 });
        CheckUniqueKeys(document.RootElement);
        var feed = document.RootElement.Deserialize<ResetFeed>(Json);
        if (feed is not { SchemaVersion: 1, Revision: > 0, Announcements.Length: <= 256 }) throw Invalid();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in feed.Announcements)
        {
            if (item?.Id is null || !Regex.IsMatch(item.Id, @"\A[a-z0-9][a-z0-9._-]{0,79}\z") || !ids.Add(item.Id) ||
                item.Kind is not ("full" or "banked" or "other") || item.Probability is not ("high" or "medium" or "low") ||
                item.Execution is not ("pending" or "reported" or "unconfirmed") || item.Placement is not ("current" or "history") ||
                !ValidSchedule(item.ScheduledUtc) || item.Messages is not { Count: >= 3 and <= 48 } ||
                !new[] { "ru", "en", "zh" }.All(item.Messages.ContainsKey)) throw Invalid();
            foreach (var (language, blocks) in item.Messages)
            {
                if (!Regex.IsMatch(language, @"\A[a-z]{2,3}(-[a-zA-Z0-9]{2,8})*\z") ||
                    blocks is not { Length: > 0 and <= 64 }) throw Invalid();
                foreach (var block in blocks)
                {
                    if (block?.Text is not { Length: > 0 and <= 2048 } || block.Text.Any(c => char.IsControl(c) && c != '\n') ||
                        block.Href is not null && !SafeSource(block.Href)) throw Invalid();
                }
            }
        }
        return feed;
    }

    private static void CheckUniqueKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) CheckUniqueKeys(item);
        if (element.ValueKind != JsonValueKind.Object) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name)) throw Invalid();
            CheckUniqueKeys(property.Value);
        }
    }

    private static bool ValidSchedule(string? value) => value is { Length: >= 10 } &&
        !value.StartsWith("9999", StringComparison.Ordinal) && (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
        DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _));

    internal static bool SafeSource(string value) =>
        value.Length <= 2048 && value.StartsWith("https://", StringComparison.Ordinal) &&
        !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\') &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.HostNameType == UriHostNameType.Dns && uri.Host.Contains('.') &&
        !uri.IsLoopback && !uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) &&
        !uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
}

internal sealed record ResetAccount(string Name, string DisplayName, string State, DateTimeOffset? ObservedAt);
internal sealed record ResetCard(ResetAnnouncement Announcement, ResetAccount[] Accounts, DateTimeOffset? ArchivedAt, bool Forced);
internal sealed record ResetBoard(ResetCard[] Current, ResetCard[] History);
internal sealed record ResetSample(string Name, string DisplayName, bool HasCredential, CodexUsageResult? Previous, CodexUsageResult? Latest);
internal sealed record ResetAccountEvidence(ResetAccount Account, string? Fingerprint);
internal sealed record ResetRecord(ResetAnnouncement Announcement, ResetAccountEvidence[] Accounts, DateTimeOffset? ArchivedAt = null, bool Forced = false)
{
    internal ResetCard Card => new(Announcement, Accounts.Select(a => a.Account).ToArray(), ArchivedAt, Forced);
}

internal static class ResetEvidence
{
    internal static ResetAccountEvidence Evaluate(ResetAnnouncement item, ResetSample sample, ResetAccountEvidence? saved,
        bool overlaps)
    {
        var current = sample.Latest;
        var identity = current?.AccountFingerprint ?? sample.Previous?.AccountFingerprint;
        var prior = saved?.Fingerprint != null && identity != null && saved.Fingerprint != identity ? null : saved;
        ResetAccountEvidence State(string state, DateTimeOffset? when = null) =>
            new(new(sample.Name, sample.DisplayName, state, when), identity ?? prior?.Fingerprint);

        if (!sample.HasCredential) return State("ineligible");
        if (current is not { Success: true, FetchedAt: { } at })
            return prior?.Account.State == "received" && identity == prior.Fingerprint
                ? State("received", prior.Account.ObservedAt) : State("unavailable");
        if (prior?.Account.State == "received") return State("received", prior.Account.ObservedAt);
        bool eligible = item.Kind switch
        {
            "banked" => current.Banked is not null,
            "full" => current.Weekly is not null,
            _ => current.Weekly is not null || current.FiveHour is not null || current.Banked is not null
        };
        if (!eligible) return State(prior?.Account.State is "waiting" or "unavailable" ? "unavailable" : "ineligible");

        // A public announcement has no provider correlation ID. A normal scheduled replenishment,
        // an already-full window or a grant shared by two plausible announcements cannot prove delivery.
        var start = item.StartsAt;
        if (overlaps || at < start) return State("waiting");
        if (item.Kind == "banked" && current.Banked?.Credits != null)
        {
            var grant = current.Banked.Credits.Select(x => x.GrantedAt)
                .Concat(current.Banked.ObservedGrants.Select(x => (DateTimeOffset?)x))
                .FirstOrDefault(time => time >= start && time < start.AddHours(48) && time <= at);
            if (grant is not null) return State("received", grant);
        }
        var previous = sample.Previous;
        if (item.Kind == "full" && at < start.AddHours(48) && previous?.AccountFingerprint is not null &&
            previous.AccountFingerprint == identity && previous.FetchedAt is { } before && before < at &&
            at - before <= TimeSpan.FromMinutes(30) && ResetEarly(previous.Weekly, current.Weekly, at) &&
            (previous.FiveHour is null && current.FiveHour is null || ResetEarly(previous.FiveHour, current.FiveHour, at)))
            return State("received", at);
        return State("waiting");
    }

    private static bool ResetEarly(CodexUsageWindow? before, CodexUsageWindow? after, DateTimeOffset observed) =>
        before?.PercentLeft is >= 0 and < 100 && before.ResetAt > observed && after?.PercentLeft == 100;
}

