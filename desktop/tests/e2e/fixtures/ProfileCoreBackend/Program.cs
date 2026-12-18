using System.Security.Cryptography;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;
using Microsoft.Data.Sqlite;

// Use the production bridge, migration, SQLite and DPAPI against test data.
// Do not run the production host because it can close or launch the user's Codex.
var root = Environment.GetEnvironmentVariable("CODEX_SWITCHER_CORE_ROOT") ?? "";
if (!Path.IsPathFullyQualified(root) || !Path.GetFileName(root).StartsWith("profile-core-", StringComparison.Ordinal) ||
    !Directory.Exists(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint) ||
    !File.Exists(Path.Combine(root, "fixture.marker")) ||
    File.ReadAllText(Path.Combine(root, "fixture.marker")) != "profile-core-v1")
    throw new InvalidOperationException("Missing isolated core E2E fixture root.");

var home = RequireFixtureDirectory("CODEX_HOME", ".codex");
var data = RequireFixtureDirectory("CODEX_SWITCHER_DATA_DIR", "database");
var databasePath = Path.Combine(data, "switcher-v3.db");
Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);

switch (args)
{
    case ["--migrate-data"]:
        SqliteAppDatabase.MigrateDefaultData();
        var migrated = SqliteAppDatabase.CreateDefault();
        migrated.SetSelectedCodexHome(home);
        migrated.SetSetting("realtimeChats", "false");
        // Production announcements must not cover unrelated fixture controls.
        // The local reset server starts two revisions later and survives restarts.
        migrated.ImportResetFeed(System.Text.Json.JsonSerializer.Serialize(new {
            schemaVersion = 1, revision = ResetFeed.Bundled.Value.Revision + 1, announcements = Array.Empty<object>()
        }));
        UpdateRuntime(installFixture: true);
        break;
    case ["--desktop-bridge"]:
        var database = SqliteAppDatabase.CreateDefault();
        if (database.GetSelectedCodexHome() != home)
            throw new InvalidOperationException("Core E2E database points outside the fixture.");
        var fixtureCodex = new FixtureCodex(root, home, database);
        var recovery = Environment.GetEnvironmentVariable("CODEX_SWITCHER_FIXTURE_RECOVERY") == "1"
            ? fixtureCodex.PrepareChats("Сборка приложения") : null;
        var bridge = new DesktopBridgeServer(database, processService: fixtureCodex, chatSessions: recovery,
            httpClientFactory: () => new HttpClient(new FixtureUsage(root)));
        await bridge.RunAsync(Console.In, Console.Out, CancellationToken.None);
        break;
    case ["--worker", "runtime"]:
        File.AppendAllText(Path.Combine(root, "fixture-runtime-starts.txt"), Environment.ProcessId + Environment.NewLine);
        var parentExit = Task.Run(() => Console.In.ReadToEnd());
        while (!parentExit.IsCompleted)
        {
            UpdateRuntime(installFixture: false);
            await Task.WhenAny(parentExit, Task.Delay(1000));
        }
        break;
    case ["--worker", "managed-api"]:
        var apiDb = SqliteAppDatabase.CreateDefault();
        var apiBridge = new DesktopBridgeServer(apiDb, processService: new FixtureCodex(root, home, apiDb),
            httpClientFactory: () => new HttpClient(new FixtureUsage(root)));
        using (var stopApi = new CancellationTokenSource())
        {
            _ = Task.Run(async () => { await Console.In.ReadToEndAsync(); await stopApi.CancelAsync(); });
            await new CodexAccountSwitcher.Remote.ConnectionWorker(apiDb, apiBridge,
                () => new HttpClient(new FixtureUsage(root))).RunAsync(stopApi.Token);
        }
        break;
    case ["--worker", "logs"]:
        await Console.In.ReadToEndAsync();
        break;
    default:
        throw new InvalidOperationException("Unexpected core E2E backend invocation.");
}

string RequireFixtureDirectory(string variable, string directory)
{
    var expected = Path.Combine(root, directory);
    var actual = Environment.GetEnvironmentVariable(variable);
    if (actual != expected || !Directory.Exists(expected) || File.GetAttributes(expected).HasFlag(FileAttributes.ReparsePoint))
        throw new InvalidOperationException($"{variable} must use the core E2E fixture.");
    return expected;
}

void UpdateRuntime(bool installFixture)
{
    // Only the runtime observation is synthetic. It supplies the same database
    // contract as the Windows watcher without probing any installed Codex.
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWrite
    }.ConnectionString);
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = installFixture
        ? "INSERT INTO codex_runtime (id, state, version, observed_at) VALUES (1, 'running', NULL, $now) " +
          "ON CONFLICT(id) DO UPDATE SET state = 'running', version = NULL, observed_at = excluded.observed_at;"
        : "UPDATE codex_runtime SET observed_at = $now WHERE id = 1;";
    command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    command.ExecuteNonQuery();
}

sealed class FixtureCodex(string root, string home, SqliteAppDatabase database) : ICodexProcessService
{
    private bool _open = true;
    public string? GetInstalledDesktopVersion() => "26.1111.2227.9";

    public IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses() => _open
        ? [new CodexProcessInfo("Synthetic Codex", 0, null) { HasOpenWindow = true }]
        : [];

    public async Task StopCodexAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var chatTitlePath = Path.Combine(root, "fixture-chat-title.txt");
        if (File.Exists(chatTitlePath))
        {
            var title = await File.ReadAllTextAsync(chatTitlePath, cancellationToken);
            await PrepareChats(title).CaptureAsync(cancellationToken);
        }
        Record("stop");
        _open = false;
    }

    internal ChatSessionService PrepareChats(string title)
    {
        using var state = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(home, "state_5.sqlite"),
            Pooling = false
        }.ConnectionString);
        state.Open();
        using var setup = state.CreateCommand();
        setup.CommandText = """
            CREATE TABLE IF NOT EXISTS threads(id TEXT PRIMARY KEY, archived INTEGER, updated_at INTEGER);
            INSERT OR REPLACE INTO threads VALUES('fixture-chat', 0, 1);
            """;
        setup.ExecuteNonQuery();
        return new ChatSessionService(CodexHomeLayout.FromHome(home), new FixtureChatTools(title), database: database);
    }

    public Task LaunchCodexAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var failOnce = Path.Combine(root, "fail-next-launch");
        if (File.Exists(failOnce))
        {
            File.Delete(failOnce);
            Record("launch-failed");
            throw new TimeoutException("Synthetic window failed to start.");
        }
        var clearDraft = Path.Combine(root, "clear-draft-on-next-launch");
        if (File.Exists(clearDraft))
        {
            File.Delete(clearDraft);
            var file = Path.Combine(home, ".codex-global-state.json");
            var state = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            state["electron-persisted-atom-state"]!["composer-prompt-drafts-v2"] = new JsonObject();
            File.WriteAllText(file, state.ToJsonString());
        }
        Record("launch");
        _open = true;
        return Task.CompletedTask;
    }

    public Task ConfirmFailedLaunchStoppedAsync(TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_open) throw new InvalidOperationException("Synthetic Codex is still open.");
        Record("confirm-stopped");
        return Task.CompletedTask;
    }

    private void Record(string operation)
    {
        var auth = Path.Combine(home, "auth.json");
        using var input = File.Exists(auth) ? File.OpenRead(auth) : null;
        var hash = input is null ? "-" : Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
        File.AppendAllText(Path.Combine(root, "lifecycle.log"), $"{operation} {hash}\n");
    }
}

sealed class FixtureUsage(string root) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Method == HttpMethod.Post && request.RequestUri?.Host == "chatgpt.com")
        {
            var result = request.RequestUri.AbsolutePath switch
            {
                "/backend-api/codex/responses" => """data: {"type":"response.completed","response":{"output":[{"type":"web_search_call"},{"type":"message","content":[{"type":"output_text","text":"Тестовый ответ"}]}]}}""",
                "/backend-api/codex/images/generations" or "/backend-api/codex/images/edits" =>
                    """{"data":[{"b64_json":"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZEAAAAASUVORK5CYII="}]}""",
                "/backend-api/transcribe" => """{"text":"Тестовая запись"}""",
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result) });
        }
        if (request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri == "https://chatgpt.com/backend-api/wham/rate-limit-reset-credits")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("""{"available_count":1,"credits":[{"status":"available","granted_at":"2026-11-29T10:00:00Z","expires_at":null}]}""")
            });
        if (request.Method != HttpMethod.Get || request.RequestUri?.AbsoluteUri != "https://chatgpt.com/backend-api/wham/usage" ||
            !request.Headers.TryGetValues("ChatGPT-Account-Id", out var accountIds))
            throw new InvalidOperationException("Only synthetic usage requests are enabled in core E2E.");

        var updated = File.Exists(Path.Combine(root, "updated-fixture-limits"));
        // This is a stub transport. It cannot reach the application or network.
        var body = accountIds.Single() switch
        {
            "fixture-weekly" => $$$"""
                {"plan_type":"{{{(updated ? "plus" : "prolite")}}}","rate_limit":{"primary_window":{"used_percent":{{{(updated ? 62 : 39)}}},
                "limit_window_seconds":604800,"reset_at":1796173200},"secondary_window":null}}
                """,
            "fixture-monthly" => """
                {"plan_type":"free","rate_limit":{"primary_window":{"used_percent":100,"limit_window_seconds":2592000,
                "reset_at":1799183460},"secondary_window":null},"rate_limit_reset_credits":{"available_count":1}}
                """,
            "fixture-dual" => """
                {"rate_limit":{"primary_window":{"used_percent":100,"limit_window_seconds":18000,"reset_at":1796010000},
                "secondary_window":{"used_percent":28,"limit_window_seconds":604800,"reset_at":1796173200}}}
                """,
            _ => throw new InvalidOperationException("Unexpected synthetic usage account.")
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}

sealed class FixtureChatTools(string title) : ICodexAppToolsClient
{
    public Task<JsonObject> CallAsync(string callerThread, string tool, JsonObject arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(tool switch
        {
            "list_threads" => new JsonObject
            {
                ["threads"] = new JsonArray(new JsonObject
                {
                    ["id"] = "fixture-chat", ["kind"] = "codex", ["hostId"] = "local", ["status"] = "active",
                    ["title"] = title, ["isUnread"] = true
                })
            },
            "read_thread" => new JsonObject
            {
                ["thread"] = new JsonObject { ["status"] = new JsonObject { ["type"] = "active", ["activeFlags"] = new JsonArray() } },
                ["turns"] = new JsonArray(new JsonObject { ["id"] = "fixture-turn", ["status"] = "inProgress" })
            },
            _ => throw new InvalidOperationException("Unexpected synthetic chat tool.")
        });
    }
}
