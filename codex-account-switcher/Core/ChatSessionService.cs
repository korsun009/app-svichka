using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

public sealed record ChatState(string Id, string Title, string Status, bool Unread,
    string? TurnId, string? TurnStatus, string[] ActiveFlags, string? Error, string Continuation = "");
public sealed record ChatMonitorStamp(int ProcessId, long ProcessStartedTicks, string FileState);
public sealed record ChatSessionSnapshot(string OperationId, DateTimeOffset CapturedAt, ChatState[] Chats,
    ChatMonitorStamp? MonitorStamp = null);

public sealed record ChatContinuationOutcome(string Message, bool RequiresReview);

public interface IChatSessionService
{
    Task<ChatSessionSnapshot> CaptureAsync(CancellationToken cancellationToken);
    Task<ChatContinuationOutcome> ContinueAsync(ChatSessionSnapshot snapshot, CancellationToken cancellationToken);
    ChatSessionSnapshot? ReadLatestForColdStart() => null;
    void InvalidateColdStart() { }
}

public sealed class ChatSessionService : IChatSessionService
{
    private readonly CodexHomeLayout _layout;
    private readonly ICodexAppToolsClient _client;
    private readonly ISecretProtector _protector;
    private readonly IFileSystem _files;
    private readonly SqliteAppDatabase? _database;
    private Dictionary<string, CachedTurn> _inactiveTurns = new(StringComparer.Ordinal);

    private static readonly TimeSpan MaximumColdSnapshotAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaximumTurnCacheAge = TimeSpan.FromMinutes(5);
    private static readonly Version FirstObservedNativeRecovery = new(SqliteAppDatabase.VerifiedDesktopBuild);
    private sealed record CapturedTurn(string Status, string? Id, string? TurnStatus, string[] Flags, string? Error);
    private sealed record CachedTurn(long UpdatedAt, string ListedStatus, DateTimeOffset ReadAt, CapturedTurn Turn);

    public ChatSessionService(CodexHomeLayout layout, ICodexAppToolsClient? client = null,
        ISecretProtector? protector = null, IFileSystem? files = null, SqliteAppDatabase? database = null)
    {
        _layout = layout;
        _client = client ?? new CodexAppToolsClient();
        _protector = protector ?? new WindowsDpapiSecretProtector();
        _files = files ?? new RealFileSystem();
        _database = database;
    }

    private string JournalPath => Path.Combine(_layout.ProfilesDirectory, "chat-session.dpapi");

    public ChatSessionSnapshot? ReadSnapshot() => _database is not null
        ? ReadProtectedSnapshot(_database.ReadChatSnapshot(_layout.CodexHome))
        : ReadProtectedSnapshot(_files.FileExists(JournalPath) ? _files.ReadAllBytes(JournalPath) : null);

    public ChatSessionSnapshot? ReadLatestForColdStart() =>
        ReadProtectedSnapshot(_database?.ReadChatSnapshot(_layout.CodexHome,
            DateTimeOffset.UtcNow - MaximumColdSnapshotAge));

    public void InvalidateColdStart() => _database?.InvalidateColdStartChatSnapshot(_layout.CodexHome);

    private ChatSessionSnapshot? ReadProtectedSnapshot(byte[]? payload)
    {
        if (payload is null) return null;
        var plaintext = _protector.Unprotect(payload);
        try { return JsonSerializer.Deserialize<ChatSessionSnapshot>(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private byte[] ProtectSnapshot(ChatSessionSnapshot snapshot)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        try { return _protector.Protect(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private void Save(ChatSessionSnapshot snapshot, bool coldStart = false)
    {
        if (_database is not null)
        {
            // Chat titles and error details stay DPAPI-protected in the local
            // snapshot. They are shown in Settings and never sent to the log.
            _database.SaveChatSnapshot(_layout.CodexHome, snapshot, ProtectSnapshot(snapshot), coldStart);
            return;
        }
        _files.CreateDirectory(_layout.ProfilesDirectory);
        _files.WriteAllBytesAtomic(JournalPath, ProtectSnapshot(snapshot));
    }

    private bool UpdateContinuation(ChatSessionSnapshot snapshot)
    {
        if (_database is not null)
            return _database.UpdateChatSnapshotPayload(_layout.CodexHome, snapshot.OperationId, ProtectSnapshot(snapshot));
        Save(snapshot);
        return true;
    }

    public async Task<ChatSessionSnapshot> CaptureAsync(CancellationToken cancellationToken)
    {
        var snapshot = await CollectAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Save(snapshot);
        return snapshot;
    }

    internal void SaveMonitoredSnapshot(ChatSessionSnapshot snapshot) => Save(snapshot, coldStart: true);
    internal void SaveTransitionSnapshot(ChatSessionSnapshot snapshot) => Save(snapshot);

    internal async Task<ChatSessionSnapshot> CollectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var capturedAt = DateTimeOffset.UtcNow;
        using var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_layout.CodexHome, "state_5.sqlite"),
            Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        database.Open();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT id FROM threads WHERE archived=0 ORDER BY updated_at DESC LIMIT 1";
        var caller = command.ExecuteScalar() as string;
        if (caller is null)
        {
            _inactiveTurns.Clear();
            return new ChatSessionSnapshot(Guid.NewGuid().ToString(), capturedAt, []);
        }
        var chats = new List<ChatState>();
        var localUnread = new Lazy<HashSet<string>>(ReadLocalUnreadIds);
        var indexedTurns = new Lazy<IReadOnlyDictionary<string, CapturedTurn>>(ReadIndexedLastTurns);
        var previous = ReadSnapshot()?.Chats.ToDictionary(chat => chat.Id) ?? new Dictionary<string, ChatState>();
        var nextTurns = new Dictionary<string, CachedTurn>(StringComparer.Ordinal);
        var seen = new HashSet<string>();
        var cursors = new HashSet<string>();
        string? cursor = null;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var arguments = new JsonObject
            {
                ["mode"] = "history", ["source"] = "codex", ["hostId"] = "local",
                ["archived"] = false, ["limit"] = 50
            };
            // Optional cursors must be omitted on the first page: Codex rejects JSON null.
            if (cursor is not null) arguments["cursor"] = cursor;
            var page = await _client.CallAsync(caller, "list_threads", arguments, cancellationToken);
            if (page["threads"] is not JsonArray threads) throw new IOException("Codex вернул неподдерживаемый список чатов.");
            var localThreads = threads.OfType<JsonObject>().Where(thread =>
                Text(thread["kind"]) == "codex" && Text(thread["hostId"]) == "local" &&
                Text(thread["id"]) is { } id && seen.Add(id)).ToArray();
            foreach (var batch in localThreads.Chunk(6))
            {
                var captured = await Task.WhenAll(batch.Select(async thread =>
                {
                    var id = Text(thread["id"])!;
                    var status = Text(thread["status"]) ?? "unknown";
                    var updatedAt = Number(thread["updatedAt"]);
                    var unread = thread["isUnread"]?.GetValue<bool>() ?? localUnread.Value.Contains(id);
                    var cached = await ReadTurn(id, status, updatedAt, capturedAt, indexedTurns, cancellationToken);
                    var turn = cached.Turn;
                    var flags = turn.Flags;
                    var error = turn.Error;
                    // Shutdown interrupts a pending approval/input turn. Keep that
                    // waiting marker until a new turn or a final result replaces it.
                    if (flags.Length == 0 && turn.Status != "active" && turn.TurnStatus == "interrupted" &&
                        previous.TryGetValue(id, out var waiting) && waiting.TurnId == turn.Id)
                        flags = waiting.ActiveFlags;
                    var chat = turn.Status == "active" || unread || error is not null || flags.Length != 0 ||
                        turn.TurnStatus == "failed"
                        ? new ChatState(id, Text(thread["title"]) ?? id, turn.Status, unread,
                            turn.Id, turn.TurnStatus, flags, error) : null;
                    return (Id: id, Cached: cached, Chat: chat);
                }));
                foreach (var item in captured)
                {
                    if (item.Cached.UpdatedAt > 0 && item.Cached.Turn.Status is "idle" or "notLoaded")
                        nextTurns[item.Id] = item.Cached;
                    if (item.Chat is not null) chats.Add(item.Chat);
                }
            }
            cursor = Text(page["nextCursor"]);
            if (cursor is not null && !cursors.Add(cursor)) throw new IOException("Codex повторил страницу списка чатов.");
        } while (cursor is not null);
        _inactiveTurns = nextTurns;
        return new ChatSessionSnapshot(Guid.NewGuid().ToString(), capturedAt, chats.ToArray());
    }

    public Task<ChatContinuationOutcome> ContinueAsync(ChatSessionSnapshot snapshot, CancellationToken cancellationToken)
        => ContinueAsync(snapshot, TimeSpan.Zero, cancellationToken);

    internal static TimeSpan RecoveryGrace(string? codexVersion)
    {
        // The Store build took 22 seconds from a responding window to native
        // recovery in a live switch. Allow that path to settle on that build
        // and newer builds. An unidentified build could have the same recovery.
        return Version.TryParse(codexVersion, out var version) && version < FirstObservedNativeRecovery
            ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(24);
    }

    internal async Task<ChatContinuationOutcome> ContinueAsync(ChatSessionSnapshot snapshot, TimeSpan recoveryGrace,
        CancellationToken cancellationToken)
    {
        var saved = ReadSnapshot();
        if (saved is not null && saved.OperationId != snapshot.OperationId || _database is not null && saved is null)
            return new("Снимок чатов уже обновлён.", snapshot.Chats.Any(chat => chat.Status == "active"));
        var current = saved ?? snapshot;
        if (_database is null) Save(current);
        var candidates = current.Chats.Select((chat, index) => (Chat: chat, Index: index))
            .Where(item => item.Chat is { Status: "active", TurnStatus: "inProgress", TurnId: not null,
                ActiveFlags.Length: 0, Continuation.Length: 0 }).ToArray();
        var started = Stopwatch.GetTimestamp();
        var results = new object();
        var updated = new string?[candidates.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Length),
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 6 },
            async (position, token) =>
        {
            var (chat, index) = candidates[position];
            var attempted = false;

            bool SaveResult(string outcome)
            {
                lock (results)
                {
                    current.Chats[index] = chat with { Continuation = outcome };
                    var persisted = UpdateContinuation(current);
                    updated[position] = persisted ? outcome : "unavailable";
                    return persisted;
                }
            }

            try
            {
                var state = await WaitForContinuationState(chat, token);
                if (state is "interrupted" or "pending")
                {
                    while (recoveryGrace - Stopwatch.GetElapsedTime(started) is { Ticks: > 0 } remaining)
                    {
                        await Task.Delay(remaining < TimeSpan.FromMilliseconds(500)
                            ? remaining : TimeSpan.FromMilliseconds(500), token);
                        if (!HasNewerIndexedTurn(chat)) continue;
                        state = "alreadyStarted";
                        break;
                    }
                    if (state != "alreadyStarted")
                        state = await WaitForContinuationState(chat, token);
                }

                token.ThrowIfCancellationRequested();
                if (state == "interrupted" && HasNewerIndexedTurn(chat)) state = "alreadyStarted";
                if (state != "interrupted")
                {
                    SaveResult(state == "pending" ? "unavailable" : state);
                    return;
                }

                // Persist before sending. An ambiguous transport failure must
                // never cause the same continuation to be sent a second time.
                if (_database is not null &&
                    !_database.TryRecordChatContinuation(_layout.CodexHome, current.OperationId, chat.Id, chat.TurnId!))
                {
                    SaveResult("skipped");
                    return;
                }
                if (!SaveResult("attempted")) return;
                if (HasNewerIndexedTurn(chat))
                {
                    SaveResult("alreadyStarted");
                    return;
                }
                token.ThrowIfCancellationRequested();
                attempted = true;
                await _client.CallAsync(chat.Id, "send_message_to_thread", new JsonObject
                {
                    ["threadId"] = chat.Id, ["hostId"] = "local",
                    ["prompt"] = "Продолжи предыдущую задачу с места остановки после переключения аккаунта Codex. Сначала проверь, что уже выполнено, и продолжай оставшуюся работу в рамках прежних указаний пользователя."
                }, token);
                SaveResult("sent");
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or InvalidOperationException)
            {
                SaveResult(!attempted && HasNewerIndexedTurn(chat) ? "alreadyStarted"
                    : attempted ? "uncertain" : "unavailable");
            }
        });
        var sent = updated.Count(outcome => outcome == "sent");
        var running = updated.Count(outcome => outcome == "alreadyStarted");
        var uncertain = updated.Count(outcome => outcome is "unavailable" or "uncertain");
        return new($"Команды отправлены: {sent}. Новый ход уже запущен: {running}. Требуют проверки: {uncertain}.", uncertain > 0);
    }

    private static string GetContinuationState(ChatState chat, JsonObject detail)
    {
        var turn = detail["turns"]?.AsArray().FirstOrDefault();
        var latestId = Text(turn?["id"]);
        if (latestId is null) return "pending";
        if (latestId != chat.TurnId) return "alreadyStarted";
        if (Flags(detail).Length != 0) return "skipped";
        var status = Text(detail["thread"]?["status"]?["type"]);
        return Text(turn?["status"]) switch
        {
            "interrupted" when status is "idle" or "notLoaded" => "interrupted",
            "inProgress" or "interrupted" => "pending",
            "completed" or "failed" => "skipped",
            _ => "unavailable"
        };
    }

    private bool HasNewerIndexedTurn(ChatState chat)
    {
        var path = Path.Combine(_layout.CodexHome, "thread_history_1.sqlite");
        if (!_files.FileExists(path)) return false;
        try
        {
            using var database = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = """
                SELECT EXISTS (
                    SELECT 1 FROM thread_turns newer
                    WHERE newer.thread_id = $chat AND newer.rollout_ordinal > (
                        SELECT previous.rollout_ordinal FROM thread_turns previous
                        WHERE previous.thread_id = $chat AND previous.turn_id = $turn
                    )
                );
                """;
            command.Parameters.AddWithValue("$chat", chat.Id);
            command.Parameters.AddWithValue("$turn", chat.TurnId!);
            return (long)command.ExecuteScalar()! != 0;
        }
        catch (SqliteException)
        {
            // Releases without the history projection are checked through App Tools.
            return false;
        }
    }

    private HashSet<string> ReadLocalUnreadIds()
    {
        // Older App Tools already returns isUnread. This fallback is optional
        // metadata and must not prevent capturing active turns.
        try
        {
            if (!_files.FileExists(_layout.AuthJsonPath)) return [];
            var sqlite = SqliteRendererState.PathIn(_layout.CodexHome);
            var legacy = Path.Combine(_layout.CodexHome, ".codex-global-state.json");
            var usesSqlite = _files.FileExists(sqlite);
            JsonNode? readState;
            if (usesSqlite)
            {
                var stored = new SqliteRendererState(_layout.CodexHome).ReadUnread();
                readState = stored is null ? null : JsonNode.Parse(stored);
            }
            else
            {
                readState = _files.FileExists(legacy) ?
                    JsonNode.Parse(_files.ReadAllBytes(legacy))?[LocalSidebarTransfer.ReadStateKey] : null;
            }
            return LocalSidebarTransfer.ReadUnreadIds(readState, _files.ReadAllBytes(_layout.AuthJsonPath),
                usesSqlite ? SqliteRendererState.StandardLocalHost : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    private async Task<CachedTurn> ReadTurn(string id, string status, long updatedAt, DateTimeOffset now,
        Lazy<IReadOnlyDictionary<string, CapturedTurn>> indexed, CancellationToken cancellationToken)
    {
        if (status is "idle" or "notLoaded" &&
            _inactiveTurns.TryGetValue(id, out var prior) && prior.UpdatedAt == updatedAt &&
            prior.ListedStatus == status && now - prior.ReadAt < MaximumTurnCacheAge) return prior;

        // Only use terminal indexed turns for unloaded historical chats. The desktop
        // itself must confirm any active turn or a newly finished turn.
        if (status == "notLoaded" && updatedAt > 0 && updatedAt < now.AddMinutes(-1).ToUnixTimeMilliseconds() &&
            indexed.Value.TryGetValue(id, out var historic))
            return new CachedTurn(updatedAt, status, now, historic);

        CapturedTurn turn;
        try
        {
            var detail = await ReadThread(id, cancellationToken);
            var last = detail["turns"]?.AsArray().FirstOrDefault();
            turn = new CapturedTurn(Text(detail["thread"]?["status"]?["type"]) ?? status,
                Text(last?["id"]), Text(last?["status"]), Flags(detail), last?["error"]?.ToJsonString());
        }
        catch (CodexHistoryEncodingException) when (status is "idle" or "notLoaded")
        {
            if (!indexed.Value.TryGetValue(id, out var indexedTurn)) throw;
            turn = indexedTurn with { Status = status };
        }
        return new CachedTurn(updatedAt, status, now, turn);
    }

    private IReadOnlyDictionary<string, CapturedTurn> ReadIndexedLastTurns()
    {
        var turns = new Dictionary<string, CapturedTurn>(StringComparer.Ordinal);
        var path = Path.Combine(_layout.CodexHome, "thread_history_1.sqlite");
        if (!_files.FileExists(path)) return turns;
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
            }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT thread_id, turn_id, status, error_json
                FROM (
                    SELECT thread_id, turn_id, status, error_json,
                        ROW_NUMBER() OVER (PARTITION BY thread_id ORDER BY rollout_ordinal DESC) AS position
                    FROM thread_turns
                )
                WHERE position = 1 AND status IN ('completed', 'failed', 'interrupted')
                """;
            using var row = command.ExecuteReader();
            while (row.Read())
                turns.Add(row.GetString(0), new CapturedTurn("notLoaded", row.GetString(1), row.GetString(2), [],
                    row.IsDBNull(3) ? null : row.GetString(3)));
        }
        catch (SqliteException)
        {
            // The index is an optimization. Older desktops can still report turns.
            turns.Clear();
        }
        return turns;
    }

    private Task<JsonObject> ReadThread(string id, CancellationToken cancellationToken) =>
        _client.CallAsync(id, "read_thread", new JsonObject
        {
            ["threadId"] = id, ["hostId"] = "local", ["turnLimit"] = 1,
            ["includeOutputs"] = false, ["maxOutputCharsPerItem"] = 0
        }, cancellationToken);

    private async Task<string> WaitForContinuationState(ChatState chat, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (HasNewerIndexedTurn(chat)) return "alreadyStarted";
            try { return GetContinuationState(chat, await ReadThread(chat.Id, cancellationToken)); }
            catch (Exception ex) when (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30) &&
                !cancellationToken.IsCancellationRequested &&
                (ex is IOException and not CodexHistoryEncodingException || ex is OperationCanceledException))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
    }

    private static string[] Flags(JsonObject detail) =>
        detail["thread"]?["status"]?["activeFlags"]?.AsArray().Select(x => x?.ToString() ?? "").ToArray() ?? [];

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static long Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;
}
