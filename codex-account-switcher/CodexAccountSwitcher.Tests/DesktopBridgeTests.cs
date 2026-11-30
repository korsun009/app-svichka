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
    public async Task DiagnosticsReadRemoteApiTokenFromUserEnvironment()
    {
        var database = new SqliteAppDatabase(_databasePath);
        database.SetSelectedCodexHome(_root);
        string? ReadEnvironment(string name, EnvironmentVariableTarget target) =>
            name == "CODEX_REMOTE_API_TOKEN" && target == EnvironmentVariableTarget.User
                ? "configured-without-exposing-value"
                : null;
        var server = new DesktopBridgeServer(
            database,
            processService: new FakeProcessService(),
            environmentVariableReader: ReadEnvironment);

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
        const string token = "bridge-secret-token-value";

        var created = await server.HandleLineAsync(
            JsonSerializer.Serialize(new
            {
                id = "connection",
                command = "createRemoteConnection",
                payload = new { displayName = "Gateway", type = "telegram", endpoint = "https://gateway.example/health", token }
            }),
            CancellationToken.None);
        var listed = await server.HandleLineAsync(
            """{"id":"connections","command":"listRemoteConnections"}""",
            CancellationToken.None);

        Assert.True(created.Ok);
        Assert.True(listed.Ok);
        Assert.DoesNotContain(token, JsonSerializer.Serialize(created));
        Assert.DoesNotContain(token, JsonSerializer.Serialize(listed));
        Assert.Contains("\"HasToken\":true", JsonSerializer.Serialize(listed));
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

    private sealed class CapturingUsageHandler : HttpMessageHandler
    {
        public string? BearerToken { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            BearerToken = request.Headers.Authorization?.Parameter;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"rate_limit":{"primary_window":{"percent_left":75,"limit_window_seconds":604800}}}""")
            });
        }
    }
}
