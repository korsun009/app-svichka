using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

internal static class DiagnosticLogWorker
{
    public static async Task RunAsync(SqliteAppDatabase database, CancellationToken cancellationToken, TimeSpan? interval = null)
    {
        using var timer = new PeriodicTimer(interval ?? TimeSpan.FromMinutes(30));
        do
        {
            try { database.PruneLogs(database.GetLogDays(), DateTimeOffset.UtcNow); }
            catch (SqliteException) { /* Retry at the next tick. */ }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    internal static void Record(SqliteAppDatabase database, OperationEvent kind, OperationResult result)
    {
        try { database.RecordOperation(kind, result); }
        catch (SqliteException) { /* Diagnostic writes cannot change an operation's result. */ }
    }
}
