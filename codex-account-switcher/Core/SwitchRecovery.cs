using System.Security.Cryptography;
using System.Text;

namespace CodexAccountSwitcher.Core;

internal sealed record SwitchStatus(string Phase, long? Deadline = null, int DurationMs = 0,
    string? Message = null, string? Warning = null, int? Sent = null, int? Resumed = null, int? Unconfirmed = null,
    int RestoredDrafts = 0, int AvailableDrafts = 0, bool DraftsUnverified = false, ChatContinuationDetail[]? Chats = null);

// Only the recovery phase can be superseded. The account lock stays held until
// any outstanding App Tools calls have unwound, before the next account can open.
internal sealed class SwitchRecovery : IAsyncDisposable
{
    private readonly EventWaitHandle? _superseded;
    private readonly RegisteredWaitHandle? _registered;
    private readonly CancellationTokenSource _cancel;
    private readonly object _lifetime = new();
    private bool _disposing;
    private Task _cancellation = Task.CompletedTask;
    internal CancellationToken Token => _cancel.Token;
    internal bool IsSuperseded => _superseded?.WaitOne(0) == true;

    internal SwitchRecovery(SqliteAppDatabase? database, CancellationToken token)
    {
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (database is null) return;
        _superseded = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(database));
        _registered = ThreadPool.RegisterWaitForSingleObject(_superseded, (_, _) =>
        {
            lock (_lifetime)
                if (!_disposing) _cancellation = _cancel.CancelAsync();
        }, null, Timeout.Infinite, executeOnlyOnce: true);
    }

    internal void CheckBeforeDispatch()
    {
        if (IsSuperseded) throw new OperationCanceledException(Token);
        Token.ThrowIfCancellationRequested();
    }

    internal static void Supersede(SqliteAppDatabase database, Func<bool> mayReplace)
    {
        if (!EventWaitHandle.TryOpenExisting(EventName(database), out var active)) return;
        using (active)
        {
            if (!active.WaitOne(0) && mayReplace()) active.Set();
        }
    }

    // Keep recovery signaling compatible with workers from earlier releases.
    private static string EventName(SqliteAppDatabase database) => @"Local\CodexAccountSwitcher.Recovery."
        + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(database.DatabasePath.ToUpperInvariant())));

    public async ValueTask DisposeAsync()
    {
        _registered?.Unregister(null);
        lock (_lifetime) _disposing = true;
        await _cancellation.ConfigureAwait(false);
        _superseded?.Dispose();
        _cancel.Dispose();
    }
}
