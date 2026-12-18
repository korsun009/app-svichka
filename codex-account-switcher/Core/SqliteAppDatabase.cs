using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

public interface IProfileStore
{
    bool IsProfileSetInitialized(CodexHomeLayout layout);
    IReadOnlyList<ProfileDefinition> LoadProfiles(CodexHomeLayout layout);
    void InitializeProfilesIfMissing(CodexHomeLayout layout, IReadOnlyList<ProfileDefinition> profiles);
    void SaveProfiles(CodexHomeLayout layout, IReadOnlyList<ProfileDefinition> profiles);
}

public sealed partial class SqliteAppDatabase : IProfileStore
{
    private const int SchemaVersion = 3;
    private readonly string _databasePath;
    internal string DataDirectory => Path.GetDirectoryName(_databasePath)!;

    public SqliteAppDatabase(string databasePath)
    {
        _databasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        Initialize();
        SeedCompatibility();
        CleanUpLegacyResetSnapshot();
    }

    public string? GetSetting(string key)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "select Value from Settings where Key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    public void SetSetting(string key, string value)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            insert into Settings(Key, Value)
            values ($key, $value)
            on conflict(Key) do update set Value = excluded.Value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    internal (bool Enabled, int Days, bool IncludeManual) ReadBackupRetention()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            select coalesce((select Value from Settings where Key = 'backupCleanupEnabled'), 'true'),
                   coalesce((select Value from Settings where Key = 'backupRetentionDays'), '30'),
                   coalesce((select Value from Settings where Key = 'backupCleanupManual'), 'false');
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        var enabled = !bool.TryParse(reader.GetString(0), out var configuredEnabled) || configuredEnabled;
        var days = int.TryParse(reader.GetString(1), out var configuredDays) &&
            configuredDays is >= 1 and <= 365 ? configuredDays : 30;
        var manual = bool.TryParse(reader.GetString(2), out var configuredManual) && configuredManual;
        return (enabled, days, manual);
    }

    public string? GetSelectedCodexHome()
    {
        return GetSetting("codexHome");
    }

    public void SetSelectedCodexHome(string codexHome)
    {
        SetSetting("codexHome", Path.GetFullPath(codexHome));
    }

    public bool IsProfileSetInitialized(CodexHomeLayout layout)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "select exists(select 1 from ProfileSets where CodexHome = $codexHome);";
        command.Parameters.AddWithValue("$codexHome", NormalizeHome(layout.CodexHome));
        return Convert.ToInt32(command.ExecuteScalar()) == 1;
    }

    public IReadOnlyList<ProfileDefinition> LoadProfiles(CodexHomeLayout layout)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            select Name, DisplayName, Icon, ToolsJson
            from Profiles
            where CodexHome = $codexHome
            order by SortOrder, DisplayName collate nocase;
            """;
        command.Parameters.AddWithValue("$codexHome", NormalizeHome(layout.CodexHome));

        var profiles = new List<ProfileDefinition>();
        var repairs = new List<(string Name, string DisplayName)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var name = reader.GetString(0);
                var displayName = reader.GetString(1);
                var repairedDisplayName = TextEncodingRepair.Repair(displayName);
                profiles.Add(new ProfileDefinition(name, repairedDisplayName)
                {
                    Icon = reader.IsDBNull(2) ? null : reader.GetString(2),
                    Tools = reader.IsDBNull(3) ? new() : StudioTools.Parse(reader.GetString(3))
                });
                if (!string.Equals(displayName, repairedDisplayName, StringComparison.Ordinal))
                {
                    repairs.Add((name, repairedDisplayName));
                }
            }
        }

        foreach (var repair in repairs)
        {
            using var update = connection.CreateCommand();
            update.CommandText = """
                update Profiles
                set DisplayName = $displayName
                where CodexHome = $codexHome and Name = $name;
                """;
            update.Parameters.AddWithValue("$displayName", repair.DisplayName);
            update.Parameters.AddWithValue("$codexHome", NormalizeHome(layout.CodexHome));
            update.Parameters.AddWithValue("$name", repair.Name);
            update.ExecuteNonQuery();
        }

        return profiles;
    }

    public void InitializeProfilesIfMissing(CodexHomeLayout layout, IReadOnlyList<ProfileDefinition> profiles) =>
        WriteProfiles(layout, profiles, initializeOnly: true);

    public void SaveProfiles(CodexHomeLayout layout, IReadOnlyList<ProfileDefinition> profiles) =>
        WriteProfiles(layout, profiles, initializeOnly: false);

    private void WriteProfiles(CodexHomeLayout layout, IReadOnlyList<ProfileDefinition> profiles, bool initializeOnly)
    {
        var codexHome = NormalizeHome(layout.CodexHome);
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using (var initialize = connection.CreateCommand())
        {
            initialize.Transaction = transaction;
            initialize.CommandText = """
                insert into ProfileSets(CodexHome, InitializedUtc)
                values ($codexHome, $initializedUtc)
                on conflict(CodexHome) do nothing;
                """;
            initialize.Parameters.AddWithValue("$codexHome", codexHome);
            initialize.Parameters.AddWithValue("$initializedUtc", DateTimeOffset.UtcNow.ToString("O"));
            if (initialize.ExecuteNonQuery() == 0 && initializeOnly) return;
        }

        if (!initializeOnly)
        {
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "delete from Profiles where CodexHome = $codexHome;";
            delete.Parameters.AddWithValue("$codexHome", codexHome);
            delete.ExecuteNonQuery();
        }

        for (var index = 0; index < profiles.Count; index++)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                insert into Profiles(CodexHome, Name, DisplayName, SortOrder, CreatedUtc, Icon, ToolsJson)
                values ($codexHome, $name, $displayName, $sortOrder, $createdUtc, $icon, $tools);
                """;
            insert.Parameters.AddWithValue("$codexHome", codexHome);
            insert.Parameters.AddWithValue("$name", profiles[index].Name);
            insert.Parameters.AddWithValue("$displayName", profiles[index].DisplayName);
            insert.Parameters.AddWithValue("$tools", System.Text.Json.JsonSerializer.Serialize(profiles[index].Tools));
            insert.Parameters.AddWithValue("$icon", (object?)profiles[index].Icon ?? DBNull.Value);
            insert.Parameters.AddWithValue("$sortOrder", index);
            insert.Parameters.AddWithValue("$createdUtc", DateTimeOffset.UtcNow.ToString("O"));
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static bool HasStudio(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = "select exists(select 1 from pragma_table_info('Profiles') where Name='ToolsJson')";
        return Convert.ToInt32(check.ExecuteScalar()) == 1;
    }

    private void Initialize()
    {
        using var connection = OpenConnection();
        if (ReadSchemaVersion(connection) == SchemaVersion && HasContinuationOwner(connection) &&
            HasStudio(connection) && HasCompatibilityTables(connection) && HasApiSchema(connection) && HasPeers(connection)) return;

        using var transaction = connection.BeginTransaction();
        var version = ReadSchemaVersion(connection, transaction);
        if (version == SchemaVersion && HasContinuationOwner(connection, transaction) &&
            HasStudio(connection, transaction) && HasCompatibilityTables(connection, transaction) && HasApiSchema(connection, transaction) && HasPeers(connection, transaction)) return;
        if (version > SchemaVersion)
            throw new InvalidDataException("База данных создана более новой версией Svichka.");

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            create table if not exists Settings(
                Key text primary key,
                Value text not null
            );

            create table if not exists Profiles(
                CodexHome text not null,
                Name text not null,
                DisplayName text not null,
                SortOrder integer not null default 0,
                CreatedUtc text not null,
                primary key(CodexHome, Name)
            );

            create table if not exists ProfileSets(
                CodexHome text primary key,
                InitializedUtc text not null
            );

            create table if not exists RemoteConnections(
                Id text primary key,
                DisplayName text not null,
                Type text not null,
                Endpoint text not null,
                ProtectedToken blob not null,
                CreatedUtc text not null
            );

            insert or ignore into ProfileSets(CodexHome, InitializedUtc)
            select CodexHome, min(CreatedUtc)
            from Profiles
            group by CodexHome;
            """;
        command.ExecuteNonQuery();
        command.CommandText = "select exists(select 1 from pragma_table_info('Profiles') where Name = 'Icon');";
        if (Convert.ToInt32(command.ExecuteScalar()) == 0)
        {
            command.CommandText = "alter table Profiles add column Icon text;";
            command.ExecuteNonQuery();
        }
        if (!HasStudio(connection, transaction))
        {
            command.CommandText = "alter table Profiles add column ToolsJson text";
            command.ExecuteNonQuery();
        }
        InitializeChatRuntime(connection, transaction);
        if (!HasContinuationOwner(connection, transaction))
        {
            command.CommandText = "ALTER TABLE chat_continuation_attempts ADD COLUMN operation_id TEXT;";
            command.ExecuteNonQuery();
        }
        InitializeV3Operations(connection, transaction);
        InitializeCompatibility(connection, transaction);
        InitializeApiSchema(connection, transaction);
        InitializePeers(connection, transaction);
        command.CommandText = $"pragma user_version = {SchemaVersion};";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static int ReadSchemaVersion(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "pragma user_version;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private SqliteConnection OpenConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Pooling = false
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    private static string NormalizeHome(string codexHome)
    {
        return Path.GetFullPath(codexHome).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
