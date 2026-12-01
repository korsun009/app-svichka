using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;
using CodexAccountSwitcher.Remote;
using System.Text;
using System.Diagnostics;

namespace CodexAccountSwitcher;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--migrate-data"])
        {
            SqliteAppDatabase.MigrateDefaultData();
            return;
        }
        if (args is ["--worker", var worker])
        {
            RunManagedWorkerAsync(worker).GetAwaiter().GetResult();
            return;
        }
        if (args is ["--capture-chats", var captureHome, var databasePath, var operationId])
        {
            Environment.ExitCode = RunChatCaptureAsync(captureHome, databasePath, operationId).GetAwaiter().GetResult();
            return;
        }

        if (args is ["--cleanup-backups", var home])
        {
            CleanBackupsAsync(home).GetAwaiter().GetResult();
            return;
        }

        if (args.Any(arg => string.Equals(arg, "--desktop-bridge", StringComparison.OrdinalIgnoreCase)))
        {
            RunDesktopBridgeAsync().GetAwaiter().GetResult();
            return;
        }

        if (args.Any(arg => string.Equals(arg, "--remote-api", StringComparison.OrdinalIgnoreCase)))
        {
            RunRemoteApiAsync().GetAwaiter().GetResult();
            return;
        }

        ApplicationConfiguration.Initialize();
        var database = SqliteAppDatabase.CreateDefault();
        var language = Localizer.FromStorage(database.GetSetting("language"));
        var codexHome = ResolveCodexHome(database, language);
        if (codexHome is null)
        {
            return;
        }

        database.SetSelectedCodexHome(codexHome);
        var layout = CodexHomeLayout.FromHome(codexHome);
        var switcher = AccountSwitcherService.CreateDefault(layout, database);
        Application.Run(new MainForm(layout, switcher, database));
    }

    private static async Task RunDesktopBridgeAsync()
    {
        var database = SqliteAppDatabase.CreateDefault();
        var server = new DesktopBridgeServer(database, backupCreated: StartBackupCleanup);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        using var input = new StreamReader(
            Console.OpenStandardInput(), utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        using var output = new StreamWriter(
            Console.OpenStandardOutput(), utf8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };
        var logCleanup = Task.Run(() => DiagnosticLogWorker.RunAsync(database, shutdown.Token));
        try
        {
            await server.RunAsync(input, output, shutdown.Token);
        }
        finally
        {
            await shutdown.CancelAsync();
            try { await logCleanup; }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Unable to complete scheduled cleanup of {Localizer.AppName} logs.");
            }
        }
    }

    private static async Task RunRemoteApiAsync()
    {
        var database = SqliteAppDatabase.CreateDefault();
        var codexHome = ResolveRemoteCodexHome(database);
        var layout = CodexHomeLayout.FromHome(codexHome);
        database.SetSelectedCodexHome(codexHome);

        var processService = new WindowsCodexProcessService(database);
        var switcher = new AccountSwitcherService(layout, new RealFileSystem(), processService, database);
        var options = RemoteApiOptions.FromEnvironment();
        var server = new RemoteApiServer(options, layout, switcher, processService, v2RayTunService: new V2RayTunService(), database: database, backupCreated: StartBackupCleanup);

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };

        await server.RunAsync(shutdown.Token);
    }

    private static async Task RunManagedWorkerAsync(string worker)
    {
        using var lifetime = new CancellationTokenSource();
        var database = SqliteAppDatabase.CreateDefault();
        if (worker == "managed-api" && !database.HasApiKeys())
            return;
        _ = ObserveParentAsync(lifetime);
        try
        {
            var work = worker switch
            {
                "runtime" => CodexRuntimeWorker.RunAsync(database, lifetime.Token),
                "chat" => ChatMonitorWorker.RunAsync(database, lifetime.Token),
                "usage" => UsageRefreshWorker.RunAsync(database, lifetime.Token),
                "logs" => DiagnosticLogWorker.RunAsync(database, lifetime.Token),
                "managed-api" => new ManagedRemoteApi(database, new DesktopBridgeServer(database, backupCreated: StartBackupCleanup))
                    .RunAsync(lifetime.Token),
                _ => throw new ArgumentException("Unknown worker.")
            };
            await work;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            lifetime.Cancel();
            // A synchronous Windows pipe read can outlive the worker task on shutdown.
        }
    }

    private static async Task<int> RunChatCaptureAsync(string home, string databasePath, string operationId)
    {
        using var lifetime = new CancellationTokenSource();
        _ = ObserveParentAsync(lifetime);
        var database = new SqliteAppDatabase(databasePath);
        var result = await ChatMonitorWorker.RunOnceAsync(database, home, operationId, lifetime.Token);
        DiagnosticLogWorker.Record(database, OperationEvent.ChatCapture,
            result == 0 ? OperationResult.Success : OperationResult.Failed);
        return result;
    }

    private static async Task ObserveParentAsync(CancellationTokenSource lifetime)
    {
        using var stdin = Console.OpenStandardInput();
        try
        {
            // The desktop process owns the pipe. EOF also arrives if Electron crashes.
            while (await stdin.ReadAsync(new byte[1], lifetime.Token) != 0) { }
            lifetime.Cancel();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (IOException) { lifetime.Cancel(); }
    }

    private static void StartBackupCleanup(string home)
    {
        try
        {
            var executable = Environment.ProcessPath;
            if (executable is null)
                return;
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--cleanup-backups");
            start.ArgumentList.Add(home);
            using var worker = Process.Start(start);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static async Task CleanBackupsAsync(string home)
    {
        var database = SqliteAppDatabase.CreateDefault();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            await using var gate = await ApplicationOperationGate.AcquireAsync(database, timeout.Token);
            var removed = BackupRetentionWorker.Run(CodexHomeLayout.FromHome(home), database);
            if (removed > 0)
                DiagnosticLogWorker.Record(database, OperationEvent.CleanupBackups, OperationResult.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            DiagnosticLogWorker.Record(database, OperationEvent.CleanupBackups, OperationResult.Failed);
        }
    }

    private static string ResolveRemoteCodexHome(SqliteAppDatabase database)
    {
        var configuredHome = Environment.GetEnvironmentVariable("CODEX_REMOTE_CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(configuredHome) && CodexHomeLocator.LooksLikeCodexHome(configuredHome))
        {
            return configuredHome;
        }

        var storedHome = database.GetSelectedCodexHome();
        if (!string.IsNullOrWhiteSpace(storedHome) && CodexHomeLocator.LooksLikeCodexHome(storedHome))
        {
            return storedHome;
        }

        var foundHome = CodexHomeLocator.FindCodexHome();
        if (foundHome is not null)
        {
            return foundHome;
        }

        var defaultHome = CodexHomeLayout.ForCurrentUser().CodexHome;
        if (CodexHomeLocator.LooksLikeCodexHome(defaultHome))
        {
            return defaultHome;
        }

        throw new InvalidOperationException("Codex Home was not found. Set CODEX_REMOTE_CODEX_HOME for remote API mode.");
    }

    private static string? ResolveCodexHome(SqliteAppDatabase database, AppLanguage language)
    {
        var storedHome = database.GetSelectedCodexHome();
        if (!string.IsNullOrWhiteSpace(storedHome) && CodexHomeLocator.LooksLikeCodexHome(storedHome))
        {
            return storedHome;
        }

        var foundHome = CodexHomeLocator.FindCodexHome();
        if (foundHome is not null)
        {
            return foundHome;
        }

        MessageBox.Show(
            Localizer.Get(language, "firstRun.notFound"),
            Localizer.Get(language, "firstRun.title"),
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);

        while (true)
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = Localizer.Get(language, "firstRun.folderDescription"),
                ShowNewFolderButton = false,
                UseDescriptionForTitle = true
            };

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile) && Directory.Exists(userProfile))
            {
                dialog.InitialDirectory = userProfile;
            }

            if (dialog.ShowDialog() != DialogResult.OK)
            {
                return null;
            }

            var selectedHome = CodexHomeLocator.NormalizeSelectedPath(dialog.SelectedPath);
            if (selectedHome is not null && CodexHomeLocator.LooksLikeCodexHome(selectedHome))
            {
                return selectedHome;
            }

            MessageBox.Show(
                Localizer.Get(language, "firstRun.invalidFolder"),
                Localizer.Get(language, "firstRun.invalidTitle"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }
}
