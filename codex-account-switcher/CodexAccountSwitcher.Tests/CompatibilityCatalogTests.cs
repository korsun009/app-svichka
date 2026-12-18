using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Tests;

public sealed class CompatibilityCatalogTests : IDisposable
{
    private static readonly JsonSerializerOptions BridgeJson = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codex-compatibility-tests", Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_root, "switcher.db");

    [Fact]
    public void SnoozeOncePerDeliveryAndExtendOnlyAfterExpiry()
    {
        var db = new SqliteAppDatabase(DatabasePath);
        db.DismissRelease("4.1.0");
        var first = DateTimeOffset.Parse(db.GetSetting("releaseRemindAfter")!);
        Assert.InRange(first - DateTimeOffset.UtcNow, TimeSpan.FromHours(23.99), TimeSpan.FromHours(24));
        db.DismissRelease("4.1.0");
        Assert.Equal("1", db.GetSetting("releaseReminderCount"));
        db.SetSetting("releaseRemindAfter", DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
        Assert.Null(db.GetDismissedRelease());
        db.DismissRelease("4.1.0");
        Assert.Equal("2", db.GetSetting("releaseReminderCount"));
        var second = DateTimeOffset.Parse(db.GetSetting("releaseRemindAfter")!);
        Assert.InRange(second - DateTimeOffset.UtcNow, TimeSpan.FromHours(47.99), TimeSpan.FromHours(48));
        db.DismissRelease("4.2.0");
        Assert.Equal("1", db.GetSetting("releaseReminderCount"));
    }

    private static string Catalog(int revision, string version, bool verified, int seconds)
    {
        object entry = verified
            ? new { version, verified, recoveryGraceSeconds = seconds, verifiedOn = "2026-11-30", verification = "docs/checks.md" }
            : new { version, verified, recoveryGraceSeconds = seconds };
        return JsonSerializer.Serialize(new { schemaVersion = 1, revision = CodexCompatibilityCatalog.Bundled.Revision + revision - 1, versions = new[] { entry } });
    }

    private static Task<DesktopBridgeResponse> Request(DesktopBridgeServer server, string command, object? payload = null)
        => server.HandleLineAsync(JsonSerializer.Serialize(new { id = "request", command, payload }), default);

    [Fact]
    public async Task NewRevisionChangesVerificationWhileAppIsOpenAndPersistsAcrossRestart()
    {
        var database = new SqliteAppDatabase(DatabasePath);
        var server = new DesktopBridgeServer(database);
        database.SaveCodexRuntime("running", "26.1120.6357.0", DateTimeOffset.UtcNow);
        Assert.True(Assert.IsType<CodexRuntimeStatus>((await Request(server, "getRuntime")).Data).Verified);
        Assert.Equal(TimeSpan.FromSeconds(30), ChatSessionService.RecoveryGrace("26.1120.6357.0", database));

        var changed = await Request(server, "importCodexCompatibility", new
        {
            catalog = Catalog(2, "26.1120.6357.0", verified: false, seconds: 2)
        });
        Assert.True(changed.Ok, changed.Error);
        var result = JsonSerializer.SerializeToElement(changed.Data, BridgeJson);
        Assert.True(result.GetProperty("changed").GetBoolean());
        Assert.Equal(CodexCompatibilityCatalog.Bundled.Revision + 1, result.GetProperty("revision").GetInt32());
        Assert.False(Assert.IsType<CodexRuntimeStatus>((await Request(server, "getRuntime")).Data).Verified);
        Assert.Equal(TimeSpan.FromSeconds(2), ChatSessionService.RecoveryGrace("26.1120.6357.0", database));
        Assert.Equal(TimeSpan.FromSeconds(30), ChatSessionService.RecoveryGrace("26.1120.6357.1", database));

        server = new DesktopBridgeServer(new SqliteAppDatabase(DatabasePath));
        Assert.False(Assert.IsType<CodexRuntimeStatus>((await Request(server, "getRuntime")).Data).Verified);
        var unchanged = await Request(server, "importCodexCompatibility", new
        {
            catalog = Catalog(2, "26.1120.6357.0", verified: true, seconds: 30)
        });
        Assert.True(unchanged.Ok, unchanged.Error);
        Assert.False(JsonSerializer.SerializeToElement(unchanged.Data, BridgeJson).GetProperty("changed").GetBoolean());
        var outdated = await Request(server, "importCodexCompatibility", new
        {
            catalog = Catalog(1, "26.1120.6357.0", verified: true, seconds: 30)
        });
        Assert.True(outdated.Ok, outdated.Error);
        Assert.Equal(CodexCompatibilityCatalog.Bundled.Revision + 1, JsonSerializer.SerializeToElement(outdated.Data, BridgeJson).GetProperty("revision").GetInt32());
        Assert.False(Assert.IsType<CodexRuntimeStatus>((await Request(server, "getRuntime")).Data).Verified);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("""{"schemaVersion":2,"revision":99,"versions":[]}""")]
    [InlineData("""{"schemaVersion":1,"revision":99,"revision":98,"versions":[]}""")]
    [InlineData("""{"schemaVersion":1,"revision":99,"versions":[]}""")]
    [InlineData("""{"schemaVersion":1,"revision":99,"versions":[{"version":"26.1120.6357","verified":false,"recoveryGraceSeconds":30}]}""")]
    [InlineData("""{"schemaVersion":1,"revision":99,"versions":[{"version":"026.1120.6357.0","verified":false,"recoveryGraceSeconds":30}]}""")]
    [InlineData("""{"schemaVersion":1,"revision":99,"versions":[{"version":"26.1120.65536.0","verified":false,"recoveryGraceSeconds":30}]}""")]
    [InlineData("""{"schemaVersion":1,"revision":99,"versions":[{"version":"26.1120.6357.0","verified":false,"recoveryGraceSeconds":15}]}""")]
    [InlineData("""{"schemaVersion":1,"revision":99,"versions":[{"version":"26.1120.6357.0","verified":true,"recoveryGraceSeconds":30}]}""")]
    [InlineData("""{"schemaVersion":1,"revision":99,"versions":[{"version":"26.1120.6357.0","verified":true,"recoveryGraceSeconds":30,"verifiedOn":"2026-02-30","verification":"docs/check.md"}]}""")]
    [InlineData("""{"schemaVersion":1,"revision":99,"versions":[{"version":"26.1120.6357.0","verified":true,"recoveryGraceSeconds":30,"verifiedOn":"2026-11-30","verification":"docs/../check.md"}]}""")]
    [InlineData("""{"schemaVersion":1,"revision":99,"versions":[{"version":"26.1120.6357.0","verified":false,"recoveryGraceSeconds":30},{"version":"26.1120.6357.0","verified":false,"recoveryGraceSeconds":2}]}""")]
    public async Task MalformedCatalogHasNoEffectOnStatusOrRevision(string catalog)
    {
        var database = new SqliteAppDatabase(DatabasePath);
        var server = new DesktopBridgeServer(database);
        database.SaveCodexRuntime("running", "26.1120.6357.0", DateTimeOffset.UtcNow);

        Assert.False((await Request(server, "importCodexCompatibility", new { catalog })).Ok);
        Assert.True(Assert.IsType<CodexRuntimeStatus>((await Request(server, "getRuntime")).Data).Verified);
        var corrected = await Request(server, "importCodexCompatibility", new
        {
            catalog = Catalog(2, "26.1120.6357.0", verified: false, seconds: 30)
        });
        Assert.True(corrected.Ok, corrected.Error);
        Assert.True(JsonSerializer.SerializeToElement(corrected.Data, BridgeJson).GetProperty("changed").GetBoolean());
    }

    [Fact]
    public async Task OversizedCatalogIsRejectedBeforeReplacingTheCurrentRevision()
    {
        var database = new SqliteAppDatabase(DatabasePath);
        var server = new DesktopBridgeServer(database);
        var catalog = Catalog(20, "26.1120.6357.0", verified: false, seconds: 30);
        var response = await Request(server, "importCodexCompatibility", new { catalog = catalog.PadRight(65_537) });
        Assert.False(response.Ok);
        Assert.True(database.IsVerifiedCodexVersion("26.1120.6357.0"));
    }

    [Fact]
    public async Task OlderRevisionInASeparateProcessCannotReplaceNewerRevision()
    {
        var original = new SqliteAppDatabase(DatabasePath);
        var firstServer = new DesktopBridgeServer(original);
        var secondServer = new DesktopBridgeServer(new SqliteAppDatabase(DatabasePath));
        original.SaveCodexRuntime("running", "26.1120.6357.0", DateTimeOffset.UtcNow);
        var results = await Task.WhenAll(
            Task.Run(() => Request(firstServer, "importCodexCompatibility", new
            {
                catalog = Catalog(3, "26.1120.6357.0", verified: false, seconds: 30)
            })),
            Task.Run(() => Request(secondServer, "importCodexCompatibility", new
            {
                catalog = Catalog(2, "26.1120.6357.0", verified: true, seconds: 30)
            })));
        Assert.All(results, response => Assert.True(response.Ok, response.Error));
        Assert.False(Assert.IsType<CodexRuntimeStatus>((await Request(secondServer, "getRuntime")).Data).Verified);
    }

    [Fact]
    public async Task RuntimeObservesNewVersionsAndOmittedRowsLoseTheirVerification()
    {
        var database = new SqliteAppDatabase(DatabasePath);
        var server = new DesktopBridgeServer(database);
        const string version = "26.1130.123.0";
        database.SaveCodexRuntime("closed", version, DateTimeOffset.UtcNow);
        Assert.False(Assert.IsType<CodexRuntimeStatus>((await Request(server, "getRuntime")).Data).Verified);

        var promoted = await Request(server, "importCodexCompatibility", new
        {
            catalog = Catalog(2, version, verified: true, seconds: 2)
        });
        Assert.True(promoted.Ok, promoted.Error);
        Assert.True(Assert.IsType<CodexRuntimeStatus>((await Request(server, "getRuntime")).Data).Verified);
        var omitted = await Request(server, "importCodexCompatibility", new
        {
            catalog = Catalog(3, "26.1120.6357.0", verified: true, seconds: 30)
        });
        Assert.True(omitted.Ok, omitted.Error);
        Assert.False(Assert.IsType<CodexRuntimeStatus>((await Request(server, "getRuntime")).Data).Verified);
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT observed FROM codex_compatibility_versions WHERE version = $version";
        read.Parameters.AddWithValue("$version", version);
        Assert.Equal(1L, read.ExecuteScalar());
    }

    [Fact]
    public async Task ReleaseDismissalIsExactMonotonicAndRetainedAcrossRestart()
    {
        var server = new DesktopBridgeServer(new SqliteAppDatabase(DatabasePath));
        var missing = await Request(server, "getDismissedRelease");
        Assert.True(missing.Ok, missing.Error);
        Assert.Null(missing.Data);
        var emptyDismissal = await Request(server, "dismissRelease");
        Assert.False(emptyDismissal.Ok);
        Assert.Equal("Svichka release version is required.", emptyDismissal.Error);
        foreach (var bad in new[] { "v3.2.0", "3.2", "03.2.0", "3.2.0-beta", " 3.2.0" })
        {
            var invalidDismissal = await Request(server, "dismissRelease", new { version = bad });
            Assert.False(invalidDismissal.Ok);
            Assert.Equal("Invalid Svichka release version.", invalidDismissal.Error);
        }
        Assert.True((await Request(server, "dismissRelease", new { version = "3.10.0" })).Ok);
        Assert.True((await Request(server, "dismissRelease", new { version = "3.9.2" })).Ok);
        server = new DesktopBridgeServer(new SqliteAppDatabase(DatabasePath));
        Assert.Equal("3.10.0", (await Request(server, "getDismissedRelease")).Data);
    }

    [Fact]
    public async Task LastReleaseOfferPersistsAndFailedCacheWritesLeaveItIntact()
    {
        var server = new DesktopBridgeServer(new SqliteAppDatabase(DatabasePath));
        Assert.Null((await Request(server, "getReleaseOffer")).Data);
        const string offer = """{"schema":1,"version":"3.1.1","envelope":{"schema":1}}""";
        var saved = await Request(server, "saveReleaseOffer", new { offer });
        Assert.True(saved.Ok, saved.Error);
        Assert.False((await Request(server, "saveReleaseOffer", new { offer = "[" })).Ok);
        var invalidOffer = await Request(server, "saveReleaseOffer", new { offer = "[]" });
        Assert.False(invalidOffer.Ok);
        Assert.Equal("Invalid Svichka release offer.", invalidOffer.Error);
        var tooLong = await Request(server, "saveReleaseOffer", new { offer = "{}".PadRight(100_000) });
        Assert.False(tooLong.Ok);
        Assert.Equal("Svichka release offer exceeds storage limit.", tooLong.Error);

        server = new DesktopBridgeServer(new SqliteAppDatabase(DatabasePath));
        Assert.Equal(offer, (await Request(server, "getReleaseOffer")).Data);
        Assert.True((await Request(server, "saveReleaseOffer", new { offer = (string?)null })).Ok);
        Assert.Null((await Request(server, "getReleaseOffer")).Data);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
