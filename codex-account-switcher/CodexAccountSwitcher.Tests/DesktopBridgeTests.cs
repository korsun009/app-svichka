using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;

namespace CodexAccountSwitcher.Tests;

public sealed class DesktopBridgeTests : IDisposable
{
    private readonly string _root;
    private readonly string _databasePath;

    public DesktopBridgeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "codex-switcher-bridge-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_root, "sessions"));
        File.WriteAllText(Path.Combine(_root, "config.toml"), "model = \"test\"");
        _databasePath = Path.Combine(_root, "app", "switcher.db");
    }

    [Fact]
    public async Task ScheduledLogCleanupPrunesOnStartupAndRepeatedlyUntilCancelled()
    {
        var database = new SqliteAppDatabase(_databasePath);
        var old = DateTimeOffset.UtcNow.AddDays(-14);
        database.RecordOperation(OperationEvent.OpenCodex, OperationResult.Success, old);
        database.RecordOperation(OperationEvent.LimitsRefresh, OperationResult.Success);
        using var sql = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_databasePath};Pooling=False");
        sql.Open();
        using var count = sql.CreateCommand();
        count.CommandText = "select count(*) from OperationLogs";
        Assert.Equal(2L, count.ExecuteScalar());
        using var lifetime = new CancellationTokenSource();
        using var tick = new SemaphoreSlim(0);
        var repeatFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cycles = 0;
        async ValueTask<bool> WaitForTick(CancellationToken token)
        {
            if (++cycles == 2) repeatFinished.SetResult();
            await tick.WaitAsync(token);
            return true;
        }
        var worker = DiagnosticLogWorker.RunAsync(database, lifetime.Token, WaitForTick);
        try
        {
            Assert.Equal(1L, count.ExecuteScalar());
            database.RecordOperation(OperationEvent.OpenCodex, OperationResult.Success, old);
            Assert.Equal(2L, count.ExecuteScalar());
            tick.Release();
            await repeatFinished.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(1L, count.ExecuteScalar());
        }
        finally
        {
            await lifetime.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
        database.RecordOperation(OperationEvent.OpenCodex, OperationResult.Success, old);
        Assert.Equal(2L, count.ExecuteScalar());
    }

    [Fact]
    public async Task NotificationTimeoutSurvivesRestartAndRejectsInvalidDurations()
    {
        async Task<int> Read() => JsonSerializer.SerializeToElement((await CreateServer().HandleLineAsync(
            """{"id":"read","command":"getSettings"}""", default)).Data).GetProperty("notificationSeconds").GetInt32();
        Assert.Equal(20, await Read());
        var server = CreateServer();
        var saved = await server.HandleLineAsync("""{"id":"save","command":"setNotificationSeconds","payload":{"seconds":7}}""", default);
        Assert.True(saved.Ok, saved.Error);
        foreach (var seconds in new[] { "0", "601", "1.5" })
            Assert.False((await server.HandleLineAsync($$"""{"id":"bad","command":"setNotificationSeconds","payload":{"seconds":{{seconds}}} }""", default)).Ok);
        Assert.Equal(7, await Read());
    }

    [Fact]
    public async Task WindowPreferencesDefaultToNormalExitAndInvalidRecordDoesNotOverwriteThem()
    {
        var server = CreateServer();
        var initial = await server.HandleLineAsync("""{"id":"read","command":"getSettings"}""", default);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var initialWindow = JsonSerializer.SerializeToElement(initial.Data, options).GetProperty("windowBehavior");
        Assert.False(initialWindow.GetProperty("startAtLogin").GetBoolean());
        Assert.Equal("window", initialWindow.GetProperty("loginMode").GetString());
        Assert.Equal("quit", initialWindow.GetProperty("closeAction").GetString());

        var enabled = await server.HandleLineAsync("""
            {"id":"write","command":"setWindowBehavior","payload":{"startAtLogin":true,"loginMode":"tray","closeAction":"tray"}}
            """, default);
        var invalid = await server.HandleLineAsync("""
            {"id":"write","command":"setWindowBehavior","payload":{"startAtLogin":false,"loginMode":"tray","closeAction":"hiddenForever"}}
            """, default);
        var reloaded = await CreateServer().HandleLineAsync("""{"id":"read","command":"getSettings"}""", default);
        Assert.True(enabled.Ok, enabled.Error);
        Assert.False(invalid.Ok);
        Assert.Equal(JsonSerializer.Serialize(enabled.Data, options),
            JsonSerializer.SerializeToElement(reloaded.Data, options).GetProperty("windowBehavior").GetRawText());
    }

    [Fact]
    public async Task ShutdownPreparationWaitsForTheAccountTransaction()
    {
        var database = new SqliteAppDatabase(_databasePath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<DesktopBridgeResponse> request;
        await using (var transaction = await ApplicationOperationGate.AcquireAsync(database, timeout.Token))
        {
            request = CreateServer().HandleLineAsync("""{"id":"prepare","command":"prepareDesktopShutdown"}""", timeout.Token);
            Assert.False(request.IsCompleted);
        }
        var prepared = await request;
        Assert.True(prepared.Ok, prepared.Error);
        Assert.False(JsonSerializer.SerializeToElement(prepared.Data).GetProperty("pendingProfileLogin").GetBoolean());
    }

    [Fact]
    public async Task NewSwitchCancelsOnlyThePreviousRecoveryAndWaitsForTheAccountLock()
    {
        var database = new SqliteAppDatabase(_databasePath);
        var secondProcessDatabase = new SqliteAppDatabase(_databasePath);
        var first = await ApplicationOperationGate.AcquireAsync(database, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<FileStream> next;
        try
        {
            await using var observing = new SwitchRecovery(database, timeout.Token);
            SwitchRecovery.Supersede(secondProcessDatabase, () => false);
            observing.CheckBeforeDispatch();
            next = ApplicationOperationGate.AcquireAsync(secondProcessDatabase, timeout.Token,
                onContention: () => SwitchRecovery.Supersede(secondProcessDatabase, () => true));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(Timeout.Infinite, observing.Token));
            Assert.True(observing.IsSuperseded);
            Assert.False(next.IsCompleted);
            Assert.ThrowsAny<OperationCanceledException>(observing.CheckBeforeDispatch);
        }
        finally { await first.DisposeAsync(); }
        await using var second = await next;
        await using var newRecovery = new SwitchRecovery(secondProcessDatabase, timeout.Token);
        newRecovery.CheckBeforeDispatch();
        Assert.False(newRecovery.IsSuperseded);
    }

    [Fact]
    public void ExistingThreePointZeroDatabasePreservesOldContinuationClaims()
    {
        var database = new SqliteAppDatabase(_databasePath);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE chat_continuation_attempts DROP COLUMN operation_id;
                INSERT INTO chat_continuation_attempts VALUES ('legacy-home', x'ABCD');
                """;
            command.ExecuteNonQuery();
        }
        database = new SqliteAppDatabase(_databasePath);
        var snapshot = new ChatSessionSnapshot("first", DateTimeOffset.UtcNow, []);
        database.SaveChatSnapshot(_root, snapshot, [1], false);
        Assert.True(database.TryRecordChatContinuation(_root, "first", "chat", "turn"));
        database.ReleaseChatContinuation(_root, "different", "chat", "turn");
        Assert.False(database.TryRecordChatContinuation(_root, "first", "chat", "turn"));
        database.ReleaseChatContinuation(_root, "first", "chat", "turn");
        Assert.True(database.TryRecordChatContinuation(_root, "first", "chat", "turn"));
        using var check = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_databasePath};Pooling=False");
        check.Open();
        using var read = check.CreateCommand();
        read.CommandText = "SELECT COUNT(*) FROM chat_continuation_attempts WHERE turn_hash=x'ABCD' AND operation_id IS NULL";
        Assert.Equal(1L, read.ExecuteScalar());
    }

    [Fact]
    public async Task QueuedSwitchReportsFinalFailureWithSameOperationId()
    {
        new SqliteAppDatabase(_databasePath).SetSelectedCodexHome(_root);
        var server = CreateServer();
        var started = await server.HandleLineAsync("""{"id":"start","command":"startProfileSwitch","payload":{"name":"unknown"}}""", default);
        Assert.True(started.Ok, started.Error);
        var operation = JsonSerializer.SerializeToElement(started.Data).GetProperty("operationId").GetString();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var status = await server.HandleLineAsync(JsonSerializer.Serialize(new { id = "poll", command = "getSwitchStatus",
                payload = new { operationId = operation } }), timeout.Token);
            Assert.True(status.Ok, status.Error);
            var phase = JsonSerializer.SerializeToElement(status.Data, new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("phase").GetString();
            if (phase == "failed") break;
            Assert.Equal("starting", phase);
            await Task.Delay(10, timeout.Token);
        }
    }

    [Fact]
    public async Task ContinuationDefaultsOffAndPersistsOnlyBooleanSettings()
    {
        var server = CreateServer();
        var before = await server.HandleLineAsync("""{"id":"1","command":"getSettings"}""", default);
        Assert.Contains("\"continueActiveChats\":false", JsonSerializer.Serialize(before.Data));
        var invalid = await server.HandleLineAsync("""{"id":"2","command":"setContinueActiveChats","payload":{"enabled":"true"}}""", default);
        Assert.False(invalid.Ok);
        var changed = await server.HandleLineAsync("""{"id":"3","command":"setContinueActiveChats","payload":{"enabled":true}}""", default);
        Assert.True(changed.Ok);
        var after = await CreateServer().HandleLineAsync("""{"id":"4","command":"getSettings"}""", default);
        Assert.Contains("\"continueActiveChats\":true", JsonSerializer.Serialize(after.Data));
    }

    [Fact]
    public async Task RetentionChangesPersistAndInvalidSettingsDoNotOverwriteThem()
    {
        var database = new SqliteAppDatabase(_databasePath);
        database.SetSelectedCodexHome(_root);
        database.RecordOperation(OperationEvent.OpenCodex, OperationResult.Success, DateTimeOffset.UtcNow.AddDays(-4));
        database.RecordOperation(OperationEvent.SwitchProfile, OperationResult.Failed);
        var server = CreateServer();

        var changed = await server.HandleLineAsync("""
            {"id":"retention","command":"setRetention","payload":{"backupDays":0,"pruneManualBackups":true,"logDays":3}}
            """, default);
        var invalid = await server.HandleLineAsync("""
            {"id":"retention","command":"setRetention","payload":{"backupDays":366,"pruneManualBackups":false,"logDays":0}}
            """, default);
        var reloaded = await CreateServer().HandleLineAsync("""{"id":"settings","command":"getSettings"}""", default);

        Assert.True(changed.Ok, changed.Error);
        Assert.False(invalid.Ok);
        Assert.True(reloaded.Ok, reloaded.Error);
        var settings = JsonSerializer.SerializeToElement(reloaded.Data);
        Assert.Equal(0, settings.GetProperty("backupDays").GetInt32());
        Assert.True(settings.GetProperty("pruneManualBackups").GetBoolean());
        Assert.Equal(3, settings.GetProperty("logDays").GetInt32());
        Assert.Equal("profile.switch", Assert.Single(database.ListLogs()).Event);
    }

    [Fact]
    public async Task LogExportUsesOnlyThePublicEventFields()
    {
        var database = new SqliteAppDatabase(_databasePath);
        database.SetSelectedCodexHome(_root);
        database.RecordOperation(OperationEvent.SwitchProfile, OperationResult.Failed);
        database.RecordLaunchAttempt(CodexLaunchRoute.Activation, CodexLaunchStatus.Ready, 123);
        var path = Path.Combine(_root, "operations-Ж.jsonl");
        var exported = await CreateServer().HandleLineAsync(JsonSerializer.Serialize(new
        {
            id = "export", command = "exportLogs", payload = new { path }
        }), default);

        Assert.True(exported.Ok, exported.Error);
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        foreach (var line in lines)
        {
            using var entry = JsonDocument.Parse(line);
            Assert.Equal(["at", "event", "result"], entry.RootElement.EnumerateObject().Select(property => property.Name).Order());
        }
        Assert.Contains("codex.launch.activation.ready.123ms", lines[0]);
        Assert.Contains("profile.switch", lines[1]);
    }

    [Fact]
    public async Task RejectsMalformedAndUnknownRequests()
    {
        var server = CreateServer();

        var malformed = await server.HandleLineAsync("{bad", CancellationToken.None);
        var unknown = await server.HandleLineAsync("""{"id":"1","command":"readAuthJson"}""", CancellationToken.None);

        Assert.False(malformed.Ok);
        Assert.Equal("", malformed.Id);
        Assert.False(unknown.Ok);
        Assert.Equal("Unsupported desktop command.", unknown.Error);
    }

    [Fact]
    public async Task BootstrapReturnsOnlyMetadataAndNoCredentialContent()
    {
        var database = new SqliteAppDatabase(_databasePath);
        database.SetSelectedCodexHome(_root);
        var service = new AccountSwitcherService(CodexHomeLayout.FromHome(_root), new RealFileSystem(), new FakeProcessService(), database);
        var profile = service.AddProfile("Bridge account");
        Directory.CreateDirectory(profile.DirectoryPath);
        File.WriteAllText(CodexHomeLayout.FromHome(_root).ProfileAuthPath(profile.Name), "{\"tokens\":{\"access_token\":\"never-return-this\"}}");
        var server = new DesktopBridgeServer(database, processService: new FakeProcessService());

        var response = await server.HandleLineAsync("""{"id":"bootstrap-1","command":"bootstrap"}""", CancellationToken.None);
        var serialized = JsonSerializer.Serialize(response);

        Assert.True(response.Ok);
        Assert.Contains("Bridge account", serialized);
        Assert.DoesNotContain("never-return-this", serialized);
        Assert.DoesNotContain("access_token", serialized);
    }

    [Fact]
    public async Task SetCodexHomeValidatesAndPersistsSelectedPath()
    {
        var database = new SqliteAppDatabase(_databasePath);
        var server = new DesktopBridgeServer(database, processService: new FakeProcessService());
        var payload = JsonSerializer.Serialize(new
        {
            id = "set-home",
            command = "setCodexHome",
            payload = new { path = _root }
        });

        var response = await server.HandleLineAsync(payload, CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Equal(Path.GetFullPath(_root), database.GetSelectedCodexHome());
    }

    [Theory]
    [InlineData("createBackup")]
    [InlineData("writeInventory")]
    [InlineData("ensureFileAuth")]
    public async Task MaintenanceCommandsAreAvailableWithoutReturningCredentials(string command)
    {
        var database = new SqliteAppDatabase(_databasePath);
        database.SetSelectedCodexHome(_root);
        var server = new DesktopBridgeServer(database, processService: new FakeProcessService());

        var response = await server.HandleLineAsync(
            JsonSerializer.Serialize(new { id = command, command }),
            CancellationToken.None);
        var serialized = JsonSerializer.Serialize(response);

        Assert.True(response.Ok);
        Assert.DoesNotContain("access_token", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh_token", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiagnosticsReportOpenWindowAndAppServerSeparately(bool hasWindow)
    {
        var database = new SqliteAppDatabase(_databasePath);
        database.SetSelectedCodexHome(_root);
        var processService = new FakeProcessService([
            new CodexProcessInfo("ChatGPT", 10, @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0_x64__test\ChatGPT.exe") { HasOpenWindow = hasWindow },
            new CodexProcessInfo("codex", 11, @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0_x64__test\resources\codex.exe")
        ]);
        var server = new DesktopBridgeServer(database, processService: processService);

        var response = await server.HandleLineAsync(
            """{"id":"diagnostics","command":"getDiagnostics"}""",
            CancellationToken.None);
        var serialized = JsonSerializer.Serialize(response);

        Assert.True(response.Ok);
        Assert.Contains($"\"CodexShells\":{(hasWindow ? 1 : 0)}", serialized);
        Assert.Contains("\"CodexAppServers\":1", serialized);
    }

    [Fact]
    public async Task DiagnosticsReadManagedListenerConfiguration()
    {
        var database = new SqliteAppDatabase(_databasePath);
        database.SetSelectedCodexHome(_root);
        database.ConfigureApi(true, 8766);
        var server = new DesktopBridgeServer(database, processService: new FakeProcessService());

        var response = await server.HandleLineAsync(
            """{"id":"diagnostics-remote","command":"getDiagnostics"}""",
            CancellationToken.None);
        var serialized = JsonSerializer.Serialize(response);

        Assert.True(response.Ok);
        Assert.Contains("\"RemoteApiConfigured\":true", serialized);
        Assert.DoesNotContain("configured-without-exposing-value", serialized);
    }

    [Fact]
    public async Task RemoteConnectionsNeverReturnPlaintextToken()
    {
        var server = CreateServer();
        var token = "svd_" + new string('a',32) + "_" + new string('x',43);

        var created = await server.HandleLineAsync(
            JsonSerializer.Serialize(new
            {
                id = "connection",
                command = "createRemoteConnection",
                payload = new { displayName = "Gateway", groups = new[]{"runtime"}, access = "read", endpoint = "https://gateway.example", token }
            }),
            CancellationToken.None);
        var listed = await server.HandleLineAsync(
            """{"id":"connections","command":"listRemoteConnections"}""",
            CancellationToken.None);

        Assert.True(created.Ok);
        Assert.True(listed.Ok);
        Assert.DoesNotContain(token, JsonSerializer.Serialize(created));
        Assert.DoesNotContain(token, JsonSerializer.Serialize(listed));
        Assert.Contains("Gateway", JsonSerializer.Serialize(listed));
    }

    [Fact]
    public async Task LimitsUseFreshLiveAuthForActiveProfile()
    {
        var database = new SqliteAppDatabase(_databasePath);
        database.SetSelectedCodexHome(_root);
        var layout = CodexHomeLayout.FromHome(_root);
        var service = new AccountSwitcherService(layout, new RealFileSystem(), new FakeProcessService(), database);
        var profile = service.AddProfile("Active account");
        File.WriteAllText(layout.AuthJsonPath, """{"tokens":{"access_token":"snapshot-value","account_id":"account"}}""");
        await service.CaptureCurrentAuthAsProfileAsync(profile.Name, CancellationToken.None);
        File.WriteAllText(layout.AuthJsonPath, """{"tokens":{"access_token":"live-refreshed-value","account_id":"account"}}""");
        var handler = new CapturingUsageHandler();
        var server = new DesktopBridgeServer(
            database,
            processService: new FakeProcessService(),
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false));

        var response = await server.HandleLineAsync(
            """{"id":"limits","command":"refreshLimits"}""",
            CancellationToken.None);

        Assert.True(response.Ok);
        Assert.Equal("live-refreshed-value", handler.BearerToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LimitsResponseIsCommittedOnlyWhileItsCredentialVersionIsCurrent(bool changeAuthDuringRequest)
    {
        var database = new SqliteAppDatabase(_databasePath);
        database.SetSelectedCodexHome(_root);
        var layout = CodexHomeLayout.FromHome(_root);
        var files = new RealFileSystem();
        var processes = new FakeProcessService();
        var service = new AccountSwitcherService(layout, files, processes, database);
        var original = """{"tokens":{"access_token":"fixture-initial","account_id":"fixture"}}"""u8.ToArray();
        var updated = """{"tokens":{"access_token":"fixture-new","account_id":"fixture"}}"""u8.ToArray();
        files.WriteAllBytesAtomic(layout.AuthJsonPath, original);
        var profile = service.CreateProfileFromCurrentLogin("Active", null);
        Assert.True(profile.Success, profile.Message);
        using var handler = new CapturingUsageHandler(() =>
        {
            // This runs inside the in-flight request, after the worker has sampled the credentials.
            if (changeAuthDuringRequest) files.WriteAllBytesAtomic(layout.AuthJsonPath, updated);
        });
        var server = new DesktopBridgeServer(database, processService: processes,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false));

        var response = await server.HandleLineAsync("""{"id":"limits","command":"refreshLimits"}""", default);

        Assert.True(response.Ok, response.Error);
        Assert.Equal("fixture-initial", handler.BearerToken);
        Assert.Equal(profile.ActiveProfile, service.ReadActiveProfile());
        Assert.Equal(changeAuthDuringRequest ? updated : original, File.ReadAllBytes(layout.AuthJsonPath));
        var cache = database.ReadLimits(_root);
        if (changeAuthDuringRequest) Assert.Empty(cache);
        else Assert.Equal(75, Assert.Single(cache).Value.Weekly?.PercentLeft);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private DesktopBridgeServer CreateServer()
    {
        return new DesktopBridgeServer(new SqliteAppDatabase(_databasePath), processService: new FakeProcessService());
    }

    private sealed class FakeProcessService(IReadOnlyList<CodexProcessInfo>? processes = null) : ICodexProcessService
    {
        public IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses() => processes ?? [];
        public Task StopCodexAsync(TimeSpan timeout, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task LaunchCodexAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class CapturingUsageHandler(Action? onRequest = null) : HttpMessageHandler
    {
        public string? BearerToken { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            BearerToken = request.Headers.Authorization?.Parameter;
            onRequest?.Invoke();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"rate_limit":{"primary_window":{"percent_left":75,"limit_window_seconds":604800}}}""")
            });
        }
    }
}
