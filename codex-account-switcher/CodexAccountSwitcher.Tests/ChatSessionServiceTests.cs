using System.Text.Json.Nodes;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

public sealed class ChatSessionServiceTests
{
    [Fact]
    public async Task CaptureScansAllPagesAndKeepsUnloadedErrorsAndWaitingFlags()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-capture-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection("Pooling=False;Data Source=" + Path.Combine(root, "state_5.sqlite")))
            {
                db.Open();
                using var sql = db.CreateCommand();
                sql.CommandText = "CREATE TABLE threads(id,archived,updated_at); INSERT INTO threads VALUES('caller',0,1)";
                sql.ExecuteNonQuery();
            }
            var client = new CaptureClient();
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
            var captured = await service.CaptureAsync(default);
            Assert.Equal(2, client.Pages);
            Assert.Equal(3, captured.Chats.Length);
            Assert.Contains(captured.Chats, c => c.Id == "error" && c.Error!.Contains("fixture error"));
            Assert.Contains(captured.Chats, c => c.Id == "waiting" && c.ActiveFlags.Contains("waitingOnApproval"));
            Assert.Contains(captured.Chats, c => c.Id == "unread" && c.Unread);
            Assert.Equal(3, service.ReadSnapshot()!.Chats.Length);
            client.Pages = 0;
            client.InterruptedWaiting = true;
            var again = await service.CaptureAsync(default);
            Assert.Contains(again.Chats, c => c.Id == "waiting" && c.Status == "notLoaded" && c.ActiveFlags.Contains("waitingOnApproval"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("notLoaded", true)]
    [InlineData("active", false)]
    public async Task CorruptItemCanUseIndexedTurnOnlyIfThreadIsInactive(string status, bool canCapture)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-capture-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            void Seed(string file, string statement)
            {
                using var db = new Microsoft.Data.Sqlite.SqliteConnection("Pooling=False;Data Source=" + Path.Combine(root, file));
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = statement;
                cmd.ExecuteNonQuery();
            }

            Seed("state_5.sqlite", "CREATE TABLE threads(id,archived,updated_at); INSERT INTO threads VALUES('bad',0,1)");
            Seed("thread_history_1.sqlite", """
                CREATE TABLE thread_turns(thread_id,turn_id,rollout_ordinal,status,error_json);
                INSERT INTO thread_turns VALUES('bad','last',1,'failed','{"message":"indexed error"}');
                """);
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), new CorruptItemClient(status));
            if (!canCapture)
            {
                await Assert.ThrowsAnyAsync<IOException>(() => service.CaptureAsync(default));
                Assert.Null(service.ReadSnapshot());
                return;
            }
            var chat = Assert.Single((await service.CaptureAsync(default)).Chats);
            Assert.Equal("last", chat.TurnId);
            Assert.Equal("failed", chat.TurnStatus);
            Assert.Contains("indexed error", chat.Error);
            Assert.True(chat.Unread);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class CorruptItemClient(string status) : ICodexAppToolsClient
    {
        public Task<JsonObject> CallAsync(string callerThread, string tool, JsonObject arguments, CancellationToken cancellationToken)
        {
            if (tool == "read_thread")
                throw CodexAppToolsClient.RejectedCall(tool, JsonNode.Parse("""
                    {"result":{"success":false,"contentItems":[{"type":"text","text":"failed to access thread history: error occurred while decoding column \"item_json\": invalid utf-8 sequence of 1 bytes from index 42"}]}}
                    """));
            return Task.FromResult(new JsonObject { ["threads"] = new JsonArray(new JsonObject
                { ["id"] = "bad", ["status"] = status, ["kind"] = "codex", ["hostId"] = "local", ["isUnread"] = true }) });
        }
    }

    private sealed class CaptureClient : ICodexAppToolsClient
    {
        public int Pages { get; set; }
        public bool InterruptedWaiting { get; set; }
        public Task<JsonObject> CallAsync(string callerThread, string tool, JsonObject arguments, CancellationToken cancellationToken)
        {
            if (tool == "list_threads")
            {
                // Codex accepts an omitted optional cursor, but rejects JSON null.
                if (Pages == 0) Assert.False(arguments.ContainsKey("cursor"));
                else Assert.Equal("page2", arguments["cursor"]!.GetValue<string>());
                Pages++;
                return Task.FromResult(JsonNode.Parse(Pages == 1
                    ? """{"threads":[{"id":"error","kind":"codex","hostId":"local","status":"notLoaded","isUnread":false},{"id":"remote","kind":"codex","hostId":"ssh","status":"active"}],"nextCursor":"page2"}"""
                    : """{"threads":[{"id":"waiting","kind":"codex","hostId":"local","status":"active","isUnread":false},{"id":"unread","kind":"codex","hostId":"local","status":"idle","isUnread":true}]}""")!.AsObject());
            }
            Assert.Equal("read_thread", tool);
            var id = arguments["threadId"]!.GetValue<string>();
            if (id == "waiting" && InterruptedWaiting)
                return Task.FromResult(JsonNode.Parse("""{"thread":{"status":{"type":"notLoaded"}},"turns":[{"id":"t","status":"interrupted"}]}""")!.AsObject());
            return Task.FromResult(JsonNode.Parse(id == "error"
                ? """{"thread":{"status":{"type":"notLoaded"}},"turns":[{"id":"t","status":"failed","error":{"message":"fixture error"}}]}"""
                : id == "waiting"
                ? """{"thread":{"status":{"type":"active","activeFlags":["waitingOnApproval"]}},"turns":[{"id":"t","status":"inProgress"}]}"""
                : """{"thread":{"status":{"type":"idle"}},"turns":[{"id":"t","status":"completed"}]}""")!.AsObject());
        }
    }

    [Theory]
    [InlineData("interrupted", "old", "idle", true)]
    [InlineData("completed", "old", "idle", false)]
    [InlineData("interrupted", "new", "idle", false)]
    [InlineData("inProgress", "old", "active", false)]
    [InlineData("interrupted", "old", "unknown", false)]
    [InlineData("interrupted", "old", "", false)]
    public async Task ContinueChecksLastTurnAndNeverSendsTwice(string turnStatus, string turnId, string status, bool expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        var client = new FakeClient(turnStatus, turnId, status);
        var snapshot = new ChatSessionSnapshot("operation", DateTimeOffset.UtcNow,
            [new("chat", "Work", "active", true, "old", "inProgress", [], null)]);
        try
        {
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
            await service.ContinueAsync(snapshot, default);
            await new ChatSessionService(CodexHomeLayout.FromHome(root), client).ContinueAsync(snapshot, default);
            Assert.Equal(expected ? 1 : 0, client.Sends);
            Assert.Equal("read_thread", client.FirstTool);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SlowContinuationDoesNotDelayAnotherChat()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        var firstSending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = new ContinuationClient(async (id, tool, token) =>
        {
            if (tool == "read_thread") return ThreadState("old", "interrupted");
            if (id == "first")
            {
                firstSending.SetResult();
                await finishFirst.Task.WaitAsync(token);
            }
            else secondSending.SetResult();
            return new JsonObject();
        });
        var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
        var running = service.ContinueAsync(ActiveSnapshot("first", "second"), timeout.Token);
        try
        {
            await firstSending.Task.WaitAsync(timeout.Token);
            await secondSending.Task.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            finishFirst.TrySetResult();
            await running;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeRecoveryBeforeFallbackDoesNotSendAMessage(bool initialHistoryIsMissing)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        var reads = 0;
        var sends = 0;
        var client = new ContinuationClient((_, tool, _) =>
        {
            if (tool == "read_thread")
                return Task.FromResult(++reads == 1
                    ? initialHistoryIsMissing ? new JsonObject() : ThreadState("old", "interrupted")
                    : ThreadState("new", "completed"));
            sends++;
            return Task.FromResult(new JsonObject());
        });
        try
        {
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
            await service.ContinueAsync(ActiveSnapshot("chat"), default);
            Assert.Equal(0, sends);
            Assert.Equal("alreadyStarted", Assert.Single(service.ReadSnapshot()!.Chats).Continuation);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndexedRecoverySuppressesFallbackWhenAppToolsIsUnavailable(bool appearsDuringRead)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var database = new Microsoft.Data.Sqlite.SqliteConnection("Pooling=False;Data Source=" +
                Path.Combine(root, "thread_history_1.sqlite"));
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = """
                CREATE TABLE thread_turns(thread_id, turn_id, rollout_ordinal, status);
                INSERT INTO thread_turns VALUES ('chat', 'old', 3, 'interrupted');
                """;
            command.ExecuteNonQuery();
            void RecordRecovery()
            {
                command.CommandText = "INSERT INTO thread_turns VALUES ('chat', 'new', 4, 'completed');";
                command.ExecuteNonQuery();
            }
            if (!appearsDuringRead) RecordRecovery();
            var reads = 0;
            var client = new ContinuationClient((_, tool, _) =>
            {
                Assert.Equal("read_thread", tool);
                Assert.Equal(1, ++reads);
                RecordRecovery();
                throw new IOException("App Tools not ready");
            });
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);

            var result = await service.ContinueAsync(ActiveSnapshot("chat"), TimeSpan.FromSeconds(24), default);

            Assert.False(result.RequiresReview);
            Assert.Equal("alreadyStarted", Assert.Single(service.ReadSnapshot()!.Chats).Continuation);
            Assert.Equal(appearsDuringRead ? 1 : 0, reads);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("26.1111.2228.0", 2)]
    [InlineData("26.1120.6357.0", 24)]
    [InlineData("26.1120.6357.1", 24)]
    [InlineData(null, 24)]
    public void GraceReflectsVerifiedNativeRecoveryTiming(string? codexVersion, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), ChatSessionService.RecoveryGrace(codexVersion));

    [Fact]
    public void BackgroundSnapshotMustMatchTheCurrentDesktopAndFiles()
    {
        var now = DateTimeOffset.UtcNow;
        var stamp = new ChatMonitorStamp(12, now.AddMinutes(-1).Ticks, "stamp");
        var snapshot = new ChatSessionSnapshot("monitor", now.AddSeconds(-3), [], stamp);
        Assert.True(ChatMonitorWorker.CanReuseForTransition(snapshot, stamp, now));
        Assert.False(ChatMonitorWorker.CanReuseForTransition(snapshot, stamp with { ProcessId = 13 }, now));
        Assert.False(ChatMonitorWorker.CanReuseForTransition(snapshot, stamp with { ProcessStartedTicks = now.Ticks }, now));
        Assert.False(ChatMonitorWorker.CanReuseForTransition(snapshot, stamp with { FileState = "changed" }, now));
        Assert.False(ChatMonitorWorker.CanReuseForTransition(snapshot, stamp, now.AddSeconds(10)));
        Assert.False(ChatMonitorWorker.CanReuseForTransition(snapshot with { MonitorStamp = null }, stamp, now));
    }

    private static ChatSessionSnapshot ActiveSnapshot(params string[] ids) => new("transition", DateTimeOffset.UtcNow,
        ids.Select(id => new ChatState(id, id, "active", false, "old", "inProgress", [], null)).ToArray());

    private static JsonObject ThreadState(string id, string status) => new()
    {
        ["thread"] = new JsonObject { ["status"] = new JsonObject { ["type"] = "idle" } },
        ["turns"] = new JsonArray(new JsonObject { ["id"] = id, ["status"] = status })
    };

    private sealed class ContinuationClient(Func<string, string, CancellationToken, Task<JsonObject>> call) : ICodexAppToolsClient
    {
        public Task<JsonObject> CallAsync(string callerThread, string tool, JsonObject arguments,
            CancellationToken cancellationToken) => call(callerThread, tool, cancellationToken);
    }

    [Fact]
    public async Task WaitingForApprovalIsNeverResumed()
    {
        var client = new FakeClient("interrupted", "old", "idle");
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
            var snapshot = new ChatSessionSnapshot("operation", DateTimeOffset.UtcNow,
                [new("chat", "Work", "active", false, "old", "inProgress", ["waitingOnApproval"], null)]);
            await service.ContinueAsync(snapshot, default);
            Assert.Equal(0, client.Sends);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OlderSnapshotCannotReplaceNewerEvidenceOfCompletedWork()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var client = new FakeClient("interrupted", "old", "idle");
            var old = new ChatSessionSnapshot("previous", DateTimeOffset.UtcNow.AddMinutes(-1),
                [new("chat", "Work", "active", false, "old", "inProgress", [], null)]);
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
            var newer = new ChatSessionSnapshot("newer", DateTimeOffset.UtcNow, []);
            await service.ContinueAsync(newer, default);
            await service.ContinueAsync(old, default);
            Assert.Equal("newer", service.ReadSnapshot()!.OperationId);
            Assert.Equal(0, client.Sends);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task TwoTransitionsCannotSendTwiceForTheSameInterruptedTurn()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var database = new SqliteAppDatabase(Path.Combine(root, "switcher.sqlite"));
            var first = new FakeClient("interrupted", "old", "idle") { FailSend = true };
            var snapshot = new ChatSessionSnapshot("first", DateTimeOffset.UtcNow,
                [new("chat", "Work", "active", false, "old", "inProgress", [], null)]);
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), first, database: database);
            service.SaveMonitoredSnapshot(snapshot);
            service.InvalidateColdStart();
            await service.ContinueAsync(snapshot, default);
            Assert.Equal(1, first.Sends);

            var retry = new FakeClient("interrupted", "old", "idle");
            service = new ChatSessionService(CodexHomeLayout.FromHome(root), retry, database: database);
            var secondSnapshot = snapshot with { OperationId = "second", CapturedAt = DateTimeOffset.UtcNow };
            service.SaveMonitoredSnapshot(secondSnapshot);
            await service.ContinueAsync(secondSnapshot, default);
            Assert.Equal(0, retry.Sends);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ColdSnapshotIsHomeScopedFreshAndConsumedBeforeLaunch()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var database = new SqliteAppDatabase(Path.Combine(root, "switcher.sqlite"));
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), database: database);
            var otherHome = new ChatSessionService(CodexHomeLayout.FromHome(Path.Combine(root, "another")), database: database);
            service.SaveMonitoredSnapshot(new ChatSessionSnapshot("expired", DateTimeOffset.UtcNow.AddMinutes(-3), []));
            Assert.Null(service.ReadLatestForColdStart());
            service.SaveMonitoredSnapshot(new ChatSessionSnapshot("fresh", DateTimeOffset.UtcNow, []));
            Assert.Equal("fresh", service.ReadLatestForColdStart()!.OperationId);
            Assert.Null(otherHome.ReadLatestForColdStart());
            service.InvalidateColdStart();
            Assert.Null(service.ReadLatestForColdStart());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OwnedTransitionKeepsChatMetadataAndSurvivesASlowActivation()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var database = new SqliteAppDatabase(Path.Combine(root, "switcher.sqlite"));
            var client = new FakeClient("interrupted", "old", "idle");
            var snapshot = new ChatSessionSnapshot("transition", DateTimeOffset.UtcNow.AddMinutes(-3),
                [new("chat", "My chat title", "active", false, "old", "inProgress", [], null)]);
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client, database: database);
            service.SaveTransitionSnapshot(snapshot);
            Assert.Null(service.ReadLatestForColdStart());

            await service.ContinueAsync(snapshot, default);
            Assert.Equal(1, client.Sends);
            var saved = Assert.Single(service.ReadSnapshot()!.Chats);
            Assert.Equal("My chat title", saved.Title);
            Assert.Equal("sent", saved.Continuation);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AmbiguousSendFailureIsPersistedAndNeverRetried()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var client = new FakeClient("interrupted", "old", "idle") { FailSend = true };
            var snapshot = new ChatSessionSnapshot("operation", DateTimeOffset.UtcNow,
                [new("chat", "Work", "active", false, "old", "inProgress", [], null)]);
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
            await service.ContinueAsync(snapshot, default);
            Assert.Equal("uncertain", service.ReadSnapshot()!.Chats.Single().Continuation);
            await new ChatSessionService(CodexHomeLayout.FromHome(root), client).ContinueAsync(snapshot, default);
            Assert.Equal(1, client.Sends);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class FakeClient(string turnStatus, string turnId, string status) : ICodexAppToolsClient
    {
        public int Sends { get; private set; }
        public bool FailSend { get; init; }
        public string? FirstTool { get; private set; }
        public Task<JsonObject> CallAsync(string callerThread, string tool, JsonObject arguments, CancellationToken cancellationToken)
        {
            FirstTool ??= tool;
            if (tool == "send_message_to_thread") { Sends++; if (FailSend) throw new IOException("Lost response"); return Task.FromResult(new JsonObject()); }
            return Task.FromResult(new JsonObject
            {
                ["thread"] = new JsonObject { ["status"] = new JsonObject { ["type"] = status, ["activeFlags"] = new JsonArray() } },
                ["turns"] = new JsonArray(new JsonObject { ["id"] = turnId, ["status"] = turnStatus })
            });
        }
    }
}
