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
    ChatMonitorStamp? MonitorStamp = null)
{
    // Computed only by a fresh scan. Background switch admission never trusts a cached snapshot.
    internal bool HasUncertainActivity { get; init; }
}

public sealed record ChatContinuationDetail(string Id, string Title, string State);
public sealed record ChatContinuationOutcome(string Message, bool RequiresReview, int Sent = 0, int Resumed = 0,
    int Unconfirmed = 0, ChatContinuationDetail[]? Chats = null)
{
    internal bool AwaitingObservation => Chats?.Any(chat => chat.State is "unavailable" or "pending") == true;
}

internal sealed record PendingChatObservation(ChatSessionService Service, ChatSessionSnapshot Snapshot,
    string Owner, SqliteAppDatabase Database)
{
    internal const string OwnerKey = "switchObservationOwner";
    private bool IsCurrent() => Database.GetSetting(OwnerKey) == Owner;

    internal async Task<ChatContinuationOutcome?> FollowAsync(ChatContinuationOutcome outcome,
        Action<ChatContinuationOutcome> report, TimeSpan interval, CancellationToken token)
    {
        while (IsCurrent())
        {
            report(outcome);
            if (!outcome.AwaitingObservation) return outcome;
            await Task.Delay(interval, token);
            if (!IsCurrent()) break;
            outcome = await Service.RecheckAsync(Snapshot, outcome, token);
            token.ThrowIfCancellationRequested();
        }
        return null;
    }
}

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
            // snapshot. The snapshot is shown in the UI; its details stay out of diagnostic logs.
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
        var uncertain = false;
        var client = _client.ForDesktopOperation();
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
            var page = await client.CallAsync(caller, "list_threads", arguments, cancellationToken);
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
                    var cached = await ReadTurn(client, id, status, updatedAt, capturedAt, indexedTurns, cancellationToken);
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
                    var busy = status is not ("idle" or "notLoaded") ||
                        turn.Status is not ("idle" or "notLoaded") || turn.TurnStatus == "inProgress";
                    return (Id: id, Cached: cached, Chat: chat, Busy: busy);
                }));
                foreach (var item in captured)
                {
                    if (item.Cached.UpdatedAt > 0 && item.Cached.Turn.Status is "idle" or "notLoaded")
                        nextTurns[item.Id] = item.Cached;
                    uncertain |= item.Busy;
                    if (item.Chat is not null) chats.Add(item.Chat);
                }
            }
            cursor = Text(page["nextCursor"]);
            if (cursor is not null && !cursors.Add(cursor)) throw new IOException("Codex повторил страницу списка чатов.");
        } while (cursor is not null);
        _inactiveTurns = nextTurns;
        return new ChatSessionSnapshot(Guid.NewGuid().ToString(), capturedAt, chats.ToArray()) { HasUncertainActivity = uncertain };
    }

    public Task<ChatContinuationOutcome> ContinueAsync(ChatSessionSnapshot snapshot, CancellationToken cancellationToken)
        => ContinueAsync(snapshot, TimeSpan.Zero, cancellationToken);

    internal static TimeSpan RecoveryGrace(string? codexVersion, SqliteAppDatabase? database = null)
    {
        var seconds = codexVersion is null ? null : database?.ReadCodexRecoveryGraceSeconds(codexVersion);
        return TimeSpan.FromSeconds(seconds ?? CodexCompatibilityCatalog.DefaultRecoveryGraceSeconds(codexVersion));
    }

    internal static bool IsContinuationCandidate(ChatState chat) =>
        chat is { Status: "active", TurnStatus: "inProgress", TurnId: { Length: > 0 },
            ActiveFlags.Length: 0, Continuation: "" or "unavailable" or "pending" };

    internal async Task<ChatContinuationOutcome> ContinueAsync(ChatSessionSnapshot snapshot, TimeSpan recoveryGrace,
        CancellationToken cancellationToken, long? windowReadyTimestamp = null, Action? onGraceElapsed = null,
        Action? beforeSend = null, Action? onRechecking = null, TimeSpan? observationWindow = null,
        TimeSpan? observationPollInterval = null)
    {
        var started = windowReadyTimestamp ?? Stopwatch.GetTimestamp();
        cancellationToken.ThrowIfCancellationRequested();
        var saved = ReadSnapshot();
        if (saved is not null && saved.OperationId != snapshot.OperationId || _database is not null && saved is null)
            return new("Снимок чатов уже обновлён.", snapshot.Chats.Any(chat => chat.Status == "active"));
        var original = saved ?? snapshot;
        var current = original with { Chats = original.Chats.ToArray() };
        if (_database is null) Save(current);
        var candidates = current.Chats.Select((chat, index) => (Chat: chat, Index: index))
            .Where(item => IsContinuationCandidate(item.Chat)).ToArray();
        var client = candidates.Length == 0 ? _client : _client.ForDesktopOperation();
        var parallel = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 6 };
        var journalLock = new object();
        var excluded = new string?[candidates.Length];

        bool SaveResult(int position, string outcome)
        {
            var (chat, index) = candidates[position];
            lock (journalLock)
            {
                current.Chats[index] = chat with { Continuation = outcome };
                return UpdateContinuation(current);
            }
        }

        async Task ObserveOnce(CancellationToken observeToken)
        {
            var options = new ParallelOptions { CancellationToken = observeToken, MaxDegreeOfParallelism = 6 };
            await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Length), options, async (position, token) =>
            {
                if (excluded[position] is not null) return;
                var state = await ObserveContinuation(client, candidates[position].Chat, token);
                if (state is "alreadyStarted" or "skipped") excluded[position] = state;
            });
        }

        if (candidates.Length != 0)
        {
            // The deadline also bounds any in-flight observation. If native
            // recovery accounts for every chat, keep the countdown until expiry.
            var remaining = recoveryGrace - Stopwatch.GetElapsedTime(started);
            if (remaining > TimeSpan.Zero)
            {
                using var observation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                observation.CancelAfter(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)));
                try
                {
                    while (true)
                    {
                        await ObserveOnce(observation.Token);
                        await Task.Delay(excluded.All(state => state is not null)
                            ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(1), observation.Token);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && observation.IsCancellationRequested) { }
                while ((remaining = recoveryGrace - Stopwatch.GetElapsedTime(started)) > TimeSpan.Zero)
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), cancellationToken);
            }
            else if (recoveryGrace == TimeSpan.Zero)
            {
                await ObserveOnce(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            onGraceElapsed?.Invoke();
        }

        var superseded = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Length), parallel, async (position, token) =>
        {
            var chat = candidates[position].Chat;
            var claimed = false;
            var mayHaveDispatched = false;

            void Record(string outcome)
            {
                if (!SaveResult(position, outcome)) Interlocked.Exchange(ref superseded, 1);
            }

            try
            {
                var (state, verifiedClient) = excluded[position] is { } known ? (known, client) :
                    await WaitForContinuationState(client, chat, token, observationWindow ?? TimeSpan.FromSeconds(30),
                        observationPollInterval ?? TimeSpan.FromSeconds(1), onRechecking);
                if (state == "interrupted") state = IndexedContinuationState(chat) ?? state;
                token.ThrowIfCancellationRequested();
                if (state != "interrupted")
                {
                    Record(state);
                    return;
                }

                if (_database is not null)
                {
                    claimed = _database.TryRecordChatContinuation(_layout.CodexHome, current.OperationId, chat.Id, chat.TurnId!);
                    if (!claimed)
                    {
                        // An earlier delivery may have lost its reply.
                        Record("uncertain");
                        return;
                    }
                }
                if (!SaveResult(position, "attempted"))
                {
                    Interlocked.Exchange(ref superseded, 1);
                    return;
                }
                var indexed = IndexedContinuationState(chat);
                if (indexed is not null)
                {
                    Record(indexed);
                    return;
                }
                token.ThrowIfCancellationRequested();
                var receipt = await verifiedClient.CallAsync(chat.Id, "send_message_to_thread", new JsonObject
                {
                    ["threadId"] = chat.Id, ["hostId"] = "local",
                    ["prompt"] = "Продолжи предыдущую задачу с места остановки после переключения аккаунта Codex. Сначала проверь, что уже выполнено, и продолжай оставшуюся работу в рамках прежних указаний пользователя."
                }, token, () =>
                {
                    beforeSend?.Invoke();
                    token.ThrowIfCancellationRequested();
                    mayHaveDispatched = true;
                });
                // The verified desktop replies with the actual target thread ID.
                Record(Text(receipt["threadId"]) == chat.Id ? "sent" : "uncertain");
            }
            catch (CodexRequestNotSentException)
            {
                mayHaveDispatched = false;
                Record("unavailable");
                token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or InvalidOperationException)
            {
                Record(mayHaveDispatched ? "uncertain" : IndexedContinuationState(chat) ?? "unavailable");
                token.ThrowIfCancellationRequested();
            }
            finally
            {
                if (claimed && !mayHaveDispatched)
                    _database!.ReleaseChatContinuation(_layout.CodexHome, current.OperationId, chat.Id, chat.TurnId!);
            }
        });
        if (superseded != 0) return new("Снимок чатов уже обновлён.", true);
        return SnapshotOutcome(current);
    }

    internal ChatContinuationOutcome? ReadIncompleteOutcome(ChatSessionSnapshot captured)
    {
        var saved = ReadSnapshot();
        return saved?.OperationId == captured.OperationId ? SnapshotOutcome(saved) : null;
    }

    private static ChatContinuationOutcome SnapshotOutcome(ChatSessionSnapshot snapshot) =>
        Summarize(snapshot.Chats.Where(chat => IsContinuationCandidate(chat) || chat.Continuation is
            "sent" or "alreadyStarted" or "uncertain" or "attempted")
            .Select(chat => new ChatContinuationDetail(chat.Id, chat.Title,
                chat.Continuation.Length == 0 ? "unavailable" : chat.Continuation)).ToArray());

    private static ChatContinuationOutcome Summarize(ChatContinuationDetail[] details)
    {
        var sent = details.Count(chat => chat.State == "sent");
        var running = details.Count(chat => chat.State == "alreadyStarted");
        var uncertain = details.Length - sent - running;
        return new($"Команды отправлены: {sent}. Чаты уже продолжились: {running}. Требуют проверки: {uncertain}.",
            uncertain > 0, sent, running, uncertain, details);
    }

    internal async Task<ChatContinuationOutcome> RecheckAsync(ChatSessionSnapshot captured,
        ChatContinuationOutcome previous, CancellationToken token)
    {
        var details = previous.Chats!.ToArray();
        var original = captured.Chats.ToDictionary(chat => chat.Id);
        var client = _client.ForDesktopOperation();
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 6 };
        await Parallel.ForEachAsync(Enumerable.Range(0, details.Length), options, async (i, cancellation) =>
        {
            var detail = details[i];
            if (detail.State is not ("unavailable" or "pending")) return;
            var state = await ObserveContinuation(client, original[detail.Id], cancellation, requireCapturedTurn: true);
            // A late observation cannot send a command. An interrupted or finished captured
            // turn is reported separately from an unverified or newly resumed turn.
            details[i] = detail with { State = state };
        });
        return Summarize(details);
    }

    private async Task<string> ObserveContinuation(ICodexAppToolsClient client, ChatState chat, CancellationToken token,
        bool requireCapturedTurn = false)
    {
        var indexed = IndexedContinuationState(chat);
        if (indexed is not null) return indexed;
        try
        {
            var detail = await ReadThread(client, chat.Id, token, requireCapturedTurn ? 8 : 1);
            return GetContinuationState(chat, detail, requireCapturedTurn);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            return IndexedContinuationState(chat) ?? "unavailable";
        }
    }

    private static string GetContinuationState(ChatState chat, JsonObject detail, bool requireCapturedTurn)
    {
        if (Text(detail["thread"]?["id"]) is { } id && id != chat.Id) return "unavailable";
        var turns = detail["turns"]?.AsArray();
        var turn = turns?.FirstOrDefault();
        var latestId = Text(turn?["id"]);
        if (requireCapturedTurn && (turns is null || !turns.Any(row => Text(row?["id"]) == chat.TurnId)))
            return "pending";
        if (Flags(detail).Length != 0) return "skipped";
        if (latestId is null) return "pending";
        if (latestId != chat.TurnId) return "alreadyStarted";
        var status = Text(detail["thread"]?["status"]?["type"]);
        return Text(turn?["status"]) switch
        {
            "interrupted" when status is "idle" or "notLoaded" => "interrupted",
            "inProgress" when status == "active" => "alreadyStarted",
            "inProgress" or "interrupted" => "pending",
            "completed" or "failed" => "skipped",
            _ => "unavailable"
        };
    }

    private string? IndexedContinuationState(ChatState chat)
    {
        var path = Path.Combine(_layout.CodexHome, "thread_history_1.sqlite");
        if (!_files.FileExists(path)) return null;
        try
        {
            using var database = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = """
                SELECT CASE
                    WHEN EXISTS (SELECT 1 FROM thread_turns newer WHERE newer.thread_id = captured.thread_id
                        AND newer.rollout_ordinal > captured.rollout_ordinal) THEN 'alreadyStarted'
                    WHEN captured.status IN ('completed', 'failed') THEN 'skipped'
                END
                FROM thread_turns captured WHERE captured.thread_id = $chat AND captured.turn_id = $turn;
                """;
            command.Parameters.AddWithValue("$chat", chat.Id);
            command.Parameters.AddWithValue("$turn", chat.TurnId!);
            return command.ExecuteScalar() as string;
        }
        catch (SqliteException)
        {
            // Releases without the history projection are checked through App Tools.
            return null;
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

    private async Task<CachedTurn> ReadTurn(ICodexAppToolsClient client, string id, string status, long updatedAt, DateTimeOffset now,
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
            var detail = await ReadThread(client, id, cancellationToken);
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

    private static Task<JsonObject> ReadThread(ICodexAppToolsClient client, string id, CancellationToken cancellationToken, int turnLimit = 1) =>
        client.CallAsync(id, "read_thread", new JsonObject
        {
            ["threadId"] = id, ["hostId"] = "local", ["turnLimit"] = turnLimit,
            ["includeOutputs"] = false, ["maxOutputCharsPerItem"] = 0
        }, cancellationToken);

    private async Task<(string State, ICodexAppToolsClient Client)> WaitForContinuationState(ICodexAppToolsClient client, ChatState chat,
        CancellationToken cancellationToken, TimeSpan observationWindow, TimeSpan pollInterval, Action? onRechecking)
    {
        var started = Stopwatch.GetTimestamp();
        var rechecking = false;
        var state = "unavailable";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(observationWindow + TimeSpan.FromSeconds(60));
        while (true)
        {
            try
            {
                // A recovered window can belong to a new desktop process. Bind the read
                // and any subsequently authorized first dispatch to the same instance.
                if (rechecking) client = _client.ForDesktopOperation();
                state = await ObserveContinuation(client, chat, limit.Token, rechecking);
                cancellationToken.ThrowIfCancellationRequested();
                if (state is not ("pending" or "unavailable")) return (state, client);
                if (onRechecking is null && (state == "pending" || Stopwatch.GetElapsedTime(started) >= observationWindow))
                    return (state, client);
                if (!rechecking && Stopwatch.GetElapsedTime(started) >= observationWindow)
                {
                    rechecking = true;
                    onRechecking?.Invoke();
                }
                await Task.Delay(pollInterval, limit.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && limit.IsCancellationRequested)
            {
                return (state, client);
            }
        }
    }

    private static string[] Flags(JsonObject detail) =>
        detail["thread"]?["status"]?["activeFlags"]?.AsArray().Select(x => x?.ToString() ?? "").ToArray() ?? [];

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static long Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;
}
