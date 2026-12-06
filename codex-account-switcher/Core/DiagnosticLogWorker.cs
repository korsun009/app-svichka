using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

internal static class DiagnosticLogWorker
{
    public static async Task RunAsync(SqliteAppDatabase database, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        await RunAsync(database, cancellationToken, timer.WaitForNextTickAsync);
    }

    internal static async Task RunAsync(SqliteAppDatabase database, CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask<bool>> waitForNextTick)
    {
        do
        {
            try { database.PruneLogs(database.GetLogDays(), DateTimeOffset.UtcNow); }
            catch (SqliteException) { /* Retry at the next tick. */ }
        }
        while (await waitForNextTick(cancellationToken));
    }

    internal static void Record(SqliteAppDatabase database, OperationEvent kind, OperationResult result)
    {
        try { database.RecordOperation(kind, result); }
        catch (SqliteException) { /* Diagnostic writes cannot change an operation's result. */ }
    }
}
