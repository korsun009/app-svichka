using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

public sealed class AccountSwitcherServiceTests : IDisposable
{
    private readonly string _root;
    private readonly CodexHomeLayout _layout;
    private readonly RealFileSystem _fileSystem = new();
    private readonly FakeProcessService _processService = new();
    private readonly AccountSwitcherService _service;

    public AccountSwitcherServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "codex-switcher-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "config.toml"), "model = \"gpt-test\"" + Environment.NewLine);
        File.WriteAllText(Path.Combine(_root, "auth.json"), "{\"OPENAI_API_KEY\":\"live-secret\"}");
        Directory.CreateDirectory(Path.Combine(_root, "sessions"));
        File.WriteAllText(Path.Combine(_root, "sessions", "thread.jsonl"), "{}");
        _layout = CodexHomeLayout.FromHome(_root);
        _service = new AccountSwitcherService(_layout, _fileSystem, _processService);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SwitchKeepsDraftAcrossShutdownStartupAndRollback(bool rollback, bool newerInput)
    {
        AddProfiles("previous", "target");
        File.WriteAllText(_layout.ProfileAuthPath("target"), """{"OPENAI_API_KEY":"target-fixture"}""");
        File.WriteAllText(_layout.ActiveProfilePath, JsonSerializer.Serialize(new ActiveProfileState("previous", DateTimeOffset.UtcNow)));
        var thread = "local:" + Guid.NewGuid().ToString();
        var path = SqliteRendererState.PathIn(_root);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "pragma user_version=1; create table settings(scope text,key text,value text,primary key(scope,key))";
        cmd.ExecuteNonQuery();
        void Store(JsonNode? value)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = "insert or replace into settings values('atom','composer-prompt-drafts-v2',$value)";
            cmd.Parameters.AddWithValue("$value", new JsonObject { [thread] = value }.ToJsonString());
            cmd.ExecuteNonQuery();
        }
        JsonNode? Read()
        {
            cmd.CommandText = "select value from settings where scope='atom' and key='composer-prompt-drafts-v2'";
            return JsonNode.Parse((string)cmd.ExecuteScalar()!)?[thread];
        }
        var original = JsonNode.Parse("""{"draft":{"prompt":"original fixture","pullRequestChecks":[]}}""");
        var replacement = JsonNode.Parse("""{"draft":{"prompt":"new input","pullRequestChecks":[]}}""");
        Store(original!.DeepClone());
        _processService.Running = true;
        _processService.OnStop = () => Store(null);
        int launches = 0;
        _processService.OnLaunch = () =>
        {
            launches++;
            Assert.True(JsonNode.DeepEquals(original, Read()));
            Store(newerInput ? replacement!.DeepClone() : JsonNode.Parse("""{"draft":{"prompt":"","pullRequestChecks":[]}}"""));
            if (rollback && launches == 1) throw new InvalidOperationException("fixture launch failed");
        };
        var result = await _service.SwitchToAsync("target", default);
        Assert.Equal(!rollback, result.Success);
        Assert.Equal(rollback ? 2 : 1, launches);
        Assert.Equal(1, result.AvailableDrafts);
        Assert.False(result.DraftsUnverified);
        Assert.True(JsonNode.DeepEquals(newerInput ? replacement : original, Read()));
        Assert.Equal(rollback ? "previous" : "target", _service.ReadActiveProfile());
    }

    [Theory]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, false, false, false, true)]
    [InlineData(true, true, false, false, true)]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, true, false, true, true)]
    [InlineData(false, true, true, false, true)]
    public async Task ContinuationIsOptInAndFailuresRespectSwitchCommit(bool enabled, bool running,
        bool failCapture, bool failContinue, bool success)
    {
        AddProfiles("previous", "target");
        File.WriteAllText(_layout.ProfileAuthPath("target"), "{\"OPENAI_API_KEY\":\"target-secret\"}");
        var previousMarker = JsonSerializer.Serialize(new ActiveProfileState("previous", DateTimeOffset.UtcNow));
        File.WriteAllText(_layout.ActiveProfilePath, previousMarker);
        var previousSession = Path.Combine(_root, "sessions", "thread.jsonl");
        var sessionBefore = File.ReadAllText(previousSession);
        _processService.Running = running;
        var sessions = new FakeSessions(_processService, failCapture, failContinue);
        var service = new AccountSwitcherService(_layout, _fileSystem, _processService,
            chatSessions: sessions, continueChats: () => enabled);
        var result = await service.SwitchToAsync("target", default);
        Assert.Equal(success, result.Success);
        Assert.Equal(running, sessions.Captured);
        Assert.Equal(enabled && running && !failCapture, sessions.Continued);
        Assert.Equal(success, _processService.StopCalled);
        Assert.Equal(success, _processService.LaunchCalled);
        Assert.Equal(success ? "{\"OPENAI_API_KEY\":\"target-secret\"}" : "{\"OPENAI_API_KEY\":\"live-secret\"}", File.ReadAllText(_layout.AuthJsonPath));
        Assert.Equal(success ? "target" : "previous", service.ReadActiveProfile());
        Assert.Equal(sessionBefore, File.ReadAllText(previousSession));
        if (!success)
        {
            Assert.Equal(previousMarker, File.ReadAllText(_layout.ActiveProfilePath));
            Assert.Null(result.BackupDirectory);
            Assert.Empty(service.ListAuthBackups());
        }
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task ColdStartLoadsOnlyAnEligibleSnapshotWhileRealtimeIsEnabled(bool realtime, bool hasSnapshot,
        bool continues)
    {
        AddProfiles("target");
        File.WriteAllText(_layout.ProfileAuthPath("target"), "{\"OPENAI_API_KEY\":\"target-secret\"}");
        var sessions = new FakeSessions(_processService, false, false) { HasColdSnapshot = hasSnapshot };
        var service = new AccountSwitcherService(_layout, _fileSystem, _processService,
            chatSessions: sessions, continueChats: () => true, realtimeChats: () => realtime);

        Assert.True((await service.SwitchToAsync("target", default)).Success);
        Assert.False(sessions.Captured);
        Assert.Equal(realtime, sessions.ReadColdSnapshot);
        Assert.Equal(continues, sessions.Continued);
        Assert.True(sessions.Invalidated);
    }

    [Fact]
    public async Task AHotRestartCapturesOnceWithRealtimeDisabled()
    {
        AddProfiles("target");
        File.WriteAllText(_layout.ProfileAuthPath("target"), "{\"OPENAI_API_KEY\":\"target-secret\"}");
        Assert.True((await _service.SwitchToAsync("target", default)).Success);
        _processService.Reset();
        Assert.Equal("target", _service.ReadActiveProfile());
        _processService.Running = true;
        var sessions = new FakeSessions(_processService, false, false);
        var service = new AccountSwitcherService(_layout, _fileSystem, _processService,
            chatSessions: sessions, continueChats: () => true, realtimeChats: () => false);

        Assert.True((await service.SwitchToAsync("target", default)).Success);
        Assert.True(sessions.Captured);
        Assert.False(sessions.ReadColdSnapshot);
        Assert.True(sessions.Continued);
    }

    [Fact]
    public async Task RecoveryDeadlineStaysFixedAcrossTwoRestartsAndASwitch()
    {
        const string version = "26.1111.2228.0";
        AddProfiles("previous", "target");
        File.WriteAllText(_layout.ProfileAuthPath("target"), """{"OPENAI_API_KEY":"target-fixture"}""");
        File.WriteAllText(_layout.ActiveProfilePath,
            JsonSerializer.Serialize(new ActiveProfileState("previous", DateTimeOffset.UtcNow)));
        var statePath = Path.Combine(_root, "state_5.sqlite");
        using (var state = new SqliteConnection($"Data Source={statePath};Pooling=False"))
        {
            state.Open();
            using var command = state.CreateCommand();
            command.CommandText = """
                CREATE TABLE threads(id TEXT, archived INTEGER, updated_at INTEGER);
                INSERT INTO threads VALUES ('fixture-chat', 0, 1);
                """;
            command.ExecuteNonQuery();
        }

        var database = new SqliteAppDatabase(Path.Combine(_root, "switcher.db"));
        var client = new RecoveryClient(_processService);
        var sessions = new ChatSessionService(_layout, client, database: database);
        _processService.Running = true;
        _processService.InstalledDesktopVersion = version;
        var service = new AccountSwitcherService(_layout, _fileSystem, _processService, database,
            chatSessions: sessions, continueChats: () => true, realtimeChats: () => false);
        async Task<SwitchResult> Transition(string profile, bool updateCatalog = false)
        {
            // Each user action has its own cancellation window. Sharing one across
            // all three can cancel the last transition while it is still observing.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            _processService.Reset();
            long readyAt = 0;
            long windowReady = 0;
            TimeSpan? checkedAfter = null;
            _processService.OnLaunch = () =>
            {
                readyAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                windowReady = Stopwatch.GetTimestamp();
            };
            var statuses = new List<SwitchStatus>();
            var result = await service.SwitchToAsync(profile, timeout.Token, status =>
            {
                statuses.Add(status);
                if (status.Phase == "checking") checkedAfter = Stopwatch.GetElapsedTime(windowReady);
                if (updateCatalog && status.Phase == "waiting")
                {
                    database.ApplyCompatibilityCatalog(new(CodexCompatibilityCatalog.Bundled.Revision + 1, [new(version, false, 30, null, null)]));
                }
            });
            Assert.True(result.Success, result.Message);
            Assert.Equal(profile, result.ActiveProfile);
            var waiting = Assert.Single(statuses, status => status.Phase == "waiting");
            Assert.Equal(2_000, waiting.DurationMs);
            Assert.InRange(waiting.Deadline!.Value, readyAt + 2_000, readyAt + 2_500);
            Assert.NotNull(checkedAfter);
            Assert.True(checkedAfter.Value >= TimeSpan.FromSeconds(2));
            if (updateCatalog)
                Assert.True(checkedAfter.Value < TimeSpan.FromSeconds(25), $"Expected original 2s grace, observed {checkedAfter}.");
            return result;
        }

        var first = await Transition("previous", updateCatalog: true);
        Assert.Equal(1, first.Continuation?.Sent);
        Assert.Equal(TimeSpan.FromSeconds(30), ChatSessionService.RecoveryGrace(version, database));
        database.ApplyCompatibilityCatalog(new(CodexCompatibilityCatalog.Bundled.Revision + 2, [new(version, false, 2, null, null)]));

        client.ResumeNatively = true;
        var restarted = await Transition("previous");
        Assert.Equal(1, restarted.Continuation?.Resumed);

        client.ResumeNatively = false;
        var switched = await Transition("target");
        Assert.Equal(0, switched.Continuation?.Sent);
        Assert.Equal(1, client.Sends);
        Assert.Equal("target", service.ReadActiveProfile());
    }

    private sealed class RecoveryClient(FakeProcessService process) : ICodexAppToolsClient
    {
        public bool ResumeNatively { get; set; }
        public int Sends { get; private set; }

        public Task<JsonObject> CallAsync(string callerThread, string tool, JsonObject arguments, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (tool == "list_threads")
            {
                return Task.FromResult(JsonNode.Parse("""
                    {"threads":[{"kind":"codex","hostId":"local","id":"fixture-chat",
                    "title":"Fixture","status":"active","updatedAt":1,"isUnread":false}]}
                    """)!.AsObject());
            }
            if (tool == "send_message_to_thread")
            {
                Sends++;
                return Task.FromResult(new JsonObject { ["threadId"] = callerThread });
            }
            Assert.Equal("read_thread", tool);
            var active = !process.LaunchCalled || ResumeNatively;
            return Task.FromResult(new JsonObject
            {
                ["thread"] = new JsonObject { ["status"] = new JsonObject { ["type"] = active ? "active" : "idle" } },
                ["turns"] = new JsonArray(new JsonObject
                {
                    ["id"] = "same-turn",
                    ["status"] = active ? "inProgress" : "interrupted"
                })
            });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameProfileRestartKeepsNewlyRefreshedLiveAuthEvenIfLaunchFails(bool failLaunch)
    {
        const string savedAuth = "{\"OPENAI_API_KEY\":\"older-saved-fixture\"}";
        const string currentAuth = "{\"OPENAI_API_KEY\":\"refreshed-live-fixture\"}";
        AddProfiles("target");
        File.WriteAllText(_layout.ProfileAuthPath("target"), savedAuth);
        Assert.True((await _service.SwitchToAsync("target", default)).Success);
        _processService.Reset();
        _processService.Running = true;
        _processService.ThrowOnLaunch = failLaunch;
        File.WriteAllText(_layout.AuthJsonPath, currentAuth);
        var authSeenByLaunch = new List<string>();
        _processService.OnLaunch = () => authSeenByLaunch.Add(File.ReadAllText(_layout.AuthJsonPath));

        var result = await _service.SwitchToAsync("target", default);
        Assert.Equal(!failLaunch, result.Success);
        Assert.NotEmpty(authSeenByLaunch);
        Assert.All(authSeenByLaunch, observed => Assert.Equal(currentAuth, observed));
        Assert.Equal(currentAuth, File.ReadAllText(_layout.AuthJsonPath));
        Assert.Equal(currentAuth, ReadProfileAuthText("target"));
        Assert.Equal("target", _service.ReadActiveProfile());
        Assert.True(_service.VerifyAuthBackup(result.BackupDirectory!));
    }

    [Fact]
    public async Task HotRestartReopensTheExistingLoginIfShutdownTimesOut()
    {
        AddProfiles("target");
        File.WriteAllText(_layout.ProfileAuthPath("target"), "{\"OPENAI_API_KEY\":\"saved-fixture\"}");
        Assert.True((await _service.SwitchToAsync("target", default)).Success);
        _processService.Reset();
        _processService.Running = true;
        _processService.FailStop = true;
        var before = File.ReadAllText(_layout.AuthJsonPath);

        var result = await _service.SwitchToAsync("target", default);

        Assert.False(result.Success);
        Assert.True(_processService.LaunchCalled);
        Assert.Equal(before, File.ReadAllText(_layout.AuthJsonPath));
        Assert.Equal("target", _service.ReadActiveProfile());
        Assert.Null(result.BackupDirectory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnusableSavedLoginIsRejectedBeforeClosingCodex(bool invalidUtf8)
    {
        AddProfiles("target");
        var savedAuthPath = _layout.ProfileAuthPath("target");
        byte[] savedAuth = invalidUtf8 ? [.. "{\"OPENAI_API_KEY\":\""u8, 0xff, .. "\"}"u8]
            : """{"tokens":{"account_id":"fixture-without-access"}}"""u8.ToArray();
        File.WriteAllBytes(savedAuthPath, savedAuth);
        var priorAuth = File.ReadAllText(_layout.AuthJsonPath);
        _processService.Running = true;

        var result = await _service.SwitchToAsync("target", default);
        Assert.False(result.Success);
        Assert.False(_processService.StopCalled);
        Assert.False(_processService.LaunchCalled);
        Assert.Null(result.BackupDirectory);
        if (invalidUtf8) Assert.Equal(savedAuth, File.ReadAllBytes(savedAuthPath));
        Assert.Equal(priorAuth, File.ReadAllText(_layout.AuthJsonPath));
    }

    [Theory]
    [InlineData("other", false)]
    [InlineData("current", false)]
    [InlineData("current", true)]
    public async Task UnusableLiveAuthCannotOverwriteTheSavedLogin(string target, bool failLaunch)
    {
        const string savedAuth = """{"OPENAI_API_KEY":"working-saved-fixture"}""";
        const string otherAuth = """{"OPENAI_API_KEY":"other-saved-fixture"}""";
        AddProfiles("current", "other");
        File.WriteAllText(_layout.ProfileAuthPath("current"), savedAuth);
        File.WriteAllText(_layout.ProfileAuthPath("other"), otherAuth);
        Assert.True((await _service.SwitchToAsync("current", default)).Success);
        _processService.Reset();
        _processService.Running = true;
        _processService.ThrowOnLaunch = failLaunch;
        File.WriteAllText(_layout.AuthJsonPath, "{}");

        var result = await _service.SwitchToAsync(target, default);
        Assert.Equal(!failLaunch, result.Success);
        Assert.Equal(savedAuth, ReadProfileAuthText("current"));
        Assert.Equal(failLaunch ? "{}" : target == "current" ? savedAuth : otherAuth, File.ReadAllText(_layout.AuthJsonPath));
        Assert.True(_service.VerifyAuthBackup(result.BackupDirectory!));
    }

    private sealed class FakeSessions(FakeProcessService processes, bool failCapture, bool failContinue) : IChatSessionService
    {
        public bool HasColdSnapshot { get; init; }
        public bool Captured { get; private set; }
        public bool Continued { get; private set; }
        public bool ReadColdSnapshot { get; private set; }
        public bool Invalidated { get; private set; }
        public Task<ChatSessionSnapshot> CaptureAsync(CancellationToken cancellationToken)
        {
            Assert.False(processes.StopCalled);
            Captured = true;
            if (failCapture) throw new IOException("capture fixture");
            return Task.FromResult(new ChatSessionSnapshot("operation", DateTimeOffset.UtcNow, []));
        }
        public Task<ChatContinuationOutcome> ContinueAsync(ChatSessionSnapshot snapshot, CancellationToken cancellationToken)
        {
            Assert.True(processes.LaunchCalled);
            Continued = true;
            if (failContinue) throw new IOException("continue fixture");
            return Task.FromResult(new ChatContinuationOutcome("continued", false));
        }
        public ChatSessionSnapshot? ReadLatestForColdStart()
        {
            ReadColdSnapshot = true;
            return HasColdSnapshot ? new ChatSessionSnapshot("cold", DateTimeOffset.UtcNow, []) : null;
        }
        public void InvalidateColdStart() => Invalidated = true;
    }

    [Fact]
    public void EnsurePathInsideRejectsOutsidePaths()
    {
        var root = Path.Combine(_root, "_account_profiles");
        Directory.CreateDirectory(root);
        var outside = Path.Combine(_root, "..", "outside", "auth.json");

        var error = Assert.Throws<InvalidOperationException>(() => PathSafety.EnsurePathInside(outside, root));

        Assert.Contains("Refusing", error.Message);
    }

    [Fact]
    public void InventoryClassifiesKnownSharedAndAccountFiles()
    {
        var inventory = _fileSystem.EnumerateInventory(_root);

        Assert.Contains(inventory, item => item.RelativePath == "auth.json" && item.Classification == "account-specific-confirmed");
        Assert.Contains(inventory, item => item.RelativePath == "config.toml" && item.Classification == "shared-default");
        Assert.Contains(inventory, item => item.RelativePath == "sessions" && item.Classification == "shared-default");
    }

    [Fact]
    public void CleanInstallStartsWithNoProfiles()
    {
        var profiles = _service.ListProfiles();

        Assert.Empty(profiles);
    }

    [Fact]
    public void AddProfileCreatesSafeDirectoryAndListsProfile()
    {
        var profile = _service.AddProfile("Рабочий Codex");

        Assert.Matches("^profile-[0-9a-f]{32}$", profile.Name);
        Assert.Equal("Рабочий Codex", profile.DisplayName);
        Assert.True(Directory.Exists(profile.DirectoryPath));
        Assert.Contains(_service.ListProfiles(), item => item.Name == profile.Name && item.DisplayName == "Рабочий Codex");
    }

    [Fact]
    public void AddProfilePreservesArbitraryPrintableUnicodeDisplayName()
    {
        const string displayName = "  Тестовый аккаунт 🔐 / №1: 工作 #prod  ";

        var profile = _service.AddProfile(displayName);

        Assert.Equal("Тестовый аккаунт 🔐 / №1: 工作 #prod", profile.DisplayName);
        Assert.Matches("^profile-[0-9a-f]{32}$", profile.Name);
        Assert.DoesNotContain(profile.DisplayName, profile.DirectoryPath);
    }

    [Theory]
    [InlineData("legacy profile")]
    [InlineData("старый-профиль")]
    [InlineData("legacy.profile_2026")]
    public void SafeLegacyStorageNamesRemainSupported(string profileName)
    {
        PathSafety.EnsureSafeProfileName(profileName);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData("C:\\outside")]
    [InlineData("name:stream")]
    [InlineData("CON")]
    [InlineData("CON .txt")]
    [InlineData("profile.")]
    [InlineData("profile ")]
    public void UnsafeStorageNamesRemainRejected(string profileName)
    {
        Assert.Throws<InvalidOperationException>(() => PathSafety.EnsureSafeProfileName(profileName));
    }

    [Fact]
    public async Task DeleteActiveProfileClearsMarkerAndPreservesLiveAuth()
    {
        AddProfiles("acc1");
        await _service.CaptureCurrentAuthAsProfileAsync("acc1", CancellationToken.None);
        File.WriteAllText(_layout.AuthJsonPath, "{\"OPENAI_API_KEY\":\"refreshed-live-secret\"}");

        var result = _service.DeleteProfile("acc1");

        Assert.True(result.Success);
        Assert.Null(result.ActiveProfile);
        Assert.False(File.Exists(_layout.ActiveProfilePath));
        Assert.False(Directory.Exists(_layout.ProfileDirectory("acc1")));
        Assert.Equal("{\"OPENAI_API_KEY\":\"refreshed-live-secret\"}", File.ReadAllText(_layout.AuthJsonPath));
        Assert.Empty(_service.ListProfiles());
    }

    [Fact]
    public void DeleteLastProfileLeavesEmptyAndPreservesLiveAuth()
    {
        var profile = _service.AddProfile("Temporary");
        File.WriteAllText(_layout.ProfileAuthPath(profile.Name), "{\"OPENAI_API_KEY\":\"temporary\"}");
        var liveAuth = File.ReadAllText(_layout.AuthJsonPath);

        var result = _service.DeleteProfile(profile.Name);

        Assert.True(result.Success);
        Assert.Null(result.ActiveProfile);
        Assert.False(Directory.Exists(profile.DirectoryPath));
        Assert.Equal(liveAuth, File.ReadAllText(_layout.AuthJsonPath));
        Assert.Empty(_service.ListProfiles());

        var reloaded = new AccountSwitcherService(_layout, _fileSystem, _processService);
        Assert.Empty(reloaded.ListProfiles());
    }

    [Fact]
    public void SqliteProfileStorePersistsProfilesWithoutAuthJsonContents()
    {
        var databasePath = Path.Combine(_root, "switcher.db");
        var store = new SqliteAppDatabase(databasePath);
        var service = new AccountSwitcherService(_layout, _fileSystem, _processService, store);

        var profile = service.AddProfile("Public Profile");
        File.WriteAllText(_layout.ProfileAuthPath(profile.Name), "{\"OPENAI_API_KEY\":\"do-not-store\"}");
        var reloaded = new AccountSwitcherService(_layout, _fileSystem, _processService, new SqliteAppDatabase(databasePath));

        Assert.Contains(reloaded.ListProfiles(), item => item.Name == profile.Name && item.DisplayName == "Public Profile");
        Assert.DoesNotContain("do-not-store", File.ReadAllText(databasePath));
    }

    [Fact]
    public void LateLegacyInitializationCannotReplaceAnExistingProfileSet()
    {
        var databasePath = Path.Combine(_root, "switcher.db");
        var delayedReader = new SqliteAppDatabase(databasePath);
        Assert.False(delayedReader.IsProfileSetInitialized(_layout));

        var writer = new SqliteAppDatabase(databasePath);
        var savedProfile = new ProfileDefinition("existing", "Existing") { Icon = "lucide:laptop" };
        writer.SaveProfiles(_layout, [savedProfile]);
        delayedReader.InitializeProfilesIfMissing(_layout, []);

        Assert.Equal(savedProfile, Assert.Single(writer.LoadProfiles(_layout)));
    }

    [Fact]
    public async Task CodexUsageServiceReadsLimitsWithoutPersistingToken()
    {
        var authPath = Path.Combine(_root, "auth.json");
        File.WriteAllText(authPath, "{\"tokens\":{\"access_token\":\"secret-access-token\",\"account_id\":\"account-123\"}}");
        var handler = new FakeHttpHandler(request =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("secret-access-token", request.Headers.Authorization?.Parameter);
            Assert.True(request.Headers.TryGetValues("ChatGPT-Account-Id", out var accountValues));
            Assert.Contains("account-123", accountValues);

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""
                {
                  "codex": {
                    "primary_window": { "percent_left": 61.5, "limit_window_seconds": 18000, "reset_at": "2026-05-16T12:00:00Z" },
                    "secondary_window": { "remaining_percent": 42, "limit_window_seconds": 604800, "reset_at": "2026-05-18T00:00:00Z" }
                  }
                }
                """)
            };
        });
        var usage = new CodexUsageService(new HttpClient(handler));

        var result = await usage.FetchAsync(authPath, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(61.5, result.FiveHour?.PercentLeft);
        Assert.Equal(42, result.Weekly?.PercentLeft);
        Assert.DoesNotContain("secret-access-token", result.Message);
    }

    [Fact]
    public async Task SwitchRefusesProfileWithoutAuthJson()
    {
        AddProfiles("acc2");

        var result = await _service.SwitchToAsync("acc2", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("ещё нет auth.json", result.Message);
        Assert.False(_processService.StopCalled);
    }

    [Fact]
    public async Task CaptureCurrentAuthCreatesProfileSnapshotAndMarker()
    {
        AddProfiles("acc1");

        var result = await _service.CaptureCurrentAuthAsProfileAsync("acc1", CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(_layout.ProfileEncryptedAuthPath("acc1")));
        Assert.False(File.Exists(_layout.ProfileAuthPath("acc1")));
        Assert.Equal(File.ReadAllText(_layout.AuthJsonPath), ReadProfileAuthText("acc1"));

        var state = JsonSerializer.Deserialize<ActiveProfileState>(File.ReadAllText(_layout.ActiveProfilePath));
        Assert.Equal("acc1", state?.ActiveProfile);
    }

    [Fact]
    public async Task SwitchSavesPreviousProfileAndReplacesLiveAuth()
    {
        AddProfiles("acc1", "acc2");
        await _service.CaptureCurrentAuthAsProfileAsync("acc1", CancellationToken.None);
        File.WriteAllText(_layout.AuthJsonPath, "{\"OPENAI_API_KEY\":\"refreshed-acc1\"}");
        Directory.CreateDirectory(_layout.ProfileDirectory("acc2"));
        File.WriteAllText(_layout.ProfileAuthPath("acc2"), "{\"OPENAI_API_KEY\":\"acc2-secret\"}");

        var result = await _service.SwitchToAsync("acc2", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("{\"OPENAI_API_KEY\":\"acc2-secret\"}", File.ReadAllText(_layout.AuthJsonPath));
        Assert.Equal("{\"OPENAI_API_KEY\":\"refreshed-acc1\"}", ReadProfileAuthText("acc1"));
        Assert.True(_processService.StopCalled);
        Assert.True(_processService.LaunchCalled);
        Assert.NotNull(result.BackupDirectory);
        Assert.True(File.Exists(Path.Combine(result.BackupDirectory!, "auth.dpapi")));
        Assert.False(File.Exists(Path.Combine(result.BackupDirectory!, "auth.json")));
    }

    [Fact]
    public async Task SwitchLaunchFailureRollsBackLiveAuthAndActiveMarker()
    {
        AddProfiles("acc1", "acc2");
        await _service.CaptureCurrentAuthAsProfileAsync("acc1", CancellationToken.None);
        File.WriteAllText(_layout.AuthJsonPath, "{\"OPENAI_API_KEY\":\"refreshed-acc1\"}");
        Directory.CreateDirectory(_layout.ProfileDirectory("acc2"));
        File.WriteAllText(_layout.ProfileAuthPath("acc2"), "{\"OPENAI_API_KEY\":\"acc2-secret\"}");
        _processService.Reset();
        _processService.ThrowOnLaunch = true;

        var result = await _service.SwitchToAsync("acc2", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("восстановлен", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("{\"OPENAI_API_KEY\":\"refreshed-acc1\"}", File.ReadAllText(_layout.AuthJsonPath));
        Assert.Equal("acc1", _service.ReadActiveProfile());
    }

    [Fact]
    public async Task FailedLaunchDoesNotChangeAuthBackUnderAProcessThatCannotBeStopped()
    {
        AddProfiles("a", "b");
        Assert.True((await _service.CaptureCurrentAuthAsProfileAsync("a", default)).Success);
        File.WriteAllText(_layout.ProfileAuthPath("b"), """{"OPENAI_API_KEY":"fixture-b"}""");
        _processService.Reset();
        _processService.ThrowOnLaunch = true;
        _processService.FailStopAfterLaunch = true;

        var result = await _service.SwitchToAsync("b", default);

        Assert.False(result.Success);
        Assert.Contains("Не удалось остановить", result.Message);
        Assert.Equal("b", _service.ReadActiveProfile());
        Assert.Equal("""{"OPENAI_API_KEY":"fixture-b"}""", File.ReadAllText(_layout.AuthJsonPath));
        Assert.True(_service.VerifyAuthBackup(result.BackupDirectory!));
    }

    [Fact]
    public async Task SwitchRefusesCorruptActiveProfileMarkerBeforeChangingAuth()
    {
        AddProfiles("acc2");
        Directory.CreateDirectory(_layout.ProfileDirectory("acc2"));
        File.WriteAllText(_layout.ProfileAuthPath("acc2"), "{\"OPENAI_API_KEY\":\"acc2-secret\"}");
        Directory.CreateDirectory(_layout.ProfilesDirectory);
        File.WriteAllText(_layout.ActiveProfilePath, "{\"activeProfile\":\"..\\\\outside\",\"lastSwitchUtc\":\"2026-05-14T00:00:00Z\"}");

        var result = await _service.SwitchToAsync("acc2", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("профил", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("{\"OPENAI_API_KEY\":\"live-secret\"}", File.ReadAllText(_layout.AuthJsonPath));
        Assert.False(_processService.StopCalled);
        Assert.False(_processService.LaunchCalled);
    }

    [Fact]
    public async Task PrepareCleanLoginBacksUpSavesActiveProfileAndRemovesLiveAuth()
    {
        AddProfiles("acc3");
        await _service.CaptureCurrentAuthAsProfileAsync("acc3", CancellationToken.None);
        File.WriteAllText(_layout.AuthJsonPath, "{\"OPENAI_API_KEY\":\"refreshed-acc3\"}");
        _processService.Reset();

        var result = await _service.PrepareCleanLoginAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("чистого входа", result.Message);
        Assert.False(File.Exists(_layout.AuthJsonPath));
        Assert.Null(_service.ReadActiveProfile());
        Assert.Equal("{\"OPENAI_API_KEY\":\"refreshed-acc3\"}", ReadProfileAuthText("acc3"));
        Assert.True(_processService.StopCalled);
        Assert.True(_processService.LaunchCalled);
        Assert.NotNull(result.BackupDirectory);
        Assert.True(File.Exists(Path.Combine(result.BackupDirectory!, "auth.dpapi")));
    }

    [Fact]
    public async Task FailedCleanLoginRestoresAuthAndProfileMarker()
    {
        AddProfiles("acc1");
        Assert.True((await _service.CaptureCurrentAuthAsProfileAsync("acc1", default)).Success);
        var before = File.ReadAllBytes(_layout.AuthJsonPath);
        _processService.ThrowOnLaunch = true;

        var result = await _service.PrepareCleanLoginAsync(default);

        Assert.False(result.Success);
        Assert.Equal(before, File.ReadAllBytes(_layout.AuthJsonPath));
        Assert.Equal("acc1", _service.ReadActiveProfile());
        Assert.True(_service.VerifyAuthBackup(result.BackupDirectory!));
    }

    [Fact]
    public async Task RestoringDifferentAuthCannotOverwritePreviousProfileOnNextSwitch()
    {
        AddProfiles("a", "b");
        const string a = """{"OPENAI_API_KEY":"fixture-a"}""";
        const string b = """{"OPENAI_API_KEY":"fixture-b"}""";
        File.WriteAllText(_layout.AuthJsonPath, a);
        Assert.True((await _service.CaptureCurrentAuthAsProfileAsync("a", default)).Success);
        var backup = await _service.CreateAccountFileBackupAsync(default);

        File.WriteAllText(_layout.AuthJsonPath, b);
        Assert.True((await _service.CaptureCurrentAuthAsProfileAsync("b", default)).Success);
        Assert.True((await _service.RestoreAuthBackupAsync(backup, default)).Success);
        Assert.Null(_service.ReadActiveProfile());

        Assert.True((await _service.SwitchToAsync("a", default)).Success);
        Assert.Equal(b, ReadProfileAuthText("b"));
    }

    [Fact]
    public async Task EnsureFileAuthPrependsSettingWithoutRemovingExistingConfig()
    {
        var message = await _service.EnsureFileAuthConfigAsync(CancellationToken.None);
        var config = File.ReadAllText(_layout.ConfigTomlPath);

        Assert.Contains("Добавлено", message);
        Assert.StartsWith("cli_auth_credentials_store = \"file\"", config);
        Assert.Contains("model = \"gpt-test\"", config);
        Assert.True(File.Exists(_layout.ConfigTomlPath + ".account-switcher.bak"));
    }

    [Fact]
    public async Task EnsureFileAuthCreatesConfigWhenItDoesNotExist()
    {
        File.Delete(_layout.ConfigTomlPath);

        var message = await _service.EnsureFileAuthConfigAsync(CancellationToken.None);

        Assert.Contains("Добавлено", message);
        Assert.Equal(
            "cli_auth_credentials_store = \"file\"" + Environment.NewLine,
            File.ReadAllText(_layout.ConfigTomlPath));
        Assert.False(File.Exists(_layout.ConfigTomlPath + ".account-switcher.bak"));
    }

    [Fact]
    public async Task RestoreLatestAuthBackupRestoresAuthJson()
    {
        var backup = await _service.CreateAccountFileBackupAsync(CancellationToken.None);
        File.WriteAllText(_layout.AuthJsonPath, "{\"OPENAI_API_KEY\":\"changed\"}");

        var result = await _service.RestoreLatestAuthBackupAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(backup, result.BackupDirectory);
        Assert.Equal("{\"OPENAI_API_KEY\":\"live-secret\"}", File.ReadAllText(_layout.AuthJsonPath));
    }

    [Fact]
    public async Task VerifyAuthBackupRejectsTamperedEncryptedData()
    {
        var backup = await _service.CreateAccountFileBackupAsync(CancellationToken.None);

        Assert.True(_service.VerifyAuthBackup(backup));

        File.WriteAllBytes(Path.Combine(backup, "auth.dpapi"), [1, 2, 3, 4]);

        Assert.False(_service.VerifyAuthBackup(backup));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task SwitchCarriesLocalProjectsAndStackToTarget(bool failLaunch, bool knownTarget)
    {
        AddProfiles("acc1", "acc2");
        static string Auth(string account)
        {
            var claims = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> {
                ["https://api.openai.com/auth"] = new { chatgpt_user_id = "user-test" }
            });
            return JsonSerializer.Serialize(new { tokens = new { account_id = account, access_token = "test-access",
                id_token = "header." + Convert.ToBase64String(claims).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".unused" } });
        }

        static string Owner(string account) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { "user-test", account }))).ToLowerInvariant();

        File.WriteAllText(_layout.AuthJsonPath, Auth("source"));
        File.WriteAllText(_layout.ProfileAuthPath("acc2"), Auth("dest"));
        var statePath = Path.Combine(_root, ".codex-global-state.json");
        var original = """
        {
          "electron-account-renderer-state-v1":{"owner":"OWNER","inactive":{"DEST":{"atoms":{"draft":"target","sidebar-custom-sections-v3":{"dest":{"sections":[{"id":"different","hostSectionIds":{"local":"server-s"},"itemKeys":["codex:project:ordinary","chatgpt:project:target"]}]}}},"globals":{"projectless-thread-ids":["t","unrelated"],"app-server-projects-migration-by-host":{"HOST":{"version":1,"threadAssignmentsMigrated":true,"threadAssignmentsReadMigrated":true}}}}}},
          "local-projects":{"ordinary":{"id":"ordinary","rootPaths":["D:/a"]},"in-stack":{"id":"in-stack","rootPaths":["D:/b"]},"cloud":{"id":"cloud","chatGptBacking":{},"rootPaths":[]}},
          "thread-project-assignments":{"t":{"projectKind":"local","projectId":"in-stack"}},
          "electron-persisted-atom-state":{"draft":"private","unified-sidebar-project-order-v1":["codex:project:ordinary","codex:project:in-stack","chatgpt:project:external"],
            "sidebar-custom-sections-v3":{"source":{"sections":[{"id":"s","name":"Tasks","hostSectionIds":{"local":"server-s"},"itemKeys":["codex:project:in-stack","codex:thread:local:t","chatgpt:project:external"]}],"sectionOrder":["custom:s"]}}}
        }
        """.Replace("OWNER", Owner("source")).Replace("DEST", Owner("dest"))
            .Replace("HOST", JsonEncodedText.Encode("local:" + _root).ToString());
        if (!knownTarget)
        {
            var firstVisit = System.Text.Json.Nodes.JsonNode.Parse(original)!;
            firstVisit["electron-account-renderer-state-v1"]!["inactive"]!.AsObject().Clear();
            original = firstVisit.ToJsonString();
        }
        File.WriteAllText(statePath, original);
        _processService.ThrowOnLaunch = failLaunch;
        var result = await _service.SwitchToAsync("acc2", CancellationToken.None);
        Assert.Equal(!failLaunch, result.Success);
        if (failLaunch)
        {
            Assert.Equal(original, File.ReadAllText(statePath));
            return;
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
        var target = doc.RootElement.GetProperty("electron-account-renderer-state-v1").GetProperty("inactive").GetProperty(Owner("dest"));
        var projects = target.GetProperty("globals").GetProperty("local-projects");
        Assert.True(projects.TryGetProperty("ordinary", out _));
        Assert.True(projects.TryGetProperty("in-stack", out _));
        Assert.False(projects.TryGetProperty("cloud", out _));
        Assert.Equal("in-stack", target.GetProperty("globals").GetProperty("thread-project-assignments").GetProperty("t").GetProperty("projectId").GetString());
        var stack = target.GetProperty("atoms").GetProperty("sidebar-custom-sections-v3").GetProperty("dest").GetProperty("sections")[0];
        var projectOrder = target.GetProperty("atoms").GetProperty("unified-sidebar-project-order-v1");
        Assert.Equal(["codex:project:ordinary", "codex:project:in-stack"], projectOrder.EnumerateArray().Select(item => item.GetString()));
        Assert.DoesNotContain("external", target.GetRawText());
        if (!knownTarget)
        {
            Assert.False(target.GetProperty("atoms").TryGetProperty("draft", out _));
            Assert.Equal("s", stack.GetProperty("id").GetString());
            Assert.Equal(2, stack.GetProperty("itemKeys").GetArrayLength());
            return;
        }
        Assert.Equal("target", target.GetProperty("atoms").GetProperty("draft").GetString());
        Assert.Equal("different", stack.GetProperty("id").GetString());
        Assert.Equal(new[] { "codex:project:in-stack", "codex:thread:local:t", "chatgpt:project:target" }, stack.GetProperty("itemKeys").EnumerateArray().Select(x => x.GetString()));
        var globals = target.GetProperty("globals");
        Assert.Equal(new[] { "unrelated" }, globals.GetProperty("projectless-thread-ids").EnumerateArray().Select(x => x.GetString()));
        var migration = globals.GetProperty("app-server-projects-migration-by-host").GetProperty("local:" + _root);
        Assert.False(migration.GetProperty("threadAssignmentsMigrated").GetBoolean());
        Assert.Equal("t", migration.GetProperty("pendingThreadAssignmentIds")[0].GetString());
    }


    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("capture")]
    [InlineData("restore")]
    [InlineData("database")]
    public async Task ReconnectingAnEmptySidebarRecoversProjectsFromAnotherSnapshot(string operation)
    {
        AddProfiles("current");
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"https://api.openai.com/auth":{"chatgpt_user_id":"fixture"}}""")).TrimEnd('=');
        var auth = JsonSerializer.Serialize(new { tokens = new { account_id = "current", access_token = "test-access", id_token = $"h.{payload}.s" } });
        File.WriteAllText(_layout.AuthJsonPath, auth);
        File.WriteAllText(_layout.ProfileAuthPath("current"), auth);
        static string Owner(string id) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { "fixture", id }))).ToLowerInvariant();
        var path = Path.Combine(_root, ".codex-global-state.json");
        File.WriteAllText(path, """
            {"electron-persisted-atom-state":{"draft":"keep"},"electron-account-renderer-state-v1":{"owner":"ACTIVE","inactive":{"DONOR":{
            "atoms":{"sidebar-custom-sections-v3":{"old":{"sections":[{"id":"stack","name":"Work","itemKeys":["codex:project:local-a","chatgpt:project:skip"]}]}}},
            "globals":{"local-projects":{"local-a":{"id":"local-a","name":"Tools","rootPaths":["X:/tools"]}},"thread-project-assignments":{"t":{"projectKind":"local","projectId":"local-a"}}}}}}}
            """.Replace("ACTIVE", Owner("current")).Replace("DONOR", Owner("old")));
        if (operation == "database")
        {
            var empty = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            empty["electron-account-renderer-state-v1"]!["inactive"]!.AsObject().Clear();
            File.WriteAllText(path, empty.ToJsonString());
            using var database = new Microsoft.Data.Sqlite.SqliteConnection("Pooling=False;Data Source=" + Path.Combine(_root, "state_5.sqlite"));
            database.Open();
            using var cmd = database.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE projects(id,name,metadata,position,created_at_ms,updated_at_ms);
                CREATE TABLE project_roots(project_id,position,path);
                CREATE TABLE project_idempotency_keys(key,project_id,created_at_ms);
                CREATE TABLE threads(id,project_id,thread_section_id,archived,section_position,section_entered_at_ms,is_pinned);
                CREATE TABLE thread_sections(id,name,appearance);
                INSERT INTO projects VALUES ('server-p','Tools','{}',0,1,2),('cloud','Private','{"codex.chatGptBacking":"cloud"}',1,1,2);
                INSERT INTO project_roots VALUES ('server-p',0,'X:/tools');
                INSERT INTO project_idempotency_keys VALUES ('local-a','server-p',1);
                INSERT INTO threads VALUES ('t','server-p','s',0,0,0,1);
                INSERT INTO thread_sections VALUES ('s','Work',NULL);
                """;
            cmd.ExecuteNonQuery();
        }
        var result = operation switch
        {
            "switch" or "database" => await _service.SwitchToAsync("current", default),
            "capture" => await _service.CaptureCurrentAuthAsProfileAsync("current", default),
            _ => await _service.RestoreAuthBackupAsync(await _service.CreateAccountFileBackupAsync(default), default)
        };
        Assert.True(result.Success);
        using var state = JsonDocument.Parse(File.ReadAllText(path));
        var root = state.RootElement;
        Assert.Equal("Tools", root.GetProperty("local-projects").GetProperty("local-a").GetProperty("name").GetString());
        Assert.Equal("local-a", root.GetProperty("thread-project-assignments").GetProperty("t").GetProperty("projectId").GetString());
        var atoms = root.GetProperty("electron-persisted-atom-state");
        Assert.Equal("keep", atoms.GetProperty("draft").GetString());
        var stack = atoms.GetProperty("sidebar-custom-sections-v3").GetProperty("current").GetProperty("sections")[0];
        Assert.False(root.GetProperty("local-projects").TryGetProperty("cloud", out _));
        var expectedKey = operation == "database" ? "codex:thread:local:t" : "codex:project:local-a";
        Assert.Equal(new[] { expectedKey }, stack.GetProperty("itemKeys").EnumerateArray().Select(x => x.GetString()));
    }

    private void AddProfiles(params string[] names)
    {
        Directory.CreateDirectory(_layout.ProfilesDirectory);
        var profiles = names.Select(name => new ProfileDefinition(name, name)).ToArray();
        File.WriteAllText(
            Path.Combine(_layout.ProfilesDirectory, "profiles.json"),
            JsonSerializer.Serialize(new ProfileRegistry(profiles)));
        foreach (var name in names)
        {
            Directory.CreateDirectory(_layout.ProfileDirectory(name));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerScopedSectionsRecoverMissingLocalItems(bool reconnect)
    {
        AddProfiles("a", "b");
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"https://api.openai.com/auth":{"chatgpt_user_id":"fixture"}}""")).TrimEnd('=');
        string Auth(string id) => JsonSerializer.Serialize(new { tokens = new { account_id = id, access_token = "test-access", id_token = $"h.{payload}.x" } });
        static string Owner(string id) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { "fixture", id }))).ToLowerInvariant();
        File.WriteAllText(_layout.AuthJsonPath, Auth(reconnect ? "b" : "a"));
        File.WriteAllText(_layout.ProfileAuthPath("b"), Auth("b"));
        var path = Path.Combine(_root, ".codex-global-state.json");
        var fixture = """
            {"electron-renderer-content-owner":"ACTIVE","local-projects":{"p":{"id":"p","rootPaths":["X:/p"]}},
             "electron-owner-atoms:A":{"draft":"private","sidebar-custom-sections-v3":{"a":{"sections":[{"id":"one","hostSectionIds":{"local":"s"},"name":"Work","itemKeys":["codex:project:p","codex:thread:local:t","chatgpt:project:cloud"]}]}}},
             "electron-owner-atoms:B":{"draft":"keep","sidebar-custom-sections-v3":{"b":{"sections":[{"id":"two","hostSectionIds":{"local":"s"},"name":"Work","itemKeys":["chatgpt:project:mine"]}]}}}}
            """.Replace("ACTIVE",Owner(reconnect ? "b" : "a")).Replace("atoms:A","atoms:"+Owner("a")).Replace("atoms:B","atoms:"+Owner("b"));
        File.WriteAllText(path, fixture);
        var result = await _service.SwitchToAsync("b", default);
        Assert.True(result.Success);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var dest = doc.RootElement.GetProperty("electron-owner-atoms:"+Owner("b"));
        var sections = dest.GetProperty("sidebar-custom-sections-v3").GetProperty("b").GetProperty("sections");
        Assert.Equal(1, sections.GetArrayLength());
        Assert.Equal("two", sections[0].GetProperty("id").GetString());
        Assert.Equal(new[] {"codex:project:p","codex:thread:local:t","chatgpt:project:mine"}, sections[0].GetProperty("itemKeys").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("keep", dest.GetProperty("draft").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingTransfersUnreadStateAndReadClears(bool emptySource)
    {
        AddProfiles("a", "b");
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"https://api.openai.com/auth":{"chatgpt_user_id":"fixture"}}""")).TrimEnd('=');
        string Auth(string id) => JsonSerializer.Serialize(new { tokens = new { account_id = id, access_token = "test-access", id_token = $"h.{payload}.x" } });
        static string Identity(string id) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { "chatgpt", id, "fixture" }))).ToLowerInvariant();
        File.WriteAllText(_layout.AuthJsonPath, Auth("a"));
        File.WriteAllText(_layout.ProfileAuthPath("b"), Auth("b"));
        var ids = emptySource ? Array.Empty<string>() : new[] { "unread-chat" };
        var state = new { version = 1, unreadByIdentity = new Dictionary<string, object>
        {
            [Identity("a")] = new Dictionary<string, string[]> { ["local:home"] = ids, ["remote:server"] = ["remote-a"] },
            [Identity("b")] = new Dictionary<string, string[]> { ["local:home"] = ["already-read"], ["remote:server"] = ["remote-b"] }
        }};
        var path = Path.Combine(_root, ".codex-global-state.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> { ["electron-thread-read-state-v1"] = state }));
        var result = await _service.SwitchToAsync("b", default);
        Assert.True(result.Success);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var target = document.RootElement.GetProperty("electron-thread-read-state-v1").GetProperty("unreadByIdentity").GetProperty(Identity("b"));
        Assert.Equal(ids, target.GetProperty("local:home").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("remote-b", target.GetProperty("remote:server")[0].GetString());
        Assert.True(File.Exists(Path.Combine(result.BackupDirectory!, "sidebar.dpapi")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchUsesSqliteUnreadStateAndRollsItBackOnLaunchFailure(bool failLaunch)
    {
        AddProfiles("a", "b");
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            """{"https://api.openai.com/auth":{"chatgpt_user_id":"fixture"}}""")).TrimEnd('=');
        string Auth(string account) => JsonSerializer.Serialize(new { tokens = new { account_id = account, access_token = "test-access", id_token = $"h.{payload}.x" } });
        static string Identity(string account) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { "chatgpt", account, "fixture" }))).ToLowerInvariant();
        File.WriteAllText(_layout.AuthJsonPath, Auth("a"));
        File.WriteAllText(_layout.ProfileAuthPath("a"), Auth("a"));
        File.WriteAllText(_layout.ProfileAuthPath("b"), Auth("b"));

        var state = """{"version":1,"unreadByIdentity":{"A":{"LOCAL-HOST":["current"],"durable:a":["cloud-a"],"local:other-host":["owned-by-a"]},"B":{"LOCAL-HOST":["stale"],"durable:b":["cloud-b"],"local:other-host":["owned-by-b"]}}}"""
            .Replace("LOCAL-HOST", SqliteRendererState.StandardLocalHost).Replace("\"A\"", $"\"{Identity("a")}\"").Replace("\"B\"", $"\"{Identity("b")}\"");
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Pooling=False;Data Source=" + Path.Combine(_root, ".codex-global-state.sqlite"));
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version=1; CREATE TABLE settings(scope TEXT,key TEXT,value TEXT,PRIMARY KEY(scope,key)); INSERT INTO settings VALUES('global','electron-thread-read-state-v1',$state),('other','electron-thread-read-state-v1','untouched')";
        command.Parameters.AddWithValue("$state", state);
        command.ExecuteNonQuery();

        _processService.ThrowOnLaunch = failLaunch;
        var result = await _service.SwitchToAsync("b", default);
        Assert.Equal(!failLaunch, result.Success);
        command.CommandText = "SELECT value FROM settings WHERE scope='global'";
        var stored = (string)command.ExecuteScalar()!;
        if (failLaunch)
        {
            Assert.Equal(state, stored);
            Assert.Equal(Auth("a"), File.ReadAllText(_layout.AuthJsonPath));
            Assert.True(File.Exists(Path.Combine(result.BackupDirectory!, "renderer-state.dpapi")));
            return;
        }

        using var doc = JsonDocument.Parse(stored);
        var target = doc.RootElement.GetProperty("unreadByIdentity").GetProperty(Identity("b"));
        Assert.Equal("current", target.GetProperty(SqliteRendererState.StandardLocalHost)[0].GetString());
        Assert.Equal("cloud-b", target.GetProperty("durable:b")[0].GetString());
        Assert.Equal("owned-by-b", target.GetProperty("local:other-host")[0].GetString());

        // A read action in B must carry back to A, even when that leaves no unread IDs.
        command.CommandText = "UPDATE settings SET value=$state WHERE scope='global'";
        var mutated = System.Text.Json.Nodes.JsonNode.Parse(stored)!;
        mutated["unreadByIdentity"]![Identity("b")]![SqliteRendererState.StandardLocalHost] = new System.Text.Json.Nodes.JsonArray();
        command.Parameters["$state"].Value = mutated.ToJsonString();
        command.ExecuteNonQuery();
        Assert.True((await _service.SwitchToAsync("a", default)).Success);
        command.CommandText = "SELECT value FROM settings WHERE scope='global'";
        using var roundtrip = JsonDocument.Parse((string)command.ExecuteScalar()!);
        var source = roundtrip.RootElement.GetProperty("unreadByIdentity").GetProperty(Identity("a"));
        Assert.Equal(0, source.GetProperty(SqliteRendererState.StandardLocalHost).GetArrayLength());
        Assert.Equal("cloud-a", source.GetProperty("durable:a")[0].GetString());
        command.CommandText = "SELECT value FROM settings WHERE scope='other'";
        Assert.Equal("untouched", command.ExecuteScalar());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SqliteSectionsTransferWithoutOverwritingOtherAccountAtoms(bool failLaunch)
    {
        AddProfiles("a", "b");
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            """{"https://api.openai.com/auth":{"chatgpt_user_id":"fixture"}}""")).TrimEnd('=');
        string Auth(string account) => JsonSerializer.Serialize(new { tokens = new { account_id = account, access_token = "test-access", id_token = $"h.{payload}.x" } });
        static string Owner(string account) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { "fixture", account }))).ToLowerInvariant();
        File.WriteAllText(_layout.AuthJsonPath, Auth("a"));
        File.WriteAllText(_layout.ProfileAuthPath("b"), Auth("b"));
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Pooling=False;Data Source=" + Path.Combine(_root, ".codex-global-state.sqlite"));
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA user_version=1;
            CREATE TABLE settings(scope TEXT,key TEXT,value TEXT,PRIMARY KEY(scope,key)) WITHOUT ROWID;
            INSERT INTO settings VALUES
                ('global','electron-renderer-content-owner',$owner),
                ('global','local-projects','{"p1":{"id":"p1","rootPaths":["X:/p1"]},"p2":{"id":"p2","rootPaths":["X:/p2"]}}'),
                ('global',$a,'{}'),
                ($a,'sidebar-custom-sections-v3','{"a":{"sections":[{"id":"s","name":"Local","hostSectionIds":{"local":"s"},"itemKeys":["codex:thread:local:t","chatgpt:project:private-a"]}]}}'),
                ($a,'unified-sidebar-project-order-v1','["codex:project:p2","chatgpt:project:private-a","codex:project:p1"]'),
                ($b,'unified-sidebar-project-order-v1','["chatgpt:project:private-b","codex:project:p1"]'),
                ($b,'unrelated-owner-atom','"keep"');
            """;
        command.Parameters.AddWithValue("$owner", JsonSerializer.Serialize(Owner("a")));
        command.Parameters.AddWithValue("$a", "electron-owner-atoms:" + Owner("a"));
        command.Parameters.AddWithValue("$b", "electron-owner-atoms:" + Owner("b"));
        command.ExecuteNonQuery();
        _processService.ThrowOnLaunch = failLaunch;
        Assert.Equal(!failLaunch, (await _service.SwitchToAsync("b", default)).Success);
        command.CommandText = "SELECT value FROM settings WHERE scope=$b AND key='sidebar-custom-sections-v3'";
        var sections = command.ExecuteScalar();
        command.CommandText = "SELECT value FROM settings WHERE scope='global' AND key=$b";
        if (failLaunch)
        {
            Assert.Null(sections);
            Assert.Null(command.ExecuteScalar());
            Assert.Equal(Auth("a"), File.ReadAllText(_layout.AuthJsonPath));
        }
        else
        {
            Assert.Equal("{}", command.ExecuteScalar());
            using var dest = JsonDocument.Parse((string)sections!);
            var items = dest.RootElement.GetProperty("b").GetProperty("sections")[0].GetProperty("itemKeys");
            Assert.Equal("codex:thread:local:t", Assert.Single(items.EnumerateArray()).GetString());
        }
        command.CommandText = "SELECT value FROM settings WHERE scope=$b AND key='unrelated-owner-atom'";
        Assert.Equal("\"keep\"", command.ExecuteScalar());
        command.CommandText = "SELECT value FROM settings WHERE scope=$b AND key='unified-sidebar-project-order-v1'";
        using var order = JsonDocument.Parse((string)command.ExecuteScalar()!);
        var expectedOrder = failLaunch ? new[] { "chatgpt:project:private-b", "codex:project:p1" }
            : ["codex:project:p2", "codex:project:p1", "chatgpt:project:private-b"];
        Assert.Equal(expectedOrder, order.RootElement.EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public async Task EverySwitchFindsProjectsCreatedAfterThePreviousScanOnTheFirstTry()
    {
        AddProfiles("source", "target");
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"https://api.openai.com/auth":{"chatgpt_user_id":"test"}}""")).TrimEnd('=');
        string Auth(string account) => JsonSerializer.Serialize(new { tokens = new { account_id = account, access_token = "test-access", id_token = $"x.{payload}.x" } });
        static string Owner(string account) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { "test", account }))).ToLowerInvariant();
        File.WriteAllText(_layout.AuthJsonPath, Auth("source"));
        File.WriteAllText(_layout.ProfileAuthPath("source"), Auth("source"));
        File.WriteAllText(_layout.ProfileAuthPath("target"), Auth("target"));
        var path = Path.Combine(_root, ".codex-global-state.json");
        var initial = """{"electron-account-renderer-state-v1":{"owner":"OWNER","inactive":{}},"electron-persisted-atom-state":{}}""";
        File.WriteAllText(path, initial.Replace("OWNER", Owner("source")));
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Pooling=False;Data Source=" + Path.Combine(_root, "state_5.sqlite"));
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA wal_autocheckpoint=0;
            CREATE TABLE projects(id,name,metadata,position,created_at_ms,updated_at_ms);
            CREATE TABLE project_roots(project_id,position,path);
            CREATE TABLE project_idempotency_keys(key,project_id,created_at_ms);
            CREATE TABLE threads(id,project_id);
            """;
        sql.ExecuteNonQuery();
        Assert.True((await _service.SwitchToAsync("source", default)).Success);

        // The UI has saved one project; the other only exists in committed WAL
        // pages. The app-server assigned it a new ID with no legacy import key.
        var active = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        active["local-projects"] = System.Text.Json.Nodes.JsonNode.Parse("""{"new-ui":{"id":"new-ui","name":"New UI","rootPaths":["X:/ui"]}}""");
        active["electron-persisted-atom-state"]!["sidebar-custom-sections-v3"] = System.Text.Json.Nodes.JsonNode.Parse(
            """{"source":{"sections":[{"id":"s","name":"Today","itemKeys":["codex:project:new-db","codex:project:new-ui"]}]}}""");
        active["thread-project-assignments"] = System.Text.Json.Nodes.JsonNode.Parse("""{"ui-assignment":{"projectKind":"local","projectId":"new-db"}}""");
        File.WriteAllText(path, active.ToJsonString());
        sql.CommandText = """
            BEGIN;
            INSERT INTO projects VALUES ('new-db','New DB','{}',0,1,2);
            INSERT INTO project_roots VALUES ('new-db',0,'X:/db');
            INSERT INTO threads VALUES ('new-chat','new-db');
            COMMIT;
            """;
        sql.ExecuteNonQuery();
        Assert.True((await _service.SwitchToAsync("target", default)).Success);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var dest = doc.RootElement.GetProperty("electron-account-renderer-state-v1").GetProperty("inactive").GetProperty(Owner("target")).GetProperty("globals");
        Assert.Equal(2, dest.GetProperty("local-projects").EnumerateObject().Count());
        Assert.Equal("X:/ui", dest.GetProperty("local-projects").GetProperty("new-ui").GetProperty("rootPaths")[0].GetString());
        Assert.Equal("X:/db", dest.GetProperty("local-projects").GetProperty("new-db").GetProperty("rootPaths")[0].GetString());
        Assert.Equal("new-db", dest.GetProperty("thread-project-assignments").GetProperty("new-chat").GetProperty("projectId").GetString());
        Assert.Equal("new-db", dest.GetProperty("thread-project-assignments").GetProperty("ui-assignment").GetProperty("projectId").GetString());
        var target = doc.RootElement.GetProperty("electron-account-renderer-state-v1").GetProperty("inactive").GetProperty(Owner("target"));
        var items = target.GetProperty("atoms").GetProperty("sidebar-custom-sections-v3").GetProperty("target").GetProperty("sections")[0].GetProperty("itemKeys");
        Assert.Equal(new[] { "codex:project:new-db", "codex:project:new-ui" }, items.EnumerateArray().Select(x => x.GetString()));
    }

    private string ReadProfileAuthText(string profileName)
    {
        return System.Text.Encoding.UTF8.GetString(new ProfileCredentialStore(_layout, _fileSystem).Read(profileName));
    }

    private sealed class FakeProcessService : ICodexProcessService
    {
        public bool StopCalled { get; private set; }
        public bool LaunchCalled { get; private set; }
        public bool ThrowOnLaunch { get; set; }
        public bool FailStopAfterLaunch { get; set; }
        public bool FailStop { get; set; }
        public Action? OnStop { get; set; }
        public Action? OnLaunch { get; set; }
        public string? InstalledDesktopVersion { get; set; }
        public string? GetInstalledDesktopVersion() => InstalledDesktopVersion;

        public bool Running { get; set; }
        public IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses() => Running ? [new("Codex", 1, "fixture")] : [];

        public Task StopCodexAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            StopCalled = true;
            OnStop?.Invoke();
            if (FailStop) throw new TimeoutException("Fixture process is still running.");
            if (FailStopAfterLaunch && LaunchCalled) throw new TimeoutException("Fixture process is still running.");
            return Task.CompletedTask;
        }

        public Task LaunchCodexAsync(CancellationToken cancellationToken)
        {
            LaunchCalled = true;
            OnLaunch?.Invoke();
            if (ThrowOnLaunch)
            {
                throw new InvalidOperationException("Synthetic launch failure.");
            }
            return Task.CompletedTask;
        }

        public void Reset()
        {
            StopCalled = false;
            LaunchCalled = false;
            ThrowOnLaunch = false;
        }
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }
}
