using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

// The desktop stores unsent local messages separately from its chat transcript.
// Hold only the local composer entries for the lifetime of a single transition.
internal sealed partial class ComposerDrafts
{
    internal static readonly string[] Fields = ["composer-prompt-drafts-v2", "composer-retained-documents-v1",
        "composer-response-annotation-drafts-v1"];
    private readonly Dictionary<string, JsonObject> entries = new();
    private readonly HashSet<string> recoveredKeys = new();
    internal int Available { get; private set; }
    internal int Restored { get; private set; }
    internal bool Incomplete { get; private set; }
    private const int MaxBytes = 16 * 1024 * 1024;

    private static bool IsLocal(string key) => key.StartsWith("local:", StringComparison.Ordinal) &&
        Guid.TryParseExact(key[6..], "D", out _);

    internal static ComposerDrafts Capture(string home)
    {
        var result = new ComposerDrafts();
        result.Visit(home, restore: false, afterLaunch: false);
        return result;
    }

    internal int Restore(string home, bool afterLaunch = false) => entries.Count == 0 ? 0 : Visit(home, restore: true, afterLaunch);

    // Codex stores plain strings, structured prompts and wrappers. Only known empty representations
    // are replaceable; an unrecognised document or attachment may contain newer user input.
    private static bool IsEmpty(JsonNode? node)
    {
        if (node is null) return true;
        if (node is JsonValue scalar) return scalar.TryGetValue<string>(out var text) && text.Length == 0;
        if (node is JsonArray array) return array.Count == 0;
        var obj = node.AsObject();
        if (obj.Count == 0) return true;
        return obj.All(p => p.Key switch
        {
            "draft" or "prompt" or "document" => IsEmpty(p.Value),
            "type" => p.Value is JsonValue type && type.TryGetValue<string>(out var t) && t is "doc" or "paragraph",
            "content" => p.Value is JsonArray children && children.All(IsEmpty),
            "plainTextMode" => p.Value is JsonValue mode && mode.TryGetValue<bool>(out _),
            "pullRequestChecks" or "fileAttachments" or "imageAttachments" => p.Value is JsonArray { Count: 0 },
            _ => false
        });
    }

    private int Visit(string home, bool restore, bool afterLaunch)
    {
        if (restore) { Incomplete = true; Available = 0; Restored = 0; }
        var path = SqliteRendererState.PathIn(home);
        var recovered = new HashSet<string>();
        var missing = new HashSet<string>(entries.Values.SelectMany(row => row.Select(v => v.Key)));
        var available = new HashSet<string>();
        var missingFields = new HashSet<string>();
        // Identify a newer composer across every field before filling any gaps.
        var superseded = new HashSet<string>();
        void ProtectNewerInputs(IReadOnlyDictionary<string, JsonNode?> rows)
        {
            if (!restore) return;
            foreach (var (field, node) in rows)
            {
                if (node is not JsonObject row) continue;
                entries.TryGetValue(field, out var saved);
                foreach (var (key, value) in row)
                    if (missing.Contains(key) && !IsEmpty(value) && !JsonNode.DeepEquals(value, saved?[key]))
                        superseded.Add(key);
            }
            recoveredKeys.ExceptWith(superseded);
            foreach (var key in superseded)
            {
                foreach (var saved in entries.Values) saved.Remove(key);
                foreach (var (field, row) in rows)
                {
                    if (row is not JsonObject obj || IsEmpty(obj[key])) continue;
                    if (!entries.TryGetValue(field, out var saved)) entries[field] = saved = new();
                    saved[key] = obj[key]!.DeepClone();
                }
            }
        }
        JsonObject? Process(string field, JsonObject? current)
        {
            if (!restore)
            {
                if (current is null) return null;
                var copy = new JsonObject();
                foreach (var (key, value) in current)
                    if (IsLocal(key) && !IsEmpty(value)) copy[key] = value!.DeepClone();
                if (copy.Count > 0) entries[field] = copy;
                return null;
            }
            if (!entries.TryGetValue(field, out var saved)) return null;
            var merged = current ?? new JsonObject();
            var changed = false;
            foreach (var (key, value) in saved.ToArray())
            {
                missing.Remove(key);
                if (IsEmpty(merged[key]))
                {
                    merged[key] = value!.DeepClone();
                    recovered.Add(key);
                    changed = true;
                }
                available.Add(key);
            }
            return changed ? merged : null;
        }

        if (File.Exists(path))
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path,
                Mode = restore ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2 }.ToString());
            db.Open();
            using var tx = db.BeginTransaction(deferred: !restore);
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "pragma user_version";
            if (Convert.ToInt32(cmd.ExecuteScalar()) != 1) return 0;
            var rows = new Dictionary<string, JsonNode?>();
            foreach (var field in Fields)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$key", field);
                cmd.CommandText = "select case when length(cast(value as blob)) <= 16777216 then value else 'false' end from settings where scope='atom' and key=$key";
                var raw = cmd.ExecuteScalar() as string;
                rows[field] = raw is null ? null : JsonNode.Parse(raw);
            }
            ProtectNewerInputs(rows);
            foreach (var (field, node) in rows)
            {
                var obj = node as JsonObject;
                if (node is not null && obj is null)
                {
                    if (entries.TryGetValue(field, out var saved)) missingFields.UnionWith(saved.Select(kv => kv.Key));
                    continue;
                }
                var updated = Process(field, obj);
                if (updated is null) continue;
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$key", field);
                cmd.CommandText = "insert into settings(scope,key,value) values ('atom',$key,$value) on conflict(scope,key) do update set value=excluded.value";
                cmd.Parameters.AddWithValue("$value", updated.ToJsonString());
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        else
        {
            var json = Path.Combine(home, ".codex-global-state.json");
            if (!File.Exists(json) || new FileInfo(json).Length > MaxBytes) return 0;
            var files = new RealFileSystem();
            var original = files.ReadAllBytes(json);
            var state = JsonNode.Parse(original);
            if (state is not JsonObject root || root[LocalSidebarTransfer.Atoms] is not null and not JsonObject) return 0;
            var atoms = root[LocalSidebarTransfer.Atoms] as JsonObject ?? new JsonObject();
            if (restore && root[LocalSidebarTransfer.Atoms] is null) root[LocalSidebarTransfer.Atoms] = atoms;
            ProtectNewerInputs(Fields.ToDictionary(field => field, field => atoms[field]));
            foreach (var field in Fields)
            {
                if (atoms[field] is not null and not JsonObject)
                {
                    if (entries.TryGetValue(field, out var saved)) missingFields.UnionWith(saved.Select(kv => kv.Key));
                    continue;
                }
                var updated = Process(field, atoms[field] as JsonObject);
                if (updated is not null && atoms[field] is null) atoms[field] = updated;
            }
            if (recovered.Count > 0)
            {
                var updated = JsonSerializer.SerializeToUtf8Bytes(state);
                if (afterLaunch)
                {
                    if (!TryReplaceLiveJson(json, original, updated)) return 0;
                }
                else files.WriteAllBytesAtomic(json, updated);
            }
        }
        if (restore)
        {
            recoveredKeys.UnionWith(recovered);
            available.ExceptWith(missingFields);
            Available = available.Count;
            Restored = recoveredKeys.Count(available.Contains);
            Incomplete = missing.Count != 0 || missingFields.Count != 0;
        }
        return recovered.Count;
    }
}
