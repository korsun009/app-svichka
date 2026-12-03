using System.Text.Json;
using Microsoft.Data.Sqlite;
using CodexAccountSwitcher.Remote;

namespace CodexAccountSwitcher.Core;

internal sealed record ApiConfiguration(bool Enabled, int Port);
internal sealed record CompanionLink(string Id, string DisplayName, string Endpoint, string Access, string[] Groups, DateTimeOffset CreatedUtc);
internal sealed record CompanionCredential(CompanionLink Link, byte[] ProtectedToken);

public sealed partial class SqliteAppDatabase
{
    private static bool HasApiSchema(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "select count(*) from sqlite_master where type='table' and name='CompanionReceipts'";
        return Convert.ToInt32(query.ExecuteScalar()) == 1;
    }

    private static void InitializeApiSchema(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (HasApiSchema(connection, transaction)) return;
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            alter table ManagedApiKeys add column GroupsJson text not null default '[]';
            create table CompanionLinks(Id text primary key, Label text not null, Endpoint text not null,
                Access text not null, GroupsJson text not null, ProtectedToken blob not null, CreatedUtc integer not null);
            create table CompanionReceipts(LinkId text not null, JobId text not null, Outcome text not null,
                primary key(LinkId,JobId));
            insert or ignore into Settings(Key,Value) select 'apiConfiguration','{"enabled":true,"port":8766}'
                where exists(select 1 from ManagedApiKeys);
            """;
        query.ExecuteNonQuery();
    }

    internal string GetInstallationId()
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "insert or ignore into Settings(Key,Value) values('companionInstance',$id)";
        cmd.Parameters.AddWithValue("$id",Guid.NewGuid().ToString("N"));
        cmd.ExecuteNonQuery();
        return GetSetting("companionInstance")!;
    }

    internal ApiConfiguration ApiConfiguration =>
        GetSetting("apiConfiguration") is { } value ? JsonSerializer.Deserialize<ApiConfiguration>(value, ApiCatalog.Json)! : new(false, 8766);
    internal ApiConfiguration ConfigureApi(bool enabled, int port)
    {
        if (port is < 1024 or > 65535) throw new ArgumentException("api.invalidPort");
        var settings = new ApiConfiguration(enabled, port);
        SetSetting("apiConfiguration", JsonSerializer.Serialize(settings, ApiCatalog.Json));
        return settings;
    }

    internal void InsertLink(CompanionLink link, byte[] encrypted)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "insert into CompanionLinks values($id,$name,$url,$mode,$groups,$token,$at)";
        cmd.Parameters.AddWithValue("$id",link.Id);
        cmd.Parameters.AddWithValue("$name",link.DisplayName);
        cmd.Parameters.AddWithValue("$url",link.Endpoint);
        cmd.Parameters.AddWithValue("$mode",link.Access);
        cmd.Parameters.AddWithValue("$groups",JsonSerializer.Serialize(link.Groups));
        cmd.Parameters.AddWithValue("$token",encrypted);
        cmd.Parameters.AddWithValue("$at",link.CreatedUtc.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }
    internal List<CompanionCredential> CompanionLinks(string? id = null)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "select Id,Label,Endpoint,Access,GroupsJson,CreatedUtc,ProtectedToken from CompanionLinks where $id is null or Id=$id order by Label,Id";
        cmd.Parameters.AddWithValue("$id",(object?)id ?? DBNull.Value);
        using var reader = cmd.ExecuteReader();
        var result = new List<CompanionCredential>();
        while (reader.Read()) result.Add(new(new(reader.GetString(0),reader.GetString(1),reader.GetString(2),
            reader.GetString(3),JsonSerializer.Deserialize<string[]>(reader.GetString(4))!,
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5))), (byte[])reader[6]));
        return result;
    }
    internal bool RemoveLink(string id)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "delete from CompanionLinks where Id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        return cmd.ExecuteNonQuery() > 0;
    }

    private static string ReceiptOwner(CompanionLink link) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(link.Endpoint + "\n" + link.Id)));

    internal string? ReadReceipt(CompanionLink link, string job)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "select Outcome from CompanionReceipts where LinkId=$owner and JobId=$job";
        cmd.Parameters.AddWithValue("$owner", ReceiptOwner(link));
        cmd.Parameters.AddWithValue("$job", job);
        return cmd.ExecuteScalar() as string;
    }

    // Reserve before a side effect. Following a crash, an uncertain outcome requires human reconciliation.
    internal string? ReserveJob(CompanionLink link, string job)
    {
        using var connection = OpenConnection();
        using var tx = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "insert or ignore into CompanionReceipts select $owner,$job,'uncertain' where exists(select 1 from CompanionLinks where Id=$link and Endpoint=$url and CreatedUtc=$at)";
        cmd.Parameters.AddWithValue("$owner", ReceiptOwner(link));
        cmd.Parameters.AddWithValue("$link", link.Id);
        cmd.Parameters.AddWithValue("$url", link.Endpoint);
        cmd.Parameters.AddWithValue("$at", link.CreatedUtc.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$job", job);
        var inserted = cmd.ExecuteNonQuery() > 0;
        cmd.CommandText = "select Outcome from CompanionReceipts where LinkId=$owner and JobId=$job";
        var outcome = inserted ? null : cmd.ExecuteScalar() as string ?? "revoked";
        tx.Commit();
        return outcome;
    }
    internal void FinishJob(CompanionLink link, string job, string outcome)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "update CompanionReceipts set Outcome=$result where LinkId=$owner and JobId=$job";
        cmd.Parameters.AddWithValue("$owner",ReceiptOwner(link));
        cmd.Parameters.AddWithValue("$job",job);
        cmd.Parameters.AddWithValue("$result",outcome);
        cmd.ExecuteNonQuery();
    }
}
