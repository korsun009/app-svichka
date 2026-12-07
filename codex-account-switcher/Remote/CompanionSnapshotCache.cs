using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;

namespace CodexAccountSwitcher.Remote;

// Cache the public projections once per desktop, shared by every authorized connection.
internal sealed class CompanionSnapshotCache(Func<ApiAction, CancellationToken, Task<JsonElement>> read,
    Func<string, string?> revision, TimeProvider? clock = null)
{
    private sealed record Entry(DateTimeOffset Started, string? Revision, Task<JsonElement?> Value);
    private readonly Dictionary<string, Entry> _values = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    internal static CompanionSnapshotCache For(SqliteAppDatabase db, DesktopBridgeServer bridge) =>
        new((action, token) => ApiCatalog.ExecuteAsync(bridge, action, null, () => true, token),
            group => db.GetSetting("apiStateRevision." + group));

    internal Task<JsonElement?> Read(ApiAction action, DateTimeOffset freshSince, CancellationToken token)
    {
        if (action.Write) throw new ArgumentException("Expected a read action.");
        var stamp = revision(action.Group);
        var now = _clock.GetUtcNow();
        var ttl = action.Group == "backups" ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(15);
        lock (_values)
        {
            if (_values.TryGetValue(action.Id,out var prior) && prior.Revision == stamp &&
                !prior.Value.IsCanceled && !prior.Value.IsFaulted &&
                (!prior.Value.IsCompleted || prior.Started >= freshSince && now - prior.Started < ttl))
                return prior.Value.WaitAsync(token);
            var result = Task.Run(async () =>
            {
                try { return (JsonElement?)await read(action, token); }
                catch (InvalidOperationException) { return null; }
            },token);
            _values[action.Id] = new(now,stamp,result);
            return result;
        }
    }
}
