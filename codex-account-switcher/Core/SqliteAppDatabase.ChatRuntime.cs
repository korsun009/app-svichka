using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

public sealed partial class SqliteAppDatabase
{
    internal const string VerifiedDesktopBuild = "26.1120.6357.0";
    internal string DatabasePath => _databasePath;

    internal static void InitializeChatRuntime(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS chat_snapshots (
                codex_home TEXT NOT NULL PRIMARY KEY,
                operation_id TEXT NOT NULL,
                captured_at INTEGER NOT NULL,
                cold_start INTEGER NOT NULL CHECK (cold_start IN (0, 1)),
                payload BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS chat_continuation_attempts (
                codex_home TEXT NOT NULL,
                turn_hash BLOB NOT NULL,
                PRIMARY KEY (codex_home, turn_hash)
            );
            CREATE TABLE IF NOT EXISTS verified_codex_versions (
                version TEXT NOT NULL PRIMARY KEY
            );
            CREATE TABLE IF NOT EXISTS codex_runtime (
                id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                state TEXT NOT NULL CHECK (state IN ('running', 'closed', 'updating')),
                version TEXT,
                observed_at INTEGER NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    internal void SaveChatSnapshot(string codexHome, ChatSessionSnapshot snapshot, byte[] payload, bool coldStart)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO chat_snapshots (codex_home, operation_id, captured_at, cold_start, payload)
            VALUES ($home, $operation, $time, $cold, $payload)
            ON CONFLICT (codex_home) DO UPDATE SET operation_id = excluded.operation_id,
                captured_at = excluded.captured_at, cold_start = excluded.cold_start, payload = excluded.payload
            WHERE excluded.captured_at >= chat_snapshots.captured_at;
            """;
        command.Parameters.AddWithValue("$home", NormalizeHome(codexHome));
        command.Parameters.AddWithValue("$operation", snapshot.OperationId);
        command.Parameters.AddWithValue("$time", snapshot.CapturedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$cold", coldStart);
        command.Parameters.AddWithValue("$payload", payload);
        command.ExecuteNonQuery();
    }

    internal byte[]? ReadChatSnapshot(string codexHome, DateTimeOffset? earliestColdStart = null)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = earliestColdStart is null
            ? "SELECT payload FROM chat_snapshots WHERE codex_home = $home"
            : """
                SELECT payload FROM chat_snapshots
                WHERE codex_home = $home AND cold_start = 1 AND captured_at BETWEEN $earliest AND $now
                """;
        command.Parameters.AddWithValue("$home", NormalizeHome(codexHome));
        if (earliestColdStart is { } earliest)
        {
            command.Parameters.AddWithValue("$earliest", earliest.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        return command.ExecuteScalar() as byte[];
    }

    internal bool UpdateChatSnapshotPayload(string codexHome, string operationId, byte[] bytes)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE chat_snapshots SET payload = $payload WHERE codex_home = $home AND operation_id = $operation
            """;
        command.Parameters.AddWithValue("$payload", bytes);
        command.Parameters.AddWithValue("$home", NormalizeHome(codexHome));
        command.Parameters.AddWithValue("$operation", operationId);
        return command.ExecuteNonQuery() == 1;
    }

    internal void InvalidateColdStartChatSnapshot(string? codexHome = null)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = codexHome is null
            ? "UPDATE chat_snapshots SET cold_start = 0 WHERE cold_start = 1"
            : "UPDATE chat_snapshots SET cold_start = 0 WHERE cold_start = 1 AND codex_home = $home";
        if (codexHome is not null) command.Parameters.AddWithValue("$home", NormalizeHome(codexHome));
        command.ExecuteNonQuery();
    }

    internal bool TryRecordChatContinuation(string codexHome, string operationId, string chatId, string turnId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO chat_continuation_attempts (codex_home, turn_hash, operation_id)
            SELECT $home, $hash, $operation
            WHERE EXISTS (
                SELECT 1 FROM chat_snapshots WHERE codex_home = $home AND operation_id = $operation
            );
            """;
        command.Parameters.AddWithValue("$home", NormalizeHome(codexHome));
        command.Parameters.AddWithValue("$operation", operationId);
        command.Parameters.AddWithValue("$hash",
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { chatId, turnId })));
        return command.ExecuteNonQuery() == 1;
    }

    internal void ReleaseChatContinuation(string codexHome, string operationId, string chatId, string turnId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM chat_continuation_attempts
            WHERE codex_home = $home AND turn_hash = $hash AND operation_id = $operation;
            """;
        command.Parameters.AddWithValue("$home", NormalizeHome(codexHome));
        command.Parameters.AddWithValue("$operation", operationId);
        command.Parameters.AddWithValue("$hash", SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { chatId, turnId })));
        command.ExecuteNonQuery();
    }

    private static bool HasContinuationOwner(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('chat_continuation_attempts') WHERE name='operation_id')";
        return (long)check.ExecuteScalar()! == 1;
    }

    internal void SaveCodexRuntime(string state, string? version, DateTimeOffset observedAt)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO codex_runtime (id, state, version, observed_at) VALUES (1, $state, $version, $observed)
            ON CONFLICT (id) DO UPDATE SET state = excluded.state, version = excluded.version, observed_at = excluded.observed_at;
            """;
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$version", (object?)version ?? DBNull.Value);
        command.Parameters.AddWithValue("$observed", observedAt.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
    }

    internal CodexRuntimeStatus? ReadCodexRuntime()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT runtime.state, runtime.version, verified.version IS NOT NULL, runtime.observed_at
            FROM codex_runtime runtime LEFT JOIN verified_codex_versions verified ON verified.version = runtime.version
            WHERE runtime.id = 1;
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new CodexRuntimeStatus(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetBoolean(2), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)));
    }

    internal bool IsVerifiedCodexVersion(string version)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM verified_codex_versions WHERE version = $version";
        command.Parameters.AddWithValue("$version", version);
        return command.ExecuteScalar() is not null;
    }

    internal void RecordVerifiedCodexVersion(string version)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO verified_codex_versions (version) VALUES ($version)";
        command.Parameters.AddWithValue("$version", version);
        command.ExecuteNonQuery();
    }
}
