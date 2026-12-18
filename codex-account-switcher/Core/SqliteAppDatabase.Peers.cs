using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexAccountSwitcher.Core;

internal sealed record Peer(string Id, string Label, string Mode, string Endpoint, string DeviceId, string Fingerprint);

public sealed partial class SqliteAppDatabase
{
    private sealed record PeerCredential(Peer Peer, string Key);

    private static bool HasPeers(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "select count(*) from sqlite_master where type='table' and name='SwitchPeers'";
        return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
    }

    private static void InitializePeers(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            create table if not exists SwitchPeers(
                Id text primary key, Label text not null unique collate nocase, Mode text not null,
                Endpoint text not null, DeviceId text not null, Fingerprint text not null,
                ProtectedCredential blob not null, unique(Mode,Endpoint,DeviceId)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    internal Peer CreatePeer(string label, string mode, string endpoint, string key, string? deviceId = null, string? fingerprint = null)
    {
        label = label.Trim();
        if (label.Length is < 1 or > 80 || label.Any(char.IsControl) || mode is not ("direct" or "companion"))
            throw new ArgumentException("peers.invalid");
        if (endpoint.Length > 1024 || !Uri.TryCreate(endpoint,UriKind.Absolute,out var uri) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0 || uri.Port == 0 ||
            !(uri.Scheme == "https" || mode == "direct" && uri.Scheme == "http" && uri.Host is "127.0.0.1" or "[::1]"))
            throw new ArgumentException("peers.invalidAddress");
        endpoint = uri.AbsoluteUri.TrimEnd('/');
        if (!endpoint.EndsWith("/v1", StringComparison.Ordinal)) endpoint += "/v1";
        fingerprint = fingerprint?.Replace(":","").Replace(" ","").ToUpperInvariant() ?? "";
        deviceId = deviceId?.Trim() ?? "";
        if (mode == "direct")
        {
            if (deviceId.Length > 0 || !Regex.IsMatch(key, @"\Acas_[a-f0-9]{16}_[a-f0-9]{64}\z"))
                throw new ArgumentException("peers.invalidKey");
            if (fingerprint.Length > 0 && (uri.Scheme != "https" || !Regex.IsMatch(fingerprint,@"\A[0-9A-F]{64}\z")))
                throw new ArgumentException("peers.invalidPin");
            if (ApiGrant(key) != null) throw new ArgumentException("peers.self");
        }
        else
        {
            if (fingerprint.Length > 0 || !Regex.IsMatch(key,@"\Asvc_[a-f0-9]{32}_[A-Za-z0-9_-]{43}\z") ||
                !Regex.IsMatch(deviceId,@"\A[a-f0-9]{32}\z")) throw new ArgumentException("peers.invalidKey");
            if (CompanionLinks(deviceId).Count > 0) throw new ArgumentException("peers.self");
        }
        var peer = new Peer(Guid.NewGuid().ToString("N"), label, mode, endpoint + "/", deviceId, fingerprint);
        // Bind the destination and pin inside DPAPI too. Editing a plaintext address must not redirect a saved key.
        var plain = JsonSerializer.SerializeToUtf8Bytes(new PeerCredential(peer,key));
        try
        {
            using var connection = OpenConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "insert or ignore into SwitchPeers values($id,$label,$mode,$endpoint,$device,$pin,$credential)";
            cmd.Parameters.AddWithValue("$id",peer.Id);
            cmd.Parameters.AddWithValue("$label",peer.Label);
            cmd.Parameters.AddWithValue("$mode",peer.Mode);
            cmd.Parameters.AddWithValue("$endpoint",peer.Endpoint);
            cmd.Parameters.AddWithValue("$device",peer.DeviceId);
            cmd.Parameters.AddWithValue("$pin",peer.Fingerprint);
            cmd.Parameters.AddWithValue("$credential",new WindowsDpapiSecretProtector().Protect(plain));
            if (cmd.ExecuteNonQuery() != 1) throw new ArgumentException("peers.duplicate");
            return peer;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal Peer[] ListPeers()
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "select Id,Label,Mode,Endpoint,DeviceId,Fingerprint from SwitchPeers order by Label";
        using var rows = cmd.ExecuteReader();
        var result = new List<Peer>();
        while (rows.Read())
            result.Add(new Peer(rows.GetString(0),rows.GetString(1),rows.GetString(2),rows.GetString(3),rows.GetString(4),rows.GetString(5)));
        return result.ToArray();
    }

    internal bool DeletePeer(string id)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "delete from SwitchPeers where Id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        return cmd.ExecuteNonQuery() == 1;
    }

    internal string PeerKey(Peer peer)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "select ProtectedCredential from SwitchPeers where Id=$id";
        cmd.Parameters.AddWithValue("$id",peer.Id);
        if (cmd.ExecuteScalar() is not byte[] encrypted) throw new InvalidOperationException("peers.invalid");
        var plain = new WindowsDpapiSecretProtector().Unprotect(encrypted);
        try
        {
            var credential = JsonSerializer.Deserialize<PeerCredential>(plain);
            if (credential?.Peer != peer) throw new InvalidOperationException("peers.invalid");
            return credential.Key;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
