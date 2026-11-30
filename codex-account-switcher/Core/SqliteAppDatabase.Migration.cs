using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

public sealed partial class SqliteAppDatabase
{
    private const string OldDataFile = "switcher.db";
    private const string CurrentDataFile = "switcher-v3.db";

    public static SqliteAppDatabase CreateDefault()
    {
        var directory = ResolveDataDirectory();
        var path = Path.Combine(directory, CurrentDataFile);
        if (!DataFileIsPresent(path)) MigrateData(directory);
        if (new FileInfo(path).Length < 100)
            throw new InvalidDataException("База Codex Account Switcher повреждена.");
        return new SqliteAppDatabase(path);
    }

    public static void MigrateDefaultData() => MigrateData(ResolveDataDirectory());

    internal static void MigrateData(string directory, string? discoveredHome = null)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        using var migrationLock = LockMigration(directory);

        var destination = Path.Combine(directory, CurrentDataFile);
        if (DataFileIsPresent(destination))
        {
            VerifyMigration(destination);
            return;
        }

        var source = Path.Combine(directory, OldDataFile);
        var staging = destination + ".migrating";
        try
        {
            DeleteStagingFiles(staging);
            if (DataFileIsPresent(source)) CopyLegacyDatabase(source, staging);
            else if (DataFileIsPresent(source + "-wal") || DataFileIsPresent(source + "-journal"))
                throw new InvalidDataException("Требуется основной файл прежней базы Codex Account Switcher.");

            var database = new SqliteAppDatabase(staging);
            var selectedHome = database.GetSelectedCodexHome() ?? discoveredHome ?? CodexHomeLocator.FindCodexHome();
            if (!string.IsNullOrWhiteSpace(selectedHome))
                ImportLegacyJson(database, CodexHomeLayout.FromHome(selectedHome));

            VerifyMigration(staging);
            File.Move(staging, destination);
        }
        finally
        {
            DeleteStagingFiles(staging);
        }
    }

    private static void CopyLegacyDatabase(string source, string staging)
    {
        if (new FileInfo(source).Length < 100)
            throw new InvalidDataException("Старая база Codex Account Switcher повреждена.");

        try
        {
            using var oldDatabase = OpenMigrationConnection(source, SqliteOpenMode.ReadOnly);
            using var newDatabase = OpenMigrationConnection(staging, SqliteOpenMode.ReadWriteCreate);
            oldDatabase.BackupDatabase(newDatabase);

            VerifyIntegrity(newDatabase);
            using var command = newDatabase.CreateCommand();
            command.CommandText = "pragma journal_mode = delete;";
            if (!string.Equals(command.ExecuteScalar() as string, "delete", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Не удалось завершить перенос журнала старой базы.");
            command.CommandText = """
                select exists(select 1 from sqlite_schema
                    where type = 'table' and name in ('Settings', 'Profiles', 'ProfileSets', 'RemoteConnections'));
                """;
            if (Convert.ToInt32(command.ExecuteScalar()) == 0)
                throw new InvalidDataException("В старой базе отсутствуют таблицы Codex Account Switcher.");
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 11 or 26)
        {
            throw new InvalidDataException("Старая база Codex Account Switcher повреждена.", exception);
        }
    }

    private static void ImportLegacyJson(SqliteAppDatabase database, CodexHomeLayout layout)
    {
        var path = Path.Combine(layout.ProfilesDirectory, "profiles.json");
        if (database.IsProfileSetInitialized(layout) || !File.Exists(path)) return;

        var registry = JsonSerializer.Deserialize<ProfileRegistry>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Не удалось прочитать прежний список профилей.");
        if (registry.Profiles is null)
            throw new InvalidDataException("В прежнем списке профилей отсутствует массив профилей.");
        database.InitializeProfilesIfMissing(layout, AccountSwitcherService.NormalizeProfiles(registry.Profiles));
    }

    private static void VerifyMigration(string path)
    {
        using var connection = OpenMigrationConnection(path, SqliteOpenMode.ReadOnly);
        VerifyIntegrity(connection);
        if (ReadSchemaVersion(connection) != SchemaVersion)
            throw new InvalidDataException("Схема подготовленной базы Codex Account Switcher не прошла проверку.");

        // Prepare these reads to verify the original stores are still usable after upgrading the snapshot.
        using var command = connection.CreateCommand();
        command.CommandText = """
            select Key, Value from Settings limit 0;
            select CodexHome, Name, DisplayName, SortOrder, CreatedUtc, Icon from Profiles limit 0;
            select CodexHome, InitializedUtc from ProfileSets limit 0;
            select Id, DisplayName, Type, Endpoint, ProtectedToken, CreatedUtc from RemoteConnections limit 0;
            """;
        command.ExecuteNonQuery();
    }

    private static void VerifyIntegrity(SqliteConnection connection)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "pragma integrity_check;";
        if (!string.Equals(check.ExecuteScalar() as string, "ok", StringComparison.Ordinal))
            throw new InvalidDataException("Проверка целостности базы Codex Account Switcher не пройдена.");
    }

    private static SqliteConnection OpenMigrationConnection(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static FileStream LockMigration(string directory)
    {
        var lockPath = Path.Combine(directory, "migration-v3.lock");
        for (var retry = 0; ; retry++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception) when (retry < 300 && (exception.HResult & 0xffff) is 32 or 33)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static void DeleteStagingFiles(string path)
    {
        File.Delete(path);
        File.Delete(path + "-journal");
        File.Delete(path + "-wal");
        File.Delete(path + "-shm");
    }

    private static bool DataFileIsPresent(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Недопустимое расположение файла базы Codex Account Switcher.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string ResolveDataDirectory()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable("CODEX_SWITCHER_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDirectory)) return Path.GetFullPath(overrideDirectory);

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "CodexAccountSwitcher");
    }
}
