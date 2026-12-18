using System.Net;
using System.Text.Json;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

public sealed class ResetAnnouncementTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "codex-reset-tests", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-03-07T18:00:00Z");
    private SqliteAppDatabase Database() => new(Path.Combine(_home, "test.db"));

    private static ResetAnnouncement Event(string kind = "full", string placement = "current") => new("demo",
        "2026-03-07T18:00:00Z", "medium", kind,
        new[] { "ru", "en", "zh" }.ToDictionary(k => k, k => new[] { new ResetText("OpenAI", "https://openai.com/") }),
        "reported", placement);
    private static string Feed(int revision, params ResetAnnouncement[] items) =>
        JsonSerializer.Serialize(new ResetFeed(1, ResetFeed.Bundled.Value.Revision + revision, items), ResetFeed.Json);

    private static CodexUsageResult Quota(DateTimeOffset at, double weekly, double? five = null, string identity = "account",
        DateTimeOffset? due = null) =>
        CodexUsageResult.Succeeded(five is null ? null : new(five, due ?? Start.AddHours(3)),
            new(weekly, due ?? Start.AddDays(2)), at) with { AccountFingerprint = identity };

    [Theory]
    [InlineData("2026-03-07", true)]
    [InlineData("2026-03-07T14:15:16.123Z", true)]
    [InlineData("2026-02-31", false)]
    [InlineData("2026-03-07T14:15:16", false)]
    [InlineData("2026-03-07T14:15:16+04:00", false)]
    public void StrictUtcDateOrInstant(string value, bool valid)
    {
        var feed = Feed(2, Event() with { ScheduledUtc = value });
        if (valid) Assert.Single(ResetFeed.Parse(feed).Announcements);
        else Assert.Throws<InvalidDataException>(() => ResetFeed.Parse(feed));
    }

    [Theory]
    [InlineData("javascript:alert(0)")]
    [InlineData("file:///C:/Windows")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://evil.local/")]
    [InlineData("https://evil.org\\@openai.com")]
    [InlineData("https://user:pw@example.com/")]
    public void RejectsUntrustedSourceAndRetainsLastAcceptedRevision(string url)
    {
        var db = Database();
        var original = Event();
        db.ImportResetFeed(Feed(3, original));
        original.Messages["ru"] = [new("source", url)];
        Assert.Throws<InvalidDataException>(() => db.ImportResetFeed(Feed(4, original)));
        Assert.False(db.ImportResetFeed(Feed(2)));
        Assert.Equal("https://openai.com/", db.GetResetBoard(_home).Current.Single().Announcement.Messages["ru"][0].Href);
    }

    [Fact]
    public void OnlyAllEligibleAccountsAndFeedHistoryCanFreezeTheArchive()
    {
        var db = Database();
        var item = Event();
        Assert.True(db.ImportResetFeed(Feed(3, item)));
        var prior = Quota(Start.AddMinutes(-3), 34, 30);
        var current = Quota(Start.AddMinutes(2), 100, 100);
        var first = new ResetSample("a", "One", true, prior, current);
        var second = first with { Name = "b", DisplayName = "Two", Latest = Quota(Start.AddMinutes(2), 100, 30) };
        var unavailable = new ResetSample("c", "Offline", false, null, null);
        db.ReconcileResetSamples(_home, [first, second, unavailable], Start.AddMinutes(3));
        Assert.Throws<InvalidOperationException>(() => db.ForceArchiveReset(_home, item.Id));
        db.ImportResetFeed(Feed(4, item with { Placement = "history" }));
        db.ReconcileResetSamples(_home, [first, second, unavailable], Start.AddMinutes(4));
        Assert.Equal(new[] { "received", "waiting", "ineligible" },
            Assert.Single(db.GetResetBoard(_home).Current).Accounts.Select(a => a.State));

        db.ReconcileResetSamples(_home, [first, second with { Latest = current }, unavailable], Start.AddMinutes(5));
        var archived = Assert.Single(db.GetResetBoard(_home).History);
        Assert.Empty(db.GetResetBoard(_home).Current);
        Assert.False(archived.Forced);
        db.ImportResetFeed(Feed(5, item with { ScheduledUtc = "2026-03-09", Kind = "other" }));
        db.ReconcileResetSamples(_home, [], Start.AddDays(2));
        var frozen = Assert.Single(Database().GetResetBoard(_home).History);
        Assert.Equal(archived.Announcement.ScheduledUtc, frozen.Announcement.ScheduledUtc);
        Assert.Equal(archived.ArchivedAt, frozen.ArchivedAt);
        Assert.Equal(archived.Accounts, frozen.Accounts);
        Assert.Single(db.GetResetBoard(_home + "-another").Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullSnapshotRemovesRevokedObservationsAndArchivesAcrossHomes(bool upgradeFromFour)
    {
        var db = Database();
        var a = Event() with { Id = "a" };
        var b = Event() with { Id = "b" };
        var c = Event(placement: "history") with { Id = "c" };
        // Seed the accepted snapshot using the 4.0 Settings format.
        db.SetSetting("codex.resetFeed.v1", Feed(2, a, b, c));
        string[] homes = [_home, _home + "-other"];
        foreach (var home in homes)
            db.ReconcileResetSamples(home, [new("profile", "Fixture", true, null, Quota(Start, 42))], Start);
        Assert.True(db.ForceArchiveReset(_home, "c"));
        Assert.Single(db.GetResetBoard(_home).History);
        Assert.False(db.ImportResetFeed(Feed(2)));
        Assert.False(db.ImportResetFeed(Feed(1)));
        Assert.ThrowsAny<Exception>(() => db.ImportResetFeed("{"));
        Assert.Equal(3, db.GetResetBoard(homes[1]).Current.Length);
        if (upgradeFromFour)
        {
            db.SetSetting("codex.resetFeed.v1", Feed(3, b));
            db = Database(); // No later feed or network access on startup.
        }
        else Assert.True(db.ImportResetFeed(Feed(3, b)));
        foreach (var home in homes)
        {
            var board = db.GetResetBoard(home);
            Assert.Empty(board.History);
            var active = Assert.Single(board.Current);
            Assert.Equal("b", active.Announcement.Id);
            Assert.Single(active.Accounts);
        }
        foreach (var home in homes)
        {
            var raw = db.GetSetting("codex.resetLedger.v1:" + Path.GetFullPath(home).ToUpperInvariant());
            using var ledger = JsonDocument.Parse(raw!);
            Assert.Equal("b", Assert.Single(ledger.RootElement.EnumerateObject()).Name);
        }
        Assert.True(db.ImportResetFeed(Feed(4, a, b, c)));
        foreach (var home in homes)
            Assert.All(db.GetResetBoard(home).Current.Where(row => row.Announcement.Id != "b"),
                row => Assert.Empty(row.Accounts));
        Assert.True(db.ImportResetFeed(Feed(5)));
        foreach (var home in homes) Assert.Empty(Database().GetResetBoard(home).Current);
    }

    [Fact]
    public void BundledEmptyCatalogAloneCannotDeleteLegacyRecords()
    {
        var db = Database();
        var key = "codex.resetLedger.v1:" + Path.GetFullPath(_home).ToUpperInvariant();
        var raw = JsonSerializer.Serialize(new Dictionary<string, ResetRecord> { ["demo"] = new(Event(), []) }, ResetFeed.Json);
        db.SetSetting(key, raw);
        Assert.Equal(raw, Database().GetSetting(key));
        db.SetSetting("codex.unrelated", raw);
        db.ImportResetFeed(Feed(2));
        Assert.Equal("{}", db.GetSetting(key));
        Assert.Equal(raw, db.GetSetting("codex.unrelated"));
    }

    [Fact]
    public async Task ReconciliationCannotRestoreAnEventRevokedByAConcurrentImport()
    {
        var db = Database();
        db.ImportResetFeed(Feed(2, Event()));
        using var start = new ManualResetEventSlim(false);
        var poll = Task.Run(() =>
        {
            start.Wait();
            for (var i = 0; i < 10; i++) db.ReconcileResetSamples(_home, [], Start);
        });
        var revoke = Task.Run(() => { start.Wait(); db.ImportResetFeed(Feed(3)); });
        start.Set();
        await Task.WhenAll(poll, revoke);
        Assert.Empty(Database().GetResetBoard(_home).Current);
    }

    [Fact]
    public void FailedCleanupLeavesEntirePreviousRevisionIntact()
    {
        var db = Database();
        db.ImportResetFeed(Feed(2, Event(placement: "history")));
        db.ForceArchiveReset(_home, "demo");
        db.SetSetting("codex.resetLedger.v1:broken", "{");
        Assert.Throws<JsonException>(() => db.ImportResetFeed(Feed(3)));
        Assert.Single(db.GetResetBoard(_home).History);
        Assert.Equal(ResetFeed.Bundled.Value.Revision + 2, ResetFeed.Parse(db.GetSetting("codex.resetFeed.v1")!).Revision);
    }

    [Fact]
    public void CannotAutoArchiveForZeroEligibleOrMistakeAnOrdinaryRecoveryForAReset()
    {
        var db = Database();
        db.ImportResetFeed(Feed(2, Event(placement: "history")));
        db.ReconcileResetSamples(_home, [], Start);
        Assert.Empty(db.GetResetBoard(_home).History);
        var old = Quota(Start.AddMinutes(-4), 35, due: Start.AddMinutes(-1));
        var sample = new ResetSample("a", "One", true, old, Quota(Start.AddMinutes(1), 100));
        db.ReconcileResetSamples(_home, [sample], Start.AddMinutes(2));
        Assert.Equal("waiting", db.GetResetBoard(_home).Current.Single().Accounts.Single().State);
        Assert.True(db.ForceArchiveReset(_home, "demo"));
        Assert.True(db.ForceArchiveReset(_home, "demo"));
        Assert.True(db.GetResetBoard(_home).History.Single().Forced);
    }

    [Fact]
    public void BankedGrantRequiresAuthoritativeGrantTimeAndUnambiguousPeriod()
    {
        var a = Event("banked");
        var quota = Quota(Start.AddMinutes(5), 45);
        ResetSample Profile(params DateTimeOffset?[] times) => new("a", "One", true, null,
            quota with { Banked = new(times.Length, times.Select(x => new BankedReset(x, null)).ToArray()) });
        Assert.Equal("waiting", ResetEvidence.Evaluate(a, Profile(Start.AddDays(-1), null), null, false).Account.State);
        Assert.Equal("waiting", ResetEvidence.Evaluate(a, Profile(Start.AddMinutes(1)), null, true).Account.State);
        var seen = ResetEvidence.Evaluate(a, Profile(Start.AddMinutes(1)), null, false);
        Assert.Equal("received", seen.Account.State);
        Assert.Equal(Start.AddMinutes(1), seen.Account.ObservedAt);
        var replacement = Profile() with { Latest = quota with { Banked = new(0, []), AccountFingerprint = "different" } };
        Assert.Equal("waiting", ResetEvidence.Evaluate(a, replacement, seen, false).Account.State);
    }

    [Fact]
    public void AGrantRedeemedBetweenPollsCanProveReceiptEvenWithZeroAvailable()
    {
        var quota = Quota(Start.AddMinutes(5), 45) with { Banked = new BankedResets(0, []) { ObservedGrants = [Start] } };
        var evidence = ResetEvidence.Evaluate(Event("banked"), new("a", "One", true, null, quota), null, false);
        Assert.Equal("received", evidence.Account.State);
        Assert.Equal(Start, evidence.Account.ObservedAt);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BankedDetailsAreReadOnlyAndDatesNeverInferred(bool summary, bool details)
    {
        var handler = new CreditHandler(summary, details);
        using var http = new HttpClient(handler);
        var result = await new CodexUsageService(http).FetchAsync(
            """{"tokens":{"access_token":"fixture","account_id":"fixture"}}"""u8.ToArray(), CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal(new[] { "usage", "rate-limit-reset-credits" }, handler.Paths);
        Assert.Equal(1, result.Banked!.AvailableCount);
        if (!details) Assert.Null(result.Banked.Credits);
        else
        {
            var credit = Assert.Single(result.Banked.Credits!);
            Assert.Equal(Start, credit.GrantedAt);
            Assert.Null(credit.ExpiresAt);
        }
    }

    private sealed class CreditHandler(bool summary, bool details) : HttpMessageHandler
    {
        public readonly List<string> Paths = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            var path = req.RequestUri!.Segments.Last();
            Paths.Add(path);
            if (path == "usage") return Reply(summary
                ? """{"plan_type":"plus","rate_limit_reset_credits":{"available_count":1}}"""
                : """{"plan_type":"plus"}""");
            return details ? Reply("""{"available_count":1,"credits":[{"status":"available","granted_at":"2026-03-07T18:00:00Z","expires_at":null},{"status":"redeemed","granted_at":"2026-01-01T00:00:00Z"}]}""")
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }
        private static Task<HttpResponseMessage> Reply(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_home)) Directory.Delete(_home, recursive: true);
    }
}

