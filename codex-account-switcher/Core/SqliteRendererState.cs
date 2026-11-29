using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

internal sealed class SqliteRendererState(string home)
{
    private const string Global = "global";
    private const string Atom = "atom";
    private const string OwnerPrefix = "electron-owner-atoms:";
    private const string ContentOwner = "electron-renderer-content-owner";
    private const string OwnerLookup = "settings-workspace-owner-v1";
    private static readonly string[] Atoms =
    [
        LocalSidebarTransfer.Sections, "unified-sidebar-pinned-order-v1", "unified-sidebar-project-order-v1",
        "flat-project-sidebar-preferences-v1", "unread-thread-ids-by-host-v1", OwnerLookup
    ];
    private static readonly string[] Globals = [.. LocalSidebarTransfer.GlobalKeys, ContentOwner,
        LocalSidebarTransfer.Renderer, LocalSidebarTransfer.ReadStateKey, LocalSidebarTransfer.Atoms];

    // Codex hashes ["local","local",null] for the standard local connection.
    internal static readonly string StandardLocalHost = "local:" + Convert.ToHexString(
        SHA256.HashData("""["local","local",null]"""u8)).ToLowerInvariant();

    internal sealed record Change(string Scope, string Key, string? Original, string Updated);
    internal static string PathIn(string home) => Path.Combine(home, ".codex-global-state.sqlite");

    internal Change[] Transfer(byte[]? fromAuth, byte[] toAuth, Action<Change[]> backup, bool transferUnread = true)
    {
        using var db = Open(SqliteOpenMode.ReadWrite);
        using var tx = db.BeginTransaction();
        var rows = ReadSidebarRows(db, tx);
        var before = Assemble(rows);
        var prepared = LocalSidebarTransfer.PrepareForStorage(JsonSerializer.SerializeToUtf8Bytes(before),
            fromAuth, toAuth, home, useJsonReadState: false, transferUnread);
        var after = prepared is null ? before.DeepClone().AsObject() : JsonNode.Parse(prepared)!.AsObject();
        if (transferUnread && after[LocalSidebarTransfer.ReadStateKey] is JsonObject readState)
            LocalSidebarTransfer.TransferUnread(readState, fromAuth, toAuth, StandardLocalHost);

        var changes = new List<Change>();
        void Add(string scope, string key, JsonNode? original, JsonNode? updated)
        {
            if (JsonNode.DeepEquals(original, updated)) return;
            rows.TryGetValue((scope, key), out var old);
            changes.Add(new(scope, key, old, updated?.ToJsonString() ?? "null"));
        }
        foreach (var key in Globals.Where(key => key is not (ContentOwner or LocalSidebarTransfer.Atoms)))
            Add(Global, key, before[key], after[key]);
        foreach (var (key, value) in after)
        {
            if (value is not JsonObject atoms ||
                (key != LocalSidebarTransfer.Atoms && !key.StartsWith(OwnerPrefix, StringComparison.Ordinal))) continue;
            var scope = key == LocalSidebarTransfer.Atoms ? Atom : key;
            var count = changes.Count;
            foreach (var field in Atoms.Where(field => field != OwnerLookup))
                Add(scope, field, before[key]?[field], atoms[field]);
            // Preserve the existence of split atom scopes in Codex's format.
            if (changes.Count > count && !rows.ContainsKey((Global, key)))
                changes.Add(new(Global, key, null, "{}"));
        }
        if (changes.Count == 0) return [];

        var result = changes.ToArray();
        backup(result);
        foreach (var change in result) Replace(db, tx, change.Scope, change.Key, change.Original, change.Updated);
        tx.Commit();
        return result;
    }

    internal void Rollback(Change[] changes)
    {
        using var db = Open(SqliteOpenMode.ReadWrite);
        using var tx = db.BeginTransaction();
        foreach (var change in changes) Replace(db, tx, change.Scope, change.Key, change.Updated, change.Original);
        tx.Commit();
    }

    internal string? ReadUnread()
    {
        using var db = Open(SqliteOpenMode.ReadOnly);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE scope='global' AND key=$key";
        command.Parameters.AddWithValue("$key", LocalSidebarTransfer.ReadStateKey);
        return command.ExecuteScalar() as string;
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = PathIn(home), Mode = mode, Pooling = false, DefaultTimeout = 4
        }.ToString());
        try
        {
            db.Open();
            using var version = db.CreateCommand();
            version.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(version.ExecuteScalar()) != 1)
                throw new IOException("Неизвестная версия базы настроек Codex.");
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static Dictionary<(string Scope, string Key), string> ReadSidebarRows(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        static string BindKeys(SqliteCommand command, string prefix, string[] keys) =>
            string.Join(",", keys.Select((key, index) =>
            {
                var parameter = "$" + prefix + index;
                command.Parameters.AddWithValue(parameter, key);
                return parameter;
            }));
        var globals = BindKeys(command, "global", Globals);
        var atoms = BindKeys(command, "atom", Atoms);
        command.CommandText = $"""
            SELECT scope, key, value FROM settings
            WHERE (scope='global' AND (key IN ({globals}) OR key GLOB 'electron-owner-atoms:*'))
               OR ((scope='atom' OR scope GLOB 'electron-owner-atoms:*') AND key IN ({atoms}))
            """;
        var rows = new Dictionary<(string Scope, string Key), string>();
        using var row = command.ExecuteReader();
        while (row.Read()) rows.Add((row.GetString(0), row.GetString(1)), row.GetString(2));
        return rows;
    }

    private static JsonObject Assemble(Dictionary<(string Scope, string Key), string> rows)
    {
        var state = new JsonObject();
        foreach (var row in rows.Where(row => row.Key.Scope == Global))
            state[row.Key.Key] = JsonNode.Parse(row.Value);
        foreach (var ((scope, key), value) in rows.Where(row => row.Key.Scope != Global))
        {
            var root = scope == Atom ? LocalSidebarTransfer.Atoms : scope;
            if (state[root] is not JsonObject) state[root] = new JsonObject();
            state[root]![key] = JsonNode.Parse(value);
        }
        return state;
    }

    private static void Replace(SqliteConnection db, SqliteTransaction tx, string scope, string key, string? expected, string? updated)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = (expected, updated) switch
        {
            (null, _) => "INSERT INTO settings(scope,key,value) VALUES($scope,$key,$updated) ON CONFLICT(scope,key) DO NOTHING",
            (_, null) => "DELETE FROM settings WHERE scope=$scope AND key=$key AND value=$expected",
            _ => "UPDATE settings SET value=$updated WHERE scope=$scope AND key=$key AND value=$expected"
        };
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$key", key);
        if (expected is not null) command.Parameters.AddWithValue("$expected", expected);
        if (updated is not null) command.Parameters.AddWithValue("$updated", updated);
        if (command.ExecuteNonQuery() != 1)
            throw new IOException("Состояние боковой панели Codex изменилось во время переключения.");
    }
}
