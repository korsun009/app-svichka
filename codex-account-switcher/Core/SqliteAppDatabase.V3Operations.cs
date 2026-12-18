using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

internal sealed record ManagedApiKey(string Id, string Label, DateTimeOffset CreatedAt, string Access, string[] Groups);
internal sealed record IssuedApiKey(string Id, string Label, DateTimeOffset CreatedAt, string Access, string Secret, string[] Groups);
internal sealed record OperationLog(DateTimeOffset At, string Event, string Result);

internal enum OperationEvent
{
    SwitchProfile, BeginLogin, FinishLogin, CancelLogin, UpdateProfile, DeleteProfile,
    CreateBackup, RestoreBackup, DeleteBackup, CleanupBackups, LimitsRefresh,
    CreateApiKey, DeleteApiKey, OpenCodex, CodexRunning, CodexClosed, CodexUpdating, ChatCapture
}

internal enum OperationResult { Success, Partial, Failed }

public sealed partial class SqliteAppDatabase
{
    private static void InitializeV3Operations(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            create table if not exists ManagedApiKeys(
                Id text primary key,
                Label text not null,
                CreatedUtc integer not null,
                Access text not null check(Access in ('read','control')),
                SecretHash blob not null
            );
            create table if not exists OperationLogs(
                Id integer primary key,
                AtUtc integer not null,
                Event text not null,
                Result text not null
            );
            create index if not exists OperationLogs_Time on OperationLogs(AtUtc);
            create table if not exists UsageCache(
                CodexHome text not null collate nocase,
                Name text not null collate nocase,
                CredentialVersion text not null,
                Data text not null,
                primary key(CodexHome, Name)
            );
            """;
        command.ExecuteNonQuery();
    }

    internal IssuedApiKey CreateApiKey(string label, string access, string[]? groups = null)
    {
        groups = Remote.ApiCatalog.ValidateGroups(groups ?? Remote.ApiCatalog.LegacyGroups);
        label = label.Trim();
        if (label.Length is < 1 or > 100 || label.Any(char.IsControl))
            throw new ArgumentException("API key name must have 1–100 characters.");
        if (access is not ("read" or "control"))
            throw new ArgumentException("Unknown API key access.");
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var secret = $"cas_{id}_{Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()}";
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            insert into ManagedApiKeys(Id, Label, CreatedUtc, Access, SecretHash, GroupsJson)
            values($id, $label, $created, $access, $hash, $groups)
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$label", label);
        command.Parameters.AddWithValue("$created", now.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$access", access);
        command.Parameters.AddWithValue("$groups", JsonSerializer.Serialize(groups));
        command.Parameters.AddWithValue("$hash", HashApiKey(secret));
        command.ExecuteNonQuery();
        return new(id, label, now, access, secret, groups);
    }

    internal IReadOnlyList<ManagedApiKey> ListApiKeys()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "select Id, Label, CreatedUtc, Access, GroupsJson from ManagedApiKeys order by CreatedUtc desc, Id";
        using var reader = command.ExecuteReader();
        var keys = new List<ManagedApiKey>();
        while (reader.Read())
            keys.Add(new(reader.GetString(0), reader.GetString(1),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)), reader.GetString(3), reader.GetString(4) == "[]" ? Remote.ApiCatalog.LegacyGroups : JsonSerializer.Deserialize<string[]>(reader.GetString(4))!));
        return keys;
    }

    internal bool HasApiKeys()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "select exists(select 1 from ManagedApiKeys);";
        return Convert.ToInt64(command.ExecuteScalar()) == 1;
    }

    internal bool DeleteApiKey(string id)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "delete from ManagedApiKeys where Id = $id";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() > 0;
    }

    internal string? AuthenticateApiKey(string secret) => ApiGrant(secret)?.Access;

    internal Remote.ApiGrant? ApiGrant(string secret)
    {
        if (secret.Length != 85 || !secret.StartsWith("cas_", StringComparison.Ordinal) || secret[20] != '_')
            return null;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "select SecretHash, Access, GroupsJson, Label from ManagedApiKeys where Id = $id";
        command.Parameters.AddWithValue("$id", secret.Substring(4, 16));
        using var reader = command.ExecuteReader();
        return reader.Read() && CryptographicOperations.FixedTimeEquals((byte[])reader[0], HashApiKey(secret))
            ? reader.GetString(2) == "[]" ? new Remote.ApiGrant(reader.GetString(1), Remote.ApiCatalog.LegacyGroups, true)
                : new Remote.ApiGrant(reader.GetString(1), JsonSerializer.Deserialize<string[]>(reader.GetString(2))!, Integration: reader.GetString(3) is "Svichka · Pi" or "Svichka · Paseo")
            : null;
    }

    private static byte[] HashApiKey(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    internal void RecordOperation(OperationEvent kind, OperationResult result, DateTimeOffset? at = null)
    {
        var name = kind switch
        {
            OperationEvent.SwitchProfile => "profile.switch",
            OperationEvent.BeginLogin => "profile.login.begin",
            OperationEvent.FinishLogin => "profile.login.finish",
            OperationEvent.CancelLogin => "profile.login.cancel",
            OperationEvent.UpdateProfile => "profile.update",
            OperationEvent.DeleteProfile => "profile.delete",
            OperationEvent.CreateBackup => "backup.create",
            OperationEvent.RestoreBackup => "backup.restore",
            OperationEvent.DeleteBackup => "backup.delete",
            OperationEvent.CleanupBackups => "backup.cleanup",
            OperationEvent.LimitsRefresh => "limits.refresh",
            OperationEvent.CreateApiKey => "api.key.create",
            OperationEvent.DeleteApiKey => "api.key.delete",
            OperationEvent.OpenCodex => "codex.open",
            OperationEvent.CodexRunning => "codex.status.running",
            OperationEvent.CodexClosed => "codex.status.closed",
            OperationEvent.CodexUpdating => "codex.status.updating",
            OperationEvent.ChatCapture => "chat.capture",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        WriteOperationLog(name, result, at ?? DateTimeOffset.UtcNow);
    }

    internal void RecordLaunchAttempt(CodexLaunchRoute route, CodexLaunchStatus status, long elapsedMs)
    {
        var result = status == CodexLaunchStatus.Ready ? OperationResult.Success :
            status == CodexLaunchStatus.Unavailable ? OperationResult.Partial : OperationResult.Failed;
        var name = FormattableString.Invariant($"codex.launch.{route}.{status}.{elapsedMs}ms").ToLowerInvariant();
        WriteOperationLog(name, result, DateTimeOffset.UtcNow);
    }

    internal void RecordStopAttempt(string status, OperationResult result, long elapsedMs) =>
        WriteOperationLog(FormattableString.Invariant($"codex.stop.{status}.{elapsedMs}ms"), result, DateTimeOffset.UtcNow);

    private void WriteOperationLog(string name, OperationResult result, DateTimeOffset at)
    {
        if (GetLogDays() == 0) return;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            insert into OperationLogs(AtUtc, Event, Result) values($at, $event, $result);
            delete from OperationLogs where Id <=
                (select Id from OperationLogs order by Id desc limit 1 offset 19999);
            """;
        command.Parameters.AddWithValue("$at", at.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$event", name);
        command.Parameters.AddWithValue("$result", result.ToString().ToLowerInvariant());
        command.ExecuteNonQuery();
    }

    internal IReadOnlyList<OperationLog> ListLogs(int limit = 250)
    {
        var days = GetLogDays();
        if (days == 0)
            return [];
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            select AtUtc, Event, Result from OperationLogs
            where AtUtc >= $cutoff order by AtUtc desc, Id desc limit $limit
            """;
        command.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 20_000));
        using var reader = command.ExecuteReader();
        var entries = new List<OperationLog>();
        while (reader.Read())
            entries.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)), reader.GetString(1), reader.GetString(2)));
        return entries;
    }

    internal int GetLogDays() => ReadRetentionDays("logDays", 7);

    internal int ReadRetentionDays(string key, int fallback) =>
        int.TryParse(GetSetting(key), out var days) && days is >= 0 and <= 365 ? days : fallback;

    internal void SetRetention(int backupDays, bool pruneManual, int logDays)
    {
        if (backupDays is < 0 or > 365 || logDays is < 0 or > 365)
            throw new ArgumentOutOfRangeException(nameof(backupDays), "Retention must be between 0 and 365 days.");
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            insert into Settings(Key, Value)
            values('backupCleanupEnabled', $enabled), ('backupRetentionDays', $backup),
                  ('backupCleanupManual', $manual), ('logDays', $log)
            on conflict(Key) do update set Value = excluded.Value
            """;
        command.Parameters.AddWithValue("$enabled", backupDays == 0 ? "false" : "true");
        command.Parameters.AddWithValue("$backup", backupDays == 0 ? 30 : backupDays);
        command.Parameters.AddWithValue("$manual", pruneManual ? "true" : "false");
        command.Parameters.AddWithValue("$log", logDays);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal void PruneLogs(int days, DateTimeOffset now)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = days == 0 ? "delete from OperationLogs" : "delete from OperationLogs where AtUtc < $cutoff";
        if (days != 0)
            command.Parameters.AddWithValue("$cutoff", now.AddDays(-days).ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
    }

    internal IReadOnlyDictionary<string, CodexUsageResult> ReadLimits(string home, Func<string, string>? currentCredentialVersion = null,
        Func<string, string?>? currentAccount = null)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "select Name, Data, CredentialVersion from UsageCache where CodexHome = $home";
        command.Parameters.AddWithValue("$home", home);
        using var reader = command.ExecuteReader();
        var results = new Dictionary<string, CodexUsageResult>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var name = reader.GetString(0);
            var data = JsonSerializer.Deserialize<CodexUsageResult>(reader.GetString(1));
            if (data is null) continue;
            if (currentCredentialVersion is not null && currentCredentialVersion(name) != reader.GetString(2))
            {
                // A rotated login may show this account's last reading, never authorize an action.
                if (data.FetchedAt is null || data.AccountFingerprint is null ||
                    data.AccountFingerprint != currentAccount?.Invoke(name)) continue;
                data = data with { Success = false, LoginRequired = false, Message = "limits.stale" };
            }
            results.Add(name, data);
        }
        return results;
    }

    internal void SaveLimits(string home, string name, string credentialVersion, CodexUsageResult data, bool retainPrior = false)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (retainPrior && !data.Success)
        {
            command.CommandText = "select Data from UsageCache where CodexHome = $home and Name = $name and CredentialVersion = $credential";
            command.Parameters.AddWithValue("$home", home);
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue("$credential", credentialVersion);
            if (command.ExecuteScalar() is string raw && JsonSerializer.Deserialize<CodexUsageResult>(raw) is { } old)
                data = data.KeepLastGood(old);
            command.Parameters.Clear();
        }
        command.CommandText = """
            insert into UsageCache(CodexHome, Name, CredentialVersion, Data)
            values($home, $name, $credential, $data)
            on conflict(CodexHome, Name) do update set CredentialVersion = excluded.CredentialVersion, Data = excluded.Data
            """;
        command.Parameters.AddWithValue("$home", home);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$credential", credentialVersion);
        command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(data));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal void InvalidateLimits(string home, string profile)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "delete from UsageCache where CodexHome = $home and Name = $name";
        command.Parameters.AddWithValue("$home", home);
        command.Parameters.AddWithValue("$name", profile);
        command.ExecuteNonQuery();
    }
}
