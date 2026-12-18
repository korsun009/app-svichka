using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;

namespace CodexAccountSwitcher.Remote;

internal sealed class ConnectionWorker(SqliteAppDatabase database, DesktopBridgeServer bridge, Func<HttpClient>? clientFactory = null)
{
    // One worker owns the loopback listener and each independent outbound HTTPS session.
    public async Task RunAsync(CancellationToken token)
    {
        using var client = clientFactory?.Invoke() ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 64 * 1024 };
        var snapshotCache = CompanionSnapshotCache.For(database,bridge);
        var connections = new Dictionary<string, (CancellationTokenSource Stop, Task Task)>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var config = database.ApiConfiguration;
                var links = database.CompanionLinks();
                var desired = links.Select(SessionKey).ToHashSet();
                var listener = $"listener:{config.Port}";
                if (config.Enabled) desired.Add(listener);
                var bind = PeerListener.Read(database);
                var peerId = $"peer:{bind.Address}:{bind.Port}:{bind.Fingerprint}";
                if (config.Enabled && bind.Enabled) desired.Add(peerId);
                foreach (var key in connections.Keys.Except(desired).ToArray())
                {
                    var child = connections[key];
                    child.Stop.Cancel();
                    await child.Task;
                    child.Stop.Dispose();
                    connections.Remove(key);
                }
                if (desired.Count == 0) break;
                if (config.Enabled && !connections.ContainsKey(listener))
                    Start(listener, ct => new ManagedRemoteApi(database, bridge).RunAsync(ct));
                if (desired.Contains(peerId) && !connections.ContainsKey(peerId))
                    Start(peerId, ct => new PeerListener(database,bridge,bind).RunAsync(ct));
                foreach (var link in links.Where(c => !connections.ContainsKey(SessionKey(c))))
                {
                    var session = new CompanionSession(database, bridge, link, client, cache: snapshotCache);
                    Start(SessionKey(link), session.RunAsync);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            foreach (var entry in connections.Values) entry.Stop.Cancel();
            await Task.WhenAll(connections.Values.Select(entry => entry.Task));
            foreach (var entry in connections.Values) entry.Stop.Dispose();
        }
        void Start(string id, Func<CancellationToken,Task> run)
        {
            var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            connections.Add(id, (stop, RetryAsync(run, stop.Token)));
        }
    }

    private static string SessionKey(CompanionCredential link) => link.Link.Id + ":" + Convert.ToHexString(SHA256.HashData(link.ProtectedToken));

    private static async Task RetryAsync(Func<CancellationToken,Task> run, CancellationToken token)
    {
        var seconds = 1;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try { await run(token); }
                catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested) { }
                await Task.Delay(TimeSpan.FromSeconds(seconds),token);
                seconds = Math.Min(30, seconds * 2);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}

internal sealed class CompanionSession(SqliteAppDatabase database, DesktopBridgeServer bridge, CompanionCredential credential,
    HttpClient client, ISecretProtector? protector = null, CompanionSnapshotCache? cache = null)
{
    private readonly RemoteConnectionService _service = new(database, protector);
    private readonly ApiGrant _grant = new(credential.Link.Access,
        credential.Link.Groups.Where(RemoteConnectionService.CompanionGroup).ToArray());
    private readonly string _instance = database.GetInstallationId();
    private string? _acceptedDigest;
    private object? _ack;
    private readonly CompanionSnapshotCache _cache = cache ?? CompanionSnapshotCache.For(database,bridge);
    private sealed record Snapshot(string Digest, SortedDictionary<string, JsonElement?> State);
    private Snapshot? _snapshot;
    private Task<Snapshot>? _refresh;
    private DateTimeOffset _nextRefresh;
    private DateTimeOffset _freshSince = DateTimeOffset.UtcNow;
    private bool Authorized() => database.CompanionLinks(credential.Link.Id).SingleOrDefault() is {} current &&
        current.Link.Endpoint == credential.Link.Endpoint && current.Link.Access == credential.Link.Access &&
        current.Link.Groups.SequenceEqual(credential.Link.Groups) && _grant.Groups.Length > 0 &&
        CryptographicOperations.FixedTimeEquals(current.ProtectedToken, credential.ProtectedToken);

    internal async Task RunAsync(CancellationToken token)
    {
        _acceptedDigest = null;
        _freshSince = DateTimeOffset.UtcNow;
        _refresh = null;
        _snapshot = null; // Reconcile after process or network restarts.
        while (!token.IsCancellationRequested && Authorized())
        {
            var busy = await ExchangeAsync(token);
            if (!busy) await Task.Delay(TimeSpan.FromSeconds(5), token);
        }
    }
    internal async Task<bool> ExchangeAsync(CancellationToken token)
    {
        if (!Authorized()) return false;
        if (_refresh == null && (_snapshot == null || DateTimeOffset.UtcNow >= _nextRefresh))
        {
            _refresh = CaptureAsync(_freshSince,token);
            _nextRefresh = DateTimeOffset.UtcNow.AddSeconds(5);
        }
        // While a background refresh is busy, poll and acknowledge using the last complete snapshot.
        if (_refresh != null && (_snapshot == null || _refresh.IsCompleted))
        {
            _snapshot = await _refresh;
            _refresh = null;
        }
        if (!Authorized()) return false;
        var digest = _snapshot!.Digest;
        using var request = _service.Request(credential,HttpMethod.Post,"v1/device/sync");
        request.Content = JsonContent.Create(new { protocol = 1, instance = _instance, groups = _grant.Groups, access = _grant.Access, digest,
            state = _acceptedDigest == digest ? null : _snapshot.State, ack = _ack });
        // The companion accepts a fixed Content-Length only, not chunked transfer encoding.
        await request.Content.LoadIntoBufferAsync(2 * 1024 * 1024);
        using var response = await client.SendAsync(request,token);
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<JsonElement>(ApiCatalog.Json,token);
        if (!reply.TryGetProperty("protocol",out var version) || version.GetInt32() != 1)
            throw new InvalidDataException("companion_protocol");
        if (reply.GetProperty("needState").GetBoolean()) { _acceptedDigest = null; return true; }
        _acceptedDigest = digest;
        _ack = null;
        if (!reply.TryGetProperty("job",out var job) || job.ValueKind == JsonValueKind.Null) return false;
        var id = job.GetProperty("id").GetString();
        if (!Guid.TryParseExact(id,"N", out _)) throw new InvalidDataException("invalid_job");
        var actionId = job.GetProperty("action").GetString();
        var actionToRun = ApiCatalog.Actions.FirstOrDefault(a => a.Write && a.Id == actionId && _grant.Allows(a));
        var previous = database.ReadReceipt(credential.Link, id!);
        var outcome = previous ?? "forbidden";
        if (previous is null && actionToRun != null && Authorized())
        {
            outcome = database.ReserveJob(credential.Link, id!) ?? "";
            if (outcome.Length == 0)
            {
                try
                {
                    await ApiCatalog.ExecuteAsync(bridge,actionToRun, job.GetProperty("args"),Authorized,token);
                    _nextRefresh = DateTimeOffset.MinValue;
                    outcome = "done";
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or KeyNotFoundException)
                { outcome = "failed"; }
                database.FinishJob(credential.Link, id!, outcome);
            }
        }
        _ack = new { id, outcome };
        return true;
    }

    private async Task<Snapshot> CaptureAsync(DateTimeOffset freshSince,CancellationToken token)
    {
        var state = new SortedDictionary<string,JsonElement?>(StringComparer.Ordinal);
        foreach (var action in ApiCatalog.Actions.Where(a => !a.Write && _grant.Allows(a)))
            state[action.Id] = await _cache.Read(action,freshSince,token);
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(state))).ToLowerInvariant();
        return new(digest,state);
    }

}
