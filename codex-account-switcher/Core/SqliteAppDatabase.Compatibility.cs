using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

internal sealed record CodexCompatibilityImport(int Revision, bool Changed);

public sealed partial class SqliteAppDatabase
{
    private const string DismissedReleaseKey = "dismissedSwitcherRelease";
    private const string ReleaseOfferKey = "lastSwitcherReleaseOffer";
    private const int MaximumReleaseOfferLength = 96 * 1024;

    internal string? GetReleaseOffer() =>
        GetSetting(ReleaseOfferKey) is { Length: > 0 and <= MaximumReleaseOfferLength } value ? value : null;

    internal bool SaveReleaseOffer(string? offer)
    {
        if (offer is not null)
        {
            if (offer.Length > MaximumReleaseOfferLength)
                throw new ArgumentException($"{Localizer.AppName} release offer exceeds storage limit.");
            using var parsed = JsonDocument.Parse(offer);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"Invalid {Localizer.AppName} release offer.");
        }
        // Authenticity and installation matching are checked by the Electron update client on every read.
        SetSetting(ReleaseOfferKey, offer ?? "");
        return true;
    }

    private static bool HasCompatibilityTables(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = """
            SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND
                name IN ('codex_compatibility_versions', 'codex_compatibility_state');
            """;
        return (long)check.ExecuteScalar()! == 2;
    }

    private static void InitializeCompatibility(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (HasCompatibilityTables(connection, transaction)) return;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS codex_compatibility_versions (
                version TEXT NOT NULL PRIMARY KEY,
                verified INTEGER NOT NULL DEFAULT 0 CHECK (verified IN (0, 1)),
                recovery_grace_seconds INTEGER CHECK (recovery_grace_seconds IN (2, 30)),
                observed INTEGER NOT NULL DEFAULT 0 CHECK (observed IN (0, 1)),
                verified_on TEXT,
                verification TEXT
            );
            CREATE TABLE IF NOT EXISTS codex_compatibility_state (
                id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                revision INTEGER NOT NULL CHECK (revision >= 1)
            );
            """;
        command.ExecuteNonQuery();

        // Legacy builds stored known version strings without retaining evidence.
        // Carry those observations forward; the catalog supplies verification.
        command.CommandText = """
            SELECT version FROM verified_codex_versions
            UNION SELECT version FROM codex_runtime WHERE version IS NOT NULL;
            """;
        var observed = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var version = reader.GetString(0);
                if (CodexCompatibilityCatalog.TryParsePackageVersion(version, out _))
                    observed.Add(version);
            }
        }
        foreach (var version in observed)
            RecordObservedCodexVersion(connection, transaction, version);
    }

    private void SeedCompatibility()
    {
        var catalog = CodexCompatibilityCatalog.Bundled;
        using (var connection = OpenConnection())
        {
            if (ReadCompatibilityRevision(connection) >= catalog.Revision) return;
        }
        ApplyCompatibilityCatalog(catalog);
    }

    private static int ReadCompatibilityRevision(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT revision FROM codex_compatibility_state WHERE id = 1";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    internal CodexCompatibilityImport ApplyCompatibilityCatalog(CodexCompatibilityCatalog catalog)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        var previousRevision = ReadCompatibilityRevision(connection, transaction);
        if (catalog.Revision <= previousRevision)
            return new(previousRevision, false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM codex_compatibility_versions WHERE observed = 0;
            UPDATE codex_compatibility_versions SET verified = 0, recovery_grace_seconds = NULL,
                verified_on = NULL, verification = NULL WHERE observed = 1;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            INSERT INTO codex_compatibility_versions (version, verified, recovery_grace_seconds, verified_on, verification)
            VALUES ($version, $verified, $grace, $date, $evidence)
            ON CONFLICT (version) DO UPDATE SET verified = excluded.verified,
                recovery_grace_seconds = excluded.recovery_grace_seconds,
                verified_on = excluded.verified_on, verification = excluded.verification;
            """;
        var version = command.Parameters.Add("$version", SqliteType.Text);
        var verified = command.Parameters.Add("$verified", SqliteType.Integer);
        var grace = command.Parameters.Add("$grace", SqliteType.Integer);
        var date = command.Parameters.Add("$date", SqliteType.Text);
        var evidence = command.Parameters.Add("$evidence", SqliteType.Text);
        foreach (var entry in catalog.Versions)
        {
            version.Value = entry.Version;
            verified.Value = entry.Verified;
            grace.Value = entry.RecoveryGraceSeconds;
            date.Value = (object?)entry.VerifiedOn ?? DBNull.Value;
            evidence.Value = (object?)entry.Verification ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO codex_compatibility_state (id, revision) VALUES (1, $revision)
            ON CONFLICT (id) DO UPDATE SET revision = excluded.revision;
            """;
        command.Parameters.AddWithValue("$revision", catalog.Revision);
        command.ExecuteNonQuery();
        transaction.Commit();
        return new(catalog.Revision, true);
    }

    private static void RecordObservedCodexVersion(SqliteConnection connection, SqliteTransaction transaction, string version)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO codex_compatibility_versions (version, observed) VALUES ($version, 1)
            ON CONFLICT (version) DO UPDATE SET observed = 1 WHERE observed = 0;
            """;
        command.Parameters.AddWithValue("$version", version);
        command.ExecuteNonQuery();
    }

    internal bool IsVerifiedCodexVersion(string version)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM codex_compatibility_versions WHERE version = $version AND verified = 1";
        command.Parameters.AddWithValue("$version", version);
        return command.ExecuteScalar() is not null;
    }

    internal int? ReadCodexRecoveryGraceSeconds(string version)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT recovery_grace_seconds FROM codex_compatibility_versions WHERE version = $version";
        command.Parameters.AddWithValue("$version", version);
        return command.ExecuteScalar() is long seconds ? checked((int)seconds) : null;
    }

    internal string? GetDismissedRelease()
    {
        var value = GetSetting(DismissedReleaseKey);
        var deadline = GetSetting("releaseRemindAfter");
        if (DateTimeOffset.TryParse(deadline, out var until) && until <= DateTimeOffset.UtcNow) return null;
        return ParseSwitcherRelease(value) is not null ? value : null;
    }

    internal string DismissRelease(string version)
    {
        var next = ParseSwitcherRelease(version) ?? throw new ArgumentException($"Invalid {Localizer.AppName} release version.");
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$key", DismissedReleaseKey);
        command.CommandText = "SELECT Value FROM Settings WHERE Key = $key";
        var previous = command.ExecuteScalar() as string;
        if (ParseSwitcherRelease(previous) is { } parsed && parsed > next)
            return previous!;
        if (previous == version)
        {
            command.CommandText = "SELECT Value FROM Settings WHERE Key='releaseRemindAfter'";
            if (DateTimeOffset.TryParse(command.ExecuteScalar() as string, out var until) && until > DateTimeOffset.UtcNow)
                return version;
        }
        command.CommandText = """
            INSERT INTO Settings(Key, Value) VALUES ($key, $version)
            ON CONFLICT (Key) DO UPDATE SET Value = excluded.Value;
            """;
        command.Parameters.AddWithValue("$version", version);
        command.ExecuteNonQuery();
        command.CommandText = "SELECT Value FROM Settings WHERE Key='releaseReminderCount'";
        var count = previous == version && int.TryParse(command.ExecuteScalar() as string, out var saved)
            ? Math.Clamp(saved, 0, 36500) + 1 : 1;
        command.CommandText = "INSERT OR REPLACE INTO Settings(Key,Value) VALUES ('releaseReminderCount',$count),('releaseRemindAfter',$until)";
        command.Parameters.AddWithValue("$count", count.ToString());
        command.Parameters.AddWithValue("$until", DateTimeOffset.UtcNow.AddDays(count).ToString("O"));
        command.ExecuteNonQuery();
        transaction.Commit();
        return version;
    }

    private static Version? ParseSwitcherRelease(string? value) =>
        Version.TryParse(value, out var parsed) && parsed.Build >= 0 && parsed.Revision == -1 &&
        parsed.ToString(3) == value ? parsed : null;
}
