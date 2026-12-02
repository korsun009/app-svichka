using System.Security.Cryptography;
using System.Text;
using CodexAccountSwitcher.Core;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Tests;

public sealed class V3OperationsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "switcher-v3-operations", Guid.NewGuid().ToString("N"));
    private SqliteAppDatabase CreateDatabase() => new(Path.Combine(_root, "test.db"));

    [Fact]
    public void ApiKeyIsScopedAndRevocationTakesEffectAcrossConnections()
    {
        var database = CreateDatabase();
        Assert.False(database.HasApiKeys());
        var issued = database.CreateApiKey("Home dashboard", "read");
        Assert.Equal("read", CreateDatabase().AuthenticateApiKey(issued.Secret));
        Assert.Null(database.AuthenticateApiKey(issued.Secret + "x"));
        var forged = issued.Secret[..^1] + (issued.Secret[^1] == '0' ? '1' : '0');
        Assert.Null(database.AuthenticateApiKey(forged));
        Assert.Equal(issued.Id, Assert.Single(database.ListApiKeys()).Id);
        Assert.True(database.HasApiKeys());
        using (var connection = new SqliteConnection($"Data Source={database.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT SecretHash FROM ManagedApiKeys";
            var hash = Assert.IsType<byte[]>(command.ExecuteScalar());
            Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(issued.Secret)), hash);
        }
        Assert.True(database.DeleteApiKey(issued.Id));
        Assert.False(CreateDatabase().HasApiKeys());
        Assert.Null(CreateDatabase().AuthenticateApiKey(issued.Secret));
    }

    [Fact]
    public void LaunchLogContainsOnlyRouteOutcomeAndDurationAndHonorsDisabledRetention()
    {
        var db = CreateDatabase();
        db.RecordLaunchAttempt(CodexLaunchRoute.Alias, CodexLaunchStatus.Suspended, 3500);
        var row = Assert.Single(db.ListLogs());
        Assert.Equal("codex.launch.alias.suspended.3500ms", row.Event);
        Assert.Equal("failed", row.Result);
        db.SetRetention(30, false, 0);
        db.RecordLaunchAttempt(CodexLaunchRoute.Activation, CodexLaunchStatus.Ready, 42);
        db.SetRetention(30, false, 7);
        Assert.Single(db.ListLogs());
    }

    [Fact]
    public void LogRetentionRemovesEntriesAtTheConfiguredCutoff()
    {
        var database = CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        database.RecordOperation(OperationEvent.SwitchProfile, OperationResult.Success, now.AddDays(-8));
        database.RecordOperation(OperationEvent.LimitsRefresh, OperationResult.Failed, now.AddDays(-5));
        database.PruneLogs(7, now);
        var row = Assert.Single(database.ListLogs());
        Assert.Equal("limits.refresh", row.Event);
        Assert.Equal("failed", row.Result);
        database.PruneLogs(0, now);
        Assert.Empty(database.ListLogs());
    }

    [Fact]
    public void TemporaryLimitErrorsKeepNumbersOnlyForTheSameCredentials()
    {
        var database = CreateDatabase();
        var time = DateTimeOffset.UtcNow;
        database.SaveLimits(_root, "profile", "one",
            CodexUsageResult.Succeeded(new CodexUsageWindow(71, time), null, time) with { PlanName = "Pro 100" });
        database.SaveLimits(_root, "profile", "one", CodexUsageResult.Failed("network"), retainPrior: true);
        Assert.Empty(database.ReadLimits(_root, _ => "changed"));
        var stale = Assert.Single(database.ReadLimits(_root, _ => "one")).Value;
        Assert.Equal(time, stale.FetchedAt);
        Assert.Equal(71, stale.FiveHour?.PercentLeft);
        Assert.Equal("Pro 100", stale.PlanName);
        Assert.False(stale.Success);
        database.SaveLimits(_root, "profile", "two", CodexUsageResult.Failed("network"), retainPrior: true);
        var replaced = Assert.Single(database.ReadLimits(_root)).Value;
        Assert.Null(replaced.FiveHour);
        Assert.Null(replaced.PlanName);
    }

    [Fact]
    public void FailedAtomicReplacementRemovesItsTemporaryFile()
    {
        Directory.CreateDirectory(_root);
        var occupied = Directory.CreateDirectory(Path.Combine(_root, "occupied")).FullName;
        var filesystem = new RealFileSystem();
        var failure = Record.Exception(() => filesystem.WriteAllBytesAtomic(occupied, new byte[] { 1, 2 }));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Empty(Directory.GetFiles(_root, "occupied.tmp-*"));
        Assert.True(Directory.Exists(occupied));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
