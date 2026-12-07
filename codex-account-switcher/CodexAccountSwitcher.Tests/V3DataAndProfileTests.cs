using System.Security.Cryptography;
using System.Text.Json;
using CodexAccountSwitcher.Core;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Tests;

public sealed class V3DataAndProfileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codex-switcher-v3-tests", Guid.NewGuid().ToString("N"));
    private readonly CodexHomeLayout _layout;
    private readonly RealFileSystem _files = new();
    private readonly TestProcesses _process = new();
    private const string PreviousAuth = """{"OPENAI_API_KEY":"fixture-previous"}""";
    private const string NewAuth = """{"auth_mode":"chatgpt","tokens":{"access_token":"fixture","refresh_token":"fixture"}}""";

    public V3DataAndProfileTests()
    {
        Directory.CreateDirectory(_root);
        _layout = CodexHomeLayout.FromHome(Path.Combine(_root, ".codex"));
        Directory.CreateDirectory(_layout.ProfilesDirectory);
        File.WriteAllText(_layout.AuthJsonPath, PreviousAuth);
    }

    [Fact]
    public async Task SvichkaOpensTheSameDatabaseAndCodexHomeAsEarlierReleases()
    {
        var roamingAppData = Path.Combine(_root, "Roaming");
        var legacyData = Path.Combine(roamingAppData, "CodexAccountSwitcher");
        var legacyDatabasePath = Path.Combine(legacyData, "switcher-v3.db");
        var legacyDatabase = new SqliteAppDatabase(legacyDatabasePath);
        using var walConnection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = legacyDatabasePath,
            Pooling = false
        }.ToString());
        walConnection.Open();
        using var enableWal = walConnection.CreateCommand();
        enableWal.CommandText = "pragma journal_mode = wal;";
        Assert.Equal("wal", enableWal.ExecuteScalar());

        // Hold a reader on the pre-upgrade snapshot so SQLite keeps subsequent commits in its WAL.
        using var snapshot = walConnection.BeginTransaction(deferred: true);
        using var readSnapshot = walConnection.CreateCommand();
        readSnapshot.Transaction = snapshot;
        readSnapshot.CommandText = "select count(*) from Settings where Key = 'codexHome';";
        Assert.Equal(0L, readSnapshot.ExecuteScalar());

        var definition = new ProfileDefinition("saved", "Saved account");
        legacyDatabase.SetSelectedCodexHome(_layout.CodexHome);
        legacyDatabase.SaveProfiles(_layout, [definition]);
        var key = legacyDatabase.CreateApiKey("Existing client", "control");
        Assert.True(new FileInfo(legacyDatabasePath + "-wal").Length > 32);
        Assert.Equal(0L, readSnapshot.ExecuteScalar());

        var entropy = SHA256.HashData("codex-account-switcher/profile-auth/v2"u8);
        var profilePath = _layout.ProfileEncryptedAuthPath(definition.Name);
        Directory.CreateDirectory(_layout.ProfileDirectory(definition.Name));
        var encryptedProfile = ProtectedData.Protect("""{"OPENAI_API_KEY":"fixture-saved"}"""u8.ToArray(),
            entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(profilePath, encryptedProfile);
        File.WriteAllText(_layout.ActiveProfilePath,
            JsonSerializer.Serialize(new ActiveProfileState(definition.Name, DateTimeOffset.UtcNow)));
        var activeProfileHash = _files.ComputeSha256(_layout.ActiveProfilePath);
        var liveAuthHash = _files.ComputeSha256(_layout.AuthJsonPath);

        var legacyService = new AccountSwitcherService(_layout, _files, _process, legacyDatabase);
        var backup = await legacyService.CreateAccountFileBackupAsync(default);
        var backupAuth = Path.Combine(backup, "auth.dpapi");
        var backupHash = _files.ComputeSha256(backupAuth);

        var database = SqliteAppDatabase.CreateDefault(overrideDirectory: null, roamingAppData: roamingAppData);
        Assert.Equal(legacyDatabasePath, database.DatabasePath);
        Assert.Equal(_layout.CodexHome, database.GetSelectedCodexHome());
        Assert.Equal(key.Id, Assert.Single(database.ListApiKeys()).Id);
        Assert.Equal("control", database.AuthenticateApiKey(key.Secret));

        var service = new AccountSwitcherService(_layout, _files, _process, database);
        var profile = Assert.Single(service.ListProfiles());
        Assert.Equal(definition.Name, profile.Name);
        Assert.Equal(definition.DisplayName, profile.DisplayName);
        Assert.Equal(ProfileReadiness.Ready, profile.Readiness);
        Assert.Equal(definition.Name, service.ReadActiveProfile());
        var preservedBackup = Assert.Single(service.ListAuthBackups());
        Assert.Equal(backup, preservedBackup.Path);
        Assert.True(preservedBackup.Valid);

        // The old application can still hold this lock while accessing the same Codex Home.
        using (var held = new FileStream(Path.Combine(_layout.ProfilesDirectory, "switch.lock"),
                   FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<InvalidOperationException>(() => service.UpdateProfile(definition.Name, "Updated", null));

        service.UpdateProfile(definition.Name, "Updated", null);
        Assert.Equal("Updated", Assert.Single(legacyDatabase.LoadProfiles(_layout)).DisplayName);
        Assert.Equal(legacyData, Assert.Single(Directory.GetDirectories(roamingAppData)));
        Assert.Equal(encryptedProfile, File.ReadAllBytes(profilePath));
        Assert.Equal(backupHash, _files.ComputeSha256(backupAuth));
        Assert.Equal(activeProfileHash, _files.ComputeSha256(_layout.ActiveProfilePath));
        Assert.Equal(liveAuthHash, _files.ComputeSha256(_layout.AuthJsonPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MigrationCopiesCommittedDataAndIsIdempotent(bool wal)
    {
        var source = Path.Combine(_root, "switcher.db");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            pragma journal_mode = {(wal ? "wal" : "delete")};
            pragma wal_autocheckpoint = 0;
            create table Settings(Key text primary key, Value text not null);
            insert into Settings values ('language', 'ru');
            """;
        command.ExecuteNonQuery();
        Assert.Equal(wal, File.Exists(source + "-wal"));

        using (var transaction = connection.BeginTransaction())
        using (var pending = connection.CreateCommand())
        {
            pending.Transaction = transaction;
            pending.CommandText = "update Settings set Value = 'uncommitted' where Key = 'language';";
            pending.ExecuteNonQuery();
            SqliteAppDatabase.MigrateData(_root, _layout.CodexHome);
            transaction.Rollback();
        }
        var destination = Path.Combine(_root, "switcher-v3.db");
        var migrated = new SqliteAppDatabase(destination);
        Assert.Equal("ru", migrated.GetSetting("language"));
        migrated.SetSetting("language", "en");
        SqliteAppDatabase.MigrateData(_root, _layout.CodexHome);

        Assert.Equal("en", new SqliteAppDatabase(destination).GetSetting("language"));
        command.CommandText = "select Value from Settings where Key = 'language';";
        Assert.Equal("ru", command.ExecuteScalar());
        Assert.Equal(PreviousAuth, File.ReadAllText(_layout.AuthJsonPath));
    }

    [Fact]
    public void MigrationRejectsCorruptedSourceWithoutPublishingDestination()
    {
        var source = Path.Combine(_root, "switcher.db");
        File.WriteAllText(source, "broken sqlite");

        Assert.Throws<InvalidDataException>(() => SqliteAppDatabase.MigrateData(_root, _layout.CodexHome));
        Assert.False(File.Exists(Path.Combine(_root, "switcher-v3.db")));
        Assert.Equal("broken sqlite", File.ReadAllText(source));
    }

    [Fact]
    public void MigrationImportsStandaloneJsonWithoutWritingCodexHome()
    {
        var registryPath = Path.Combine(_layout.ProfilesDirectory, "profiles.json");
        var registry = """{"profiles":[{"name":"original","displayName":"Legacy"}]}""";
        File.WriteAllText(registryPath, registry);

        SqliteAppDatabase.MigrateData(_root, _layout.CodexHome);

        var profiles = new SqliteAppDatabase(Path.Combine(_root, "switcher-v3.db")).LoadProfiles(_layout);
        Assert.Equal("original", Assert.Single(profiles).Name);
        Assert.Equal(registry, File.ReadAllText(registryPath));
        Assert.False(Directory.Exists(_layout.ProfileDirectory("original")));
        Assert.Equal(PreviousAuth, File.ReadAllText(_layout.AuthJsonPath));
    }

    [Fact]
    public async Task CancelAfterRestartRestoresPreviousLoginAndDoesNotCreateProfile()
    {
        var first = CreateService();
        var original = first.AddProfile("Previous");
        File.WriteAllText(_layout.ActiveProfilePath, JsonSerializer.Serialize(new ActiveProfileState(original.Name, DateTimeOffset.UtcNow)));
        var marker = File.ReadAllText(_layout.ActiveProfilePath);

        var begin = await first.BeginProfileLoginAsync(null, "New", "lucide:briefcase", default);
        Assert.True(begin.Success, begin.Message);
        Assert.False(File.Exists(_layout.AuthJsonPath));
        Assert.True(first.VerifyAuthBackup(begin.BackupDirectory!));
        File.WriteAllText(_layout.AuthJsonPath, NewAuth);
        var reloaded = CreateService();
        Assert.True(reloaded.HasPendingProfileLogin());
        var denied = await reloaded.SwitchToAsync(original.Name, default);
        Assert.False(denied.Success);

        var cancel = await reloaded.CancelProfileLoginAsync(default);

        Assert.True(cancel.Success, cancel.Message);
        Assert.Equal(PreviousAuth, File.ReadAllText(_layout.AuthJsonPath));
        Assert.Equal(marker, File.ReadAllText(_layout.ActiveProfilePath));
        Assert.Equal(original.Name, Assert.Single(reloaded.ListProfiles()).Name);
        Assert.False(reloaded.HasPendingProfileLogin());
    }

    [Fact]
    public async Task FinishRejectsEmptyAuthThenPublishesProfileAndPreservesIdOnEdit()
    {
        var service = CreateService();
        Assert.True((await service.BeginProfileLoginAsync(null, "New", "lucide:briefcase", default)).Success);
        File.WriteAllText(_layout.AuthJsonPath, "{}");
        Assert.False((await service.FinishProfileLoginAsync(default)).Success);
        Assert.Empty(service.ListProfiles());
        File.WriteAllText(_layout.AuthJsonPath, NewAuth);

        var confirmed = await service.FinishProfileLoginAsync(default);
        Assert.True(confirmed.Success, confirmed.Message);
        var profile = Assert.Single(CreateService().ListProfiles());
        Assert.Equal(ProfileReadiness.Ready, profile.Readiness);
        Assert.Equal("lucide:briefcase", profile.Icon);
        Assert.Equal(profile.Name, service.ReadActiveProfile());

        service.UpdateProfile(profile.Name, "Renamed", "emoji:😀");

        var edited = Assert.Single(CreateService().ListProfiles());
        Assert.Equal(profile.Name, edited.Name);
        Assert.Equal("Renamed", edited.DisplayName);
        Assert.Equal("emoji:😀", edited.Icon);
        File.WriteAllText(_layout.ProfileEncryptedAuthPath(edited.Name), "bad fixture");
        Assert.Equal(ProfileReadiness.Problem, Assert.Single(service.ListProfiles()).Readiness);
    }

    [Fact]
    public async Task ReappearingPreviousAuthCannotFinishLoginAndItsBackupSurvivesRetention()
    {
        var database = new SqliteAppDatabase(Path.Combine(_root, "test.db"));
        var service = CreateService();
        var begin = await service.BeginProfileLoginAsync(null, "New", null, default);
        Assert.True(begin.Success, begin.Message);
        var backup = Path.GetFileName(begin.BackupDirectory)!;

        File.WriteAllText(_layout.AuthJsonPath, PreviousAuth);
        var rejected = await CreateService().FinishProfileLoginAsync(default);

        Assert.False(rejected.Success);
        Assert.True(service.HasPendingProfileLogin());
        Assert.Empty(service.ListProfiles());
        Assert.Throws<InvalidOperationException>(() => service.DeleteAuthBackup(backup));
        Assert.Equal(0, BackupRetentionWorker.Run(_layout, database, DateTimeOffset.UtcNow.AddYears(2)));
        Assert.True(service.VerifyAuthBackup(begin.BackupDirectory!));

        Assert.True((await service.CancelProfileLoginAsync(default)).Success);
        Assert.Equal(PreviousAuth, File.ReadAllText(_layout.AuthJsonPath));
        Assert.False(service.HasPendingProfileLogin());
        Assert.Equal(1, BackupRetentionWorker.Run(_layout, database, DateTimeOffset.UtcNow.AddYears(2)));
    }

    [Fact]
    public async Task FailedCleanLaunchRestoresPreviousAuthAndDoesNotLeavePendingLogin()
    {
        var service = CreateService();
        _process.RejectNextLaunch = true;
        var result = await service.BeginProfileLoginAsync(null, "New", null, default);

        Assert.False(result.Success);
        Assert.False(service.HasPendingProfileLogin());
        Assert.True(service.VerifyAuthBackup(result.BackupDirectory!));
        Assert.Equal(PreviousAuth, File.ReadAllText(_layout.AuthJsonPath));
        Assert.Empty(service.ListProfiles());
        Assert.Single(_process.FindRunningCodexProcesses());
    }

    [Fact]
    public async Task LegacyPlaintextBackupRemainsRestorableWithTheOriginalManifestHash()
    {
        var service = CreateService();
        var directory = Path.Combine(_layout.BackupsDirectory, "pre-switch-20251114-023535-038");
        Directory.CreateDirectory(directory);
        var savedAuth = Path.Combine(directory, "auth.json");
        File.WriteAllText(savedAuth, NewAuth);
        File.WriteAllText(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(new
        {
            createdUtc = DateTimeOffset.UtcNow.AddYears(-1),
            files = new[] { new { relativePath = "auth.json", sha256 = _files.ComputeSha256(savedAuth) } }
        }));

        Assert.True(service.VerifyAuthBackup(directory));
        Assert.Equal(AuthBackupKind.Legacy, Assert.Single(service.ListAuthBackups()).Kind);

        var result = await service.RestoreAuthBackupAsync(directory, default);
        Assert.True(result.Success, result.Message);
        Assert.Equal(NewAuth, File.ReadAllText(_layout.AuthJsonPath));
    }

    [Fact]
    public async Task RetentionDefaultsToAutomaticAndCannotDeleteAnotherDirectory()
    {
        var database = new SqliteAppDatabase(Path.Combine(_root, "test.db"));
        var service = CreateService();
        var manual = await service.CreateAccountFileBackupAsync(default);
        var automatic = await service.CreateAccountFileBackupAsync(default, AuthBackupKind.Automatic);
        var legacy = await service.CreateAccountFileBackupAsync(default);
        var legacyManifest = Path.Combine(legacy, "manifest.json");
        var legacyText = File.ReadAllText(legacyManifest);
        File.WriteAllText(legacyManifest, legacyText.Replace("  \"kind\": \"manual\",", ""));

        var future = DateTimeOffset.UtcNow.AddDays(31);
        Assert.Equal(1, BackupRetentionWorker.Run(_layout, database, future));
        Assert.False(Directory.Exists(automatic));
        Assert.True(Directory.Exists(manual));
        Assert.True(Directory.Exists(legacy));
        Assert.Throws<InvalidOperationException>(() => service.DeleteAuthBackup(".."));

        database.SetSetting("backupCleanupEnabled", "false");
        database.SetSetting("backupCleanupManual", "true");
        Assert.Equal(0, BackupRetentionWorker.Run(_layout, database, future));
        database.SetSetting("backupCleanupEnabled", "true");
        Assert.Equal(1, BackupRetentionWorker.Run(_layout, database, future));
        Assert.True(Directory.Exists(legacy));
        Assert.True(service.DeleteAuthBackup(Path.GetFileName(legacy)));
        Assert.Empty(service.ListAuthBackups());
    }

    [Fact]
    public void NewProfileCanCaptureCurrentLoginWithoutStoppingCodex()
    {
        var service = CreateService();
        var result = service.CreateProfileFromCurrentLogin("From current", "emoji:👩🏽‍💻");

        Assert.True(result.Success, result.Message);
        var profile = Assert.Single(service.ListProfiles());
        Assert.Equal(profile.Name, service.ReadActiveProfile());
        Assert.Equal("emoji:👩🏽‍💻", profile.Icon);
        Assert.Equal(PreviousAuth, File.ReadAllText(_layout.AuthJsonPath));
        Assert.Equal(0, _process.StopCalls);
        Assert.False(service.HasPendingProfileLogin());
        Assert.True(File.Exists(_layout.ProfileEncryptedAuthPath(profile.Name)));
    }

    private AccountSwitcherService CreateService() => new(
        _layout, _files, _process, new SqliteAppDatabase(Path.Combine(_root, "test.db")));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class TestProcesses : ICodexProcessService
    {
        private bool _running = true;
        public bool RejectNextLaunch { get; set; }
        public int StopCalls { get; private set; }
        public IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses() =>
            _running ? [new CodexProcessInfo("Codex", 1, null)] : [];
        public Task StopCodexAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            StopCalls++;
            _running = false;
            return Task.CompletedTask;
        }
        public Task LaunchCodexAsync(CancellationToken cancellationToken)
        {
            if (RejectNextLaunch)
            {
                RejectNextLaunch = false;
                throw new IOException("Launch fixture");
            }
            _running = true;
            return Task.CompletedTask;
        }
    }
}
