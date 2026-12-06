using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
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
    [InlineData("notLoaded", true, true)]
    [InlineData("notLoaded", true, false)]
    [InlineData("active", false, true)]
    public async Task CorruptItemCanUseIndexedTurnOnlyIfThreadIsInactive(string status, bool canCapture, bool unreadOnLocalHost)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-capture-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            void Seed(string file, string statement, string? state = null)
            {
                using var db = new Microsoft.Data.Sqlite.SqliteConnection("Pooling=False;Data Source=" + Path.Combine(root, file));
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = statement;
                if (state is not null) cmd.Parameters.AddWithValue("$state", state);
                cmd.ExecuteNonQuery();
            }

            var layout = CodexHomeLayout.FromHome(root);
            var claims = Convert.ToBase64String("""{"https://api.openai.com/auth":{"chatgpt_user_id":"fixture-user"}}"""u8);
            File.WriteAllText(layout.AuthJsonPath, JsonSerializer.Serialize(new
            {
                tokens = new { account_id = "fixture-account", id_token = $"fixture.{claims.TrimEnd('=')}.fixture" }
            }));
            var identity = Convert.ToHexString(SHA256.HashData("""["chatgpt","fixture-account","fixture-user"]"""u8)).ToLowerInvariant();
            var state = new JsonObject
            {
                ["version"] = 1,
                ["unreadByIdentity"] = new JsonObject
                {
                    [identity] = new JsonObject
                    {
                        [SqliteRendererState.StandardLocalHost] = unreadOnLocalHost ? new JsonArray("bad") : new JsonArray(),
                        ["local:other-host"] = new JsonArray("bad")
                    }
                }
            };
            Seed(".codex-global-state.sqlite", """
                PRAGMA user_version=1;
                CREATE TABLE settings(scope TEXT,key TEXT,value TEXT,PRIMARY KEY(scope,key));
                INSERT INTO settings VALUES ('global','electron-thread-read-state-v1',$state);
                """, state.ToJsonString());
            Seed("state_5.sqlite", "CREATE TABLE threads(id,archived,updated_at); INSERT INTO threads VALUES('bad',0,1)");
            Seed("thread_history_1.sqlite", """
                CREATE TABLE thread_turns(thread_id,turn_id,rollout_ordinal,status,error_json);
                INSERT INTO thread_turns VALUES('bad','last',1,'failed','{"message":"indexed error"}');
                """);
            var service = new ChatSessionService(layout, new CorruptItemClient(status));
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
            Assert.Equal(unreadOnLocalHost, chat.Unread);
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
                { ["id"] = "bad", ["status"] = status, ["kind"] = "codex", ["hostId"] = "local" }) });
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

            var result = await service.ContinueAsync(ActiveSnapshot("chat"), TimeSpan.FromMilliseconds(100), default);

            Assert.False(result.RequiresReview);
            Assert.Equal("alreadyStarted", Assert.Single(service.ReadSnapshot()!.Chats).Continuation);
            Assert.Equal(appearsDuringRead ? 1 : 0, reads);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryInitiallyEligibleChatSharesTheFullWindowReadyDeadline(bool allRecovered)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        var ready = Stopwatch.GetTimestamp();
        var grace = TimeSpan.FromMilliseconds(260);
        var barrierCalls = 0;
        var dispatchCalls = 0;
        var sends = 0;
        var client = new ContinuationClient((id, tool, _) =>
        {
            if (tool == "read_thread")
                return Task.FromResult(ThreadState(allRecovered || id == "native" ? "new" : "old", "interrupted"));
            Assert.Equal(1, barrierCalls);
            Assert.True(Stopwatch.GetElapsedTime(ready) >= grace);
            Assert.Equal("needs-help", id);
            Interlocked.Increment(ref sends);
            return Task.FromResult(new JsonObject { ["threadId"] = id });
        });
        try
        {
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
            var result = await service.ContinueAsync(ActiveSnapshot("native", "needs-help"), grace, default, ready, () =>
            {
                Assert.True(Stopwatch.GetElapsedTime(ready) >= grace);
                barrierCalls++;
            }, beforeSend: () => Interlocked.Increment(ref dispatchCalls));
            Assert.Equal(1, barrierCalls);
            Assert.Equal(allRecovered ? 0 : 1, sends);
            Assert.Equal(sends, dispatchCalls);
            Assert.Equal(sends, result.Sent);
            Assert.Equal(allRecovered ? 2 : 1, result.Resumed);
            Assert.Equal(0, result.Unconfirmed);
            Assert.False(result.RequiresReview);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task DeadlineStartsWhenTheWindowResponds()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var client = new FakeClient("interrupted", "old", "idle");
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
            var ready = Stopwatch.GetTimestamp() - 25 * Stopwatch.Frequency;
            var result = await service.ContinueAsync(ActiveSnapshot("chat"), TimeSpan.FromSeconds(24), timeout.Token, ready);
            Assert.False(result.RequiresReview);
            Assert.Equal(1, client.Sends);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task NoInitialCandidateSkipsTheCountdown()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root),
                new ContinuationClient((_, _, _) => throw new InvalidOperationException("unexpected read")));
            var snapshot = ActiveSnapshot("idle");
            snapshot.Chats[0] = snapshot.Chats[0] with { Status = "idle" };
            var result = await service.ContinueAsync(snapshot, TimeSpan.FromMinutes(1), timeout.Token,
                onGraceElapsed: () => Assert.Fail("unexpected dispatch phase"));
            Assert.False(result.RequiresReview);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("resumed", "alreadyStarted")]
    [InlineData("waiting", "skipped")]
    [InlineData("completed", "skipped")]
    public async Task NativeProgressDuringGraceExcludesEvenTheSameTurn(string observation, string expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        var reads = 0;
        var graceElapsed = false;
        try
        {
            var client = new ContinuationClient((_, tool, _) =>
            {
                Assert.Equal("read_thread", tool);
                if (++reads != 2 || graceElapsed) return Task.FromResult(ThreadState("old", "interrupted"));
                var detail = ThreadState("old", observation == "completed" ? "completed" : "inProgress");
                detail["thread"]!["status"]!["type"] = observation == "completed" ? "idle" : "active";
                if (observation == "waiting") detail["thread"]!["status"]!["activeFlags"] = new JsonArray("waitingOnUserInput");
                return Task.FromResult(detail);
            });
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
            var result = await service.ContinueAsync(ActiveSnapshot("chat"), TimeSpan.FromMilliseconds(1800),
                default, onGraceElapsed: () => graceElapsed = true);
            Assert.True(graceElapsed);
            Assert.False(result.RequiresReview);
            Assert.Equal(expected, Assert.Single(service.ReadSnapshot()!.Chats).Continuation);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task InterruptedObservationAtDeadlineGetsAFreshCancellableCheck()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        var reads = 0;
        var dispatchPhase = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var client = new ContinuationClient(async (_, tool, token) =>
            {
                Assert.Equal("read_thread", tool);
                if (++reads == 1) await Task.Delay(Timeout.InfiniteTimeSpan, token);
                Assert.True(dispatchPhase);
                return ThreadState("new", "completed");
            });
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
            var result = await service.ContinueAsync(ActiveSnapshot("chat"), TimeSpan.FromMilliseconds(180),
                timeout.Token, onGraceElapsed: () => dispatchPhase = true);
            Assert.Equal(2, reads);
            Assert.False(result.RequiresReview);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other")]
    public async Task UnrecognizedSendReceiptIsUncertainAndNeverRetried(string? receiptThread)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        var sends = 0;
        try
        {
            var client = new ContinuationClient((_, tool, _) =>
            {
                if (tool == "read_thread") return Task.FromResult(ThreadState("old", "interrupted"));
                sends++;
                return Task.FromResult(receiptThread is null ? new JsonObject() : new JsonObject { ["threadId"] = receiptThread });
            });
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
            var snapshot = ActiveSnapshot("chat");
            var result = await service.ContinueAsync(snapshot, default);
            Assert.True(result.RequiresReview);
            Assert.Equal(0, result.Sent);
            Assert.Equal(1, result.Unconfirmed);
            Assert.Equal("uncertain", Assert.Single(service.ReadSnapshot()!.Chats).Continuation);
            Assert.True((await service.ContinueAsync(snapshot, default)).RequiresReview);
            Assert.Equal(1, sends);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KnownPreDispatchFailureReleasesTheClaim(bool cancel)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var database = new SqliteAppDatabase(Path.Combine(root, "switcher.sqlite"));
            var client = new ContinuationClient((_, tool, _) =>
            {
                if (tool == "read_thread") return Task.FromResult(ThreadState("old", "interrupted"));
                if (cancel) cancellation.Cancel();
                var rejection = cancel ? """{"error":{"code":-32602}}""" :
                    """{"result":{"success":false,"contentItems":[{"type":"inputText","text":"send_message_to_thread received invalid arguments."}]}}""";
                throw CodexAppToolsClient.RejectedCall(tool, JsonNode.Parse(rejection));
            });
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client, database: database);
            var snapshot = ActiveSnapshot("chat");
            service.SaveTransitionSnapshot(snapshot);
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ContinueAsync(snapshot, cancellation.Token));
            else
                Assert.True((await service.ContinueAsync(snapshot, default)).RequiresReview);
            Assert.Equal("unavailable", Assert.Single(service.ReadSnapshot()!.Chats).Continuation);

            var retry = new FakeClient("interrupted", "old", "idle");
            service = new ChatSessionService(CodexHomeLayout.FromHome(root), retry, database: database);
            Assert.False((await service.ContinueAsync(snapshot, default)).RequiresReview);
            Assert.Equal(1, retry.Sends);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("26.1111.2227.9", 2)]
    [InlineData("26.1111.2228.0", 2)]
    [InlineData("26.1111.2228.1", 30)]
    [InlineData("26.1120.6357.0", 30)]
    [InlineData("26.1120.6357.1", 30)]
    [InlineData("26.1111.2228", 30)]
    [InlineData("unknown", 30)]
    [InlineData(null, 30)]
    public void RecoveryGraceFollowsThePackageBoundary(string? codexVersion, int seconds) =>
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateObservationRechecksOriginalChatWithoutDuplicateDispatch(bool supersede)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        var retrying = false;
        var lateReads = 0;
        var sends = 0;
        var client = new ContinuationClient((id, tool, token) =>
        {
            Assert.Equal("chat", id);
            if (tool != "read_thread") { sends++; return Task.FromResult(new JsonObject()); }
            if (!retrying) throw new IOException("Synthetic offline desktop");
            token.ThrowIfCancellationRequested();
            if (supersede) return WaitForSupersession(token);
            if (++lateReads == 1)
            {
                var other = ThreadState("old", "interrupted");
                other["thread"]!["id"] = "another-chat";
                return Task.FromResult(other);
            }
            if (lateReads == 2) return Task.FromResult(ThreadState("unrelated", "completed"));
            var history = ThreadState("next", "completed");
            history["turns"]!.AsArray().Add(new JsonObject { ["id"] = "old", ["status"] = "interrupted" });
            return Task.FromResult(history);
        });
        try
        {
            Directory.CreateDirectory(root);
            var database = new SqliteAppDatabase(Path.Combine(root, "switcher.sqlite"));
            var stale = new ContinuationClient((_, _, _) => throw new IOException("Previous desktop instance"));
            var transport = new ContinuationClient((_, _, _) => throw new InvalidOperationException("Bind first"),
                () => retrying ? client : stale);
            var service = new ChatSessionService(CodexHomeLayout.FromHome(root), transport, database: database);
            var snapshot = ActiveSnapshot("chat");
            service.SaveTransitionSnapshot(snapshot);
            await using var recovery = new SwitchRecovery(database, default);
            var work = service.ContinueAsync(snapshot, TimeSpan.Zero, recovery.Token, onRechecking: () => {
                retrying = true;
                if (!supersede) return;
                service.SaveTransitionSnapshot(snapshot with { OperationId = "next-switch", Chats = [], CapturedAt = DateTimeOffset.UtcNow });
                SwitchRecovery.Supersede(database, () => true);
            }, observationWindow: TimeSpan.FromMilliseconds(20), observationPollInterval: TimeSpan.FromMilliseconds(1));
            if (supersede)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
                var latest = service.ReadSnapshot()!;
                Assert.Equal("next-switch", latest.OperationId);
                Assert.Empty(latest.Chats);
            }
            else
            {
                var result = await work;
                Assert.Equal(3, lateReads);
                Assert.Equal(1, result.Resumed);
                var detail = Assert.Single(result.Chats!);
                Assert.Equal(("chat", "chat", "alreadyStarted"), (detail.Id, detail.Title, detail.State));
            }
            Assert.True(retrying);
            Assert.Equal(0, sends);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

        static async Task<JsonObject> WaitForSupersession(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("The read should have been cancelled by the new switch.");
        }
    }

    [Theory]
    [InlineData(false, "alreadyStarted")]
    [InlineData(true, "interrupted")]
    public async Task DetachedObservationRemainsReadOnlyAndKeepsTheOriginalTurn(bool stopped, string expectedState)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        var snapshot = ActiveSnapshot("chat");
        var available = false;
        var client = new ContinuationClient((id, tool, _) =>
        {
            Assert.Equal(("chat", "read_thread"), (id, tool));
            if (!available) throw new IOException("Synthetic offline desktop");
            var detail = ThreadState("old", stopped ? "interrupted" : "inProgress");
            detail["thread"]!["status"]!["type"] = stopped ? "idle" : "active";
            return Task.FromResult(detail);
        });
        var service = new ChatSessionService(CodexHomeLayout.FromHome(root), client);
        var outcome = new ChatContinuationOutcome("", true, Unconfirmed: 1, Chats: [new("chat", "chat", "unavailable")]);
        var first = await service.RecheckAsync(snapshot, outcome, default);
        Assert.Equal("unavailable", Assert.Single(first.Chats!).State);
        available = true;
        var resolved = await service.RecheckAsync(snapshot, first, default);
        Assert.Equal(expectedState, Assert.Single(resolved.Chats!).State);
        Assert.Equal(stopped ? 0 : 1, resolved.Resumed);
        Assert.Equal(stopped, resolved.RequiresReview);
    }

    [Fact]
    public async Task SupersededDetachedReadCannotPublishItsLateReply()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-switcher-resume-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var database = new SqliteAppDatabase(Path.Combine(root, "switcher.sqlite"));
            database.SetSetting(PendingChatObservation.OwnerKey, "first");
            var snapshot = ActiveSnapshot("chat");
            var client = new ContinuationClient((_, tool, _) =>
            {
                Assert.Equal("read_thread", tool);
                database.SetSetting(PendingChatObservation.OwnerKey, "next-switch");
                return Task.FromResult(ThreadState("old", "interrupted"));
            });
            var observer = new PendingChatObservation(new ChatSessionService(CodexHomeLayout.FromHome(root), client),
                snapshot, "first", database);
            var original = new ChatContinuationOutcome("", true, Unconfirmed: 1, Chats: [new("chat", "chat", "unavailable")]);
            var published = new List<ChatContinuationOutcome>();
            Assert.Null(await observer.FollowAsync(original, published.Add, TimeSpan.Zero, timeout.Token));
            Assert.Same(original, Assert.Single(published));
        }
        finally { Directory.Delete(root, true); }
    }

    private static ChatSessionSnapshot ActiveSnapshot(params string[] ids) => new("transition", DateTimeOffset.UtcNow,
        ids.Select(id => new ChatState(id, id, "active", false, "old", "inProgress", [], null)).ToArray());

    private static JsonObject ThreadState(string id, string status) => new()
    {
        ["thread"] = new JsonObject { ["status"] = new JsonObject { ["type"] = "idle" } },
        ["turns"] = new JsonArray(new JsonObject { ["id"] = id, ["status"] = status })
    };

    private sealed class ContinuationClient(Func<string, string, CancellationToken, Task<JsonObject>> call,
        Func<ICodexAppToolsClient>? bind = null) : ICodexAppToolsClient
    {
        public ICodexAppToolsClient ForDesktopOperation() => bind?.Invoke() ?? this;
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
            if (tool == "send_message_to_thread") { Sends++; if (FailSend) throw new IOException("Lost response"); return Task.FromResult(new JsonObject { ["threadId"] = callerThread }); }
            return Task.FromResult(new JsonObject
            {
                ["thread"] = new JsonObject { ["status"] = new JsonObject { ["type"] = status, ["activeFlags"] = new JsonArray() } },
                ["turns"] = new JsonArray(new JsonObject { ["id"] = turnId, ["status"] = turnStatus })
            });
        }
    }
}
