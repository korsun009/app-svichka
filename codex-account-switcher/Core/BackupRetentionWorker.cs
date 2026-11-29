namespace CodexAccountSwitcher.Core;

public static class BackupRetentionWorker
{
    public static int Run(CodexHomeLayout layout, SqliteAppDatabase database, DateTimeOffset? utcNow = null)
    {
        var (enabled, days, manual) = database.ReadBackupRetention();
        if (!enabled) return 0;

        return AccountSwitcherService.CreateDefault(layout, database)
            .PruneAuthBackups((utcNow ?? DateTimeOffset.UtcNow).AddDays(-days), manual);
    }
}
