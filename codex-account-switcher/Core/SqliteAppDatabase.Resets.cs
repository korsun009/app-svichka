using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

public sealed partial class SqliteAppDatabase
{
    private const string ResetFeedKey = "codex.resetFeed.v1";
    private static string ResetLedgerKey(string home) => "codex.resetLedger.v1:" + NormalizeHome(home).ToUpperInvariant();

    private static string ArchivePrefix(string home) => "codex.resetArchive.v1:" +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(NormalizeHome(home).ToUpperInvariant()))) + ":";

    private static List<string> ReadArchive(SqliteCommand cmd, string home, bool idsOnly)
    {
        cmd.Parameters.Clear();
        var prefix = ArchivePrefix(home);
        cmd.CommandText = idsOnly
            ? "SELECT substr(Key,length($prefix)+1) FROM Settings WHERE Key >= $prefix AND Key < $end"
            : "SELECT Value FROM Settings WHERE Key >= $prefix AND Key < $end";
        cmd.Parameters.AddWithValue("$prefix", prefix);
        cmd.Parameters.AddWithValue("$end", prefix + "\uffff");
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        return rows;
    }

    private static string? ReadResetValue(SqliteCommand cmd, string key)
    {
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT Value FROM Settings WHERE Key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        return (string?)cmd.ExecuteScalar();
    }

    private static void WriteResetValue(SqliteCommand cmd, string key, string json)
    {
        cmd.Parameters.Clear();
        cmd.CommandText = "INSERT INTO Settings(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", json);
        cmd.ExecuteNonQuery();
    }

    private static ResetFeed ReadResetFeed(SqliteCommand cmd) =>
        ReadResetValue(cmd, ResetFeedKey) is { } raw ? ResetFeed.Parse(raw) : ResetFeed.Bundled.Value;

    internal bool ImportResetFeed(string raw)
    {
        var next = ResetFeed.Parse(raw);
        using var db = OpenConnection();
        using var transaction = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        if (next.Revision <= ReadResetFeed(cmd).Revision) return false;
        WriteResetValue(cmd, ResetFeedKey, raw);
        transaction.Commit();
        return true;
    }

    private static Dictionary<string, ResetRecord> LoadResetRecords(SqliteCommand cmd, string home)
    {
        var ledger = ReadResetValue(cmd, ResetLedgerKey(home)) is { } raw
            ? JsonSerializer.Deserialize<Dictionary<string, ResetRecord>>(raw, ResetFeed.Json)! : new();
        var archivedIds = ReadArchive(cmd, home, idsOnly: true).ToHashSet(StringComparer.Ordinal);
        foreach (var announcement in ReadResetFeed(cmd).Announcements)
        {
            if (archivedIds.Contains(announcement.Id)) continue;
            if (!ledger.TryGetValue(announcement.Id, out var saved))
                ledger[announcement.Id] = new(announcement, []);
            else if (saved.ArchivedAt is null)
            {
                // Corrected schedules or reset types cannot inherit evidence for the old promise.
                var same = announcement.Kind == saved.Announcement.Kind && announcement.ScheduledUtc == saved.Announcement.ScheduledUtc;
                ledger[announcement.Id] = new(announcement, same ? saved.Accounts : []);
            }
        }
        return ledger;
    }

    internal bool TracksBankedEvents(string home)
    {
        using var db = OpenConnection();
        using var transaction = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        return LoadResetRecords(cmd, home).Values.Any(record => record.Announcement.Kind == "banked");
    }

    internal ResetBoard GetResetBoard(string home)
    {
        using var db = OpenConnection();
        using var transaction = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        var records = LoadResetRecords(cmd, home).Values;
        var history = ReadArchive(cmd, home, idsOnly: false).Select(raw => JsonSerializer.Deserialize<ResetRecord>(raw, ResetFeed.Json)!)
            .OrderByDescending(x => x.ArchivedAt).Select(x => x.Card).ToArray();
        return new(records.OrderBy(x => x.Announcement.StartsAt).Select(x => x.Card).ToArray(), history);
    }

    internal void ReconcileResetSamples(string home, IReadOnlyList<ResetSample> samples, DateTimeOffset now)
    {
        using var db = OpenConnection();
        using var transaction = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        var records = LoadResetRecords(cmd, home);
        var open = records.Values.Where(x => x.ArchivedAt is null).ToArray();
        if (open.Length == 0) return;
        foreach (var record in open)
        {
            var a = record.Announcement;
            var saved = record.Accounts.ToDictionary(x => x.Account.Name, StringComparer.OrdinalIgnoreCase);
            bool overlaps = records.Values.Any(x => x.Announcement.Id != a.Id && x.Announcement.Kind == a.Kind &&
                (x.Announcement.StartsAt - a.StartsAt).Duration() < TimeSpan.FromHours(48));
            var accounts = samples.Select(s => ResetEvidence.Evaluate(a, s, saved.GetValueOrDefault(s.Name), overlaps)).ToArray();
            var complete = a.Placement == "history" && a.Execution == "reported" &&
                accounts.Any(x => x.Account.State == "received") &&
                accounts.All(x => x.Account.State is "received" or "ineligible");
            if (complete)
            {
                WriteResetValue(cmd, ArchivePrefix(home) + a.Id, JsonSerializer.Serialize(new ResetRecord(a, accounts, now), ResetFeed.Json));
                records.Remove(a.Id);
            }
            else records[a.Id] = new(a, accounts);
        }
        WriteResetValue(cmd, ResetLedgerKey(home), JsonSerializer.Serialize(records, ResetFeed.Json));
        transaction.Commit();
    }

    internal bool ForceArchiveReset(string home, string id)
    {
        using var db = OpenConnection();
        using var transaction = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        if (ReadResetValue(cmd, ArchivePrefix(home) + id) != null) return true;
        var records = LoadResetRecords(cmd, home);
        if (!records.TryGetValue(id, out var record) || record.Announcement.Placement != "history")
            throw new InvalidOperationException("resets.archiveUnavailable");
        WriteResetValue(cmd, ArchivePrefix(home) + id, JsonSerializer.Serialize(record with
            { ArchivedAt = DateTimeOffset.UtcNow, Forced = true }, ResetFeed.Json));
        records.Remove(id);
        WriteResetValue(cmd, ResetLedgerKey(home), JsonSerializer.Serialize(records, ResetFeed.Json));
        transaction.Commit();
        return true;
    }
}

