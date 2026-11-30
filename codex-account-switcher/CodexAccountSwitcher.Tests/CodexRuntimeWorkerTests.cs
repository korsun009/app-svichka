using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

public sealed class CodexRuntimeWorkerTests
{
    [Theory]
    [InlineData("OpenAI.Codex_26.1120.6357.0_x64__2p2nqsd0c76g0", "26.1120.6357.0")]
    [InlineData("OpenAI.Codex_26.1120.6357.0_arm64__2p2nqsd0c76g0", "26.1120.6357.0")]
    [InlineData("OpenAI.CodexPrimaryRuntime_26.1120.6357.0_x64__2p2nqsd0c76g0", null)]
    [InlineData("OpenAI.Codex_26.1120.6357.0_x64_en-us_2p2nqsd0c76g0", null)]
    [InlineData("OpenAI.Codex_26.1120.6357.0_x64__other", null)]
    public void VersionComesFromTheMainPackageIdentity(string package, string? expected)
    {
        Assert.Equal(expected, WindowsCodexPackageProbe.ParsePackageVersion(package)?.ToString());
    }

    [Fact]
    public void ARecentUnfinishedDeploymentIsRequiredForUpdating()
    {
        var now = DateTimeOffset.UtcNow;
        var activity = Guid.NewGuid();
        var start = new CodexDeploymentEvent(activity, 607, now.AddSeconds(-10), 6, "2.0.0.0");
        var terminal = start with { EventId = 400, ObservedAt = now.AddSeconds(-1) };
        var unrelated = terminal with { ActivityId = Guid.NewGuid() };
        Assert.True(WindowsCodexPackageProbe.HasActiveDeployment([unrelated, start], "1.0.0.0"));
        Assert.False(WindowsCodexPackageProbe.HasActiveDeployment([terminal, start], "1.0.0.0"));
        Assert.False(WindowsCodexPackageProbe.HasActiveDeployment([start], "2.0.0.0"));
        Assert.False(WindowsCodexPackageProbe.HasActiveDeployment([start with { Operation = 2 }], "1.0.0.0"));
    }

    [Fact]
    public void VerificationRequiresTheExactRecordedVersion()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-runtime-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var database = new SqliteAppDatabase(Path.Combine(root, "switcher.sqlite"));
            var now = DateTimeOffset.UtcNow;
            Assert.True(database.IsVerifiedCodexVersion("26.1120.6357.0"));
            // An earlier 3.0.0 installation lacks the catalog and may contain
            // exact version strings without the evidence now required.
            using (var previous = new Microsoft.Data.Sqlite.SqliteConnection(
                "Pooling=False;Data Source=" + Path.Combine(root, "switcher.sqlite")))
            {
                previous.Open();
                using var command = previous.CreateCommand();
                command.CommandText = """
                    DROP TABLE codex_compatibility_versions;
                    DROP TABLE codex_compatibility_state;
                    INSERT INTO verified_codex_versions (version) VALUES ('26.1110.1000.0');
                    """;
                command.ExecuteNonQuery();
            }
            database = new SqliteAppDatabase(Path.Combine(root, "switcher.sqlite"));
            Assert.False(database.IsVerifiedCodexVersion("26.1110.1000.0"));
            using (var migrated = new Microsoft.Data.Sqlite.SqliteConnection(
                "Pooling=False;Data Source=" + Path.Combine(root, "switcher.sqlite")))
            {
                migrated.Open();
                using var command = migrated.CreateCommand();
                command.CommandText = "SELECT observed FROM codex_compatibility_versions WHERE version = '26.1110.1000.0';";
                Assert.Equal(1L, command.ExecuteScalar());
            }
            database.SaveCodexRuntime("running", "26.1120.6357.0", now);
            Assert.True(CodexRuntimeWorker.ReadStatus(database).Verified);
            database.SaveCodexRuntime("closed", "26.1120.6357.1", now);
            var status = CodexRuntimeWorker.ReadStatus(database);
            Assert.Equal("closed", status.State);
            Assert.Equal("26.1120.6357.1", status.Version);
            Assert.False(status.Verified);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
