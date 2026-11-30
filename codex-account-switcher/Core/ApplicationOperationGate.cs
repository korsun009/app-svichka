namespace CodexAccountSwitcher.Core;

internal static class ApplicationOperationGate
{
    internal static async Task<FileStream> AcquireAsync(
        SqliteAppDatabase database, CancellationToken cancellationToken, string name = "account", Action? onContention = null)
    {
        var path = Path.Combine(database.DataDirectory, name + ".lock");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                onContention?.Invoke();
                await Task.Delay(125, cancellationToken);
            }
        }
    }
}
