using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

public static class ChatMonitorWorker
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ChangedHistoryInterval = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan QuietHistoryInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ContinuouslyFailingInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MaximumTransitionSnapshotAge = TimeSpan.FromSeconds(5);
    private static readonly string[] ObservedFiles =
    [
        "state_5.sqlite", "state_5.sqlite-wal", "thread_history_1.sqlite", "thread_history_1.sqlite-wal",
        ".codex-global-state.sqlite", ".codex-global-state.sqlite-wal", ".codex-global-state.json"
    ];

    internal static ComposerDrafts CaptureDraftsForTransition(string home) => ComposerDrafts.Capture(home);

    internal static bool IsEnabled(SqliteAppDatabase database) => database.GetSetting("realtimeChats") != "false";

    internal static async Task<ChatSessionSnapshot> CaptureForTransitionAsync(IChatSessionService sessions, CodexHomeLayout layout,
        SqliteAppDatabase? workerDatabase, CodexDesktopInstance? monitoredProcess, bool continueChats, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        if (workerDatabase is null || sessions is not ChatSessionService storedSessions)
            return await sessions.CaptureAsync(timeout.Token);

        if (monitoredProcess is not null && storedSessions.ReadLatestForColdStart() is { } monitored &&
            CanReuseForTransition(monitored, ReadCaptureStamp(layout.CodexHome, monitoredProcess), DateTimeOffset.UtcNow))
        {
            // Disk fingerprints cannot prove live activity or pending approvals.
            // Capture uses the monitor's previous snapshot for waiting markers
            // and asks the current desktop for authoritative eligibility.
            if (continueChats)
            {
                var refreshed = await storedSessions.CollectAsync(timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                if (WindowsCodexDesktopProbe.FindOpenProcess(requireResponsive: false) != monitoredProcess)
                    throw new IOException("Codex перезапустился во время проверки активных чатов.");
                storedSessions.SaveTransitionSnapshot(refreshed);
                return refreshed;
            }
            timeout.Token.ThrowIfCancellationRequested();
            var transition = monitored with { OperationId = Guid.NewGuid().ToString("N"), MonitorStamp = null };
            storedSessions.SaveTransitionSnapshot(transition);
            return transition;
        }

        var operationId = Guid.NewGuid().ToString("N");
        var executable = Environment.ProcessPath ?? throw new IOException("Не найден исполняемый файл свитчера.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly()?.Location ??
                throw new IOException("Не найден исполняемый файл свитчера."));
        start.ArgumentList.Add("--capture-chats");
        start.ArgumentList.Add(layout.CodexHome);
        start.ArgumentList.Add(workerDatabase.DatabasePath);
        start.ArgumentList.Add(operationId);
        using var child = Process.Start(start) ?? throw new IOException("Не удалось запустить наблюдение за чатами.");
        try
        {
            await child.WaitForExitAsync(timeout.Token);
            if (child.ExitCode == 0 && storedSessions.ReadSnapshot() is { } snapshot && snapshot.OperationId == operationId)
                return snapshot;
            throw new IOException("Рабочий процесс не сохранил состояния чатов.");
        }
        finally
        {
            child.StandardInput.Close();
            try { if (!child.HasExited) child.Kill(); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
        }
    }

    public static async Task<int> RunOnceAsync(SqliteAppDatabase database, string home, string operationId,
        CancellationToken token)
    {
        if (!Guid.TryParseExact(operationId, "N", out _) || !CodexHomeLocator.LooksLikeCodexHome(home)) return 1;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(85));
        try
        {
            var process = WindowsCodexDesktopProbe.FindOpenProcess(requireResponsive: false);
            if (process is null) return 1;
            var sessions = new ChatSessionService(CodexHomeLayout.FromHome(home), database: database);
            var snapshot = await sessions.CollectAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (WindowsCodexDesktopProbe.FindOpenProcess(requireResponsive: false) != process) return 1;
            // The calling switch already holds switch.lock. The nonce links its
            // result to this invocation; chat metadata never travels through stdout.
            sessions.SaveTransitionSnapshot(snapshot with { OperationId = operationId });
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return 1;
        }
    }

    public static async Task RunAsync(SqliteAppDatabase database, CancellationToken token)
    {
        CodexHomeLayout? layout = null;
        ChatSessionService? sessions = null;
        CodexDesktopInstance? observedProcess = null;
        FileStamp[]? previousFiles = null;
        var lastCapture = DateTimeOffset.MinValue;
        var retryAfter = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            try
            {
                if (!IsEnabled(database))
                {
                    if (sessions is not null) database.InvalidateColdStartChatSnapshot();
                    sessions = null;
                    observedProcess = null;
                    continue;
                }

                var process = WindowsCodexDesktopProbe.FindOpenProcess();
                var home = database.GetSelectedCodexHome() ?? CodexHomeLocator.FindCodexHome();
                if (process is null || home is null || !CodexHomeLocator.LooksLikeCodexHome(home))
                    continue;
                home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
                if (process != observedProcess || !home.Equals(layout?.CodexHome, StringComparison.OrdinalIgnoreCase) || sessions is null)
                {
                    layout = CodexHomeLayout.FromHome(home);
                    using var initialPublication = TryLockCapturePublication(layout);
                    if (initialPublication is null || !IsEnabled(database) || LoginPending(layout)) continue;
                    // A new process may open and close before its first scan.
                    // Never let it reuse a snapshot from an earlier process.
                    database.InvalidateColdStartChatSnapshot(home);
                    sessions = new ChatSessionService(layout, database: database);
                    observedProcess = process;
                    lastCapture = DateTimeOffset.MinValue;
                    retryAfter = DateTimeOffset.MinValue;
                    previousFiles = null;
                }

                if (layout is null || LoginPending(layout)) continue;
                var now = DateTimeOffset.UtcNow;
                if (now < retryAfter || now - lastCapture < ChangedHistoryInterval) continue;
                var files = ReadFileStamps(layout.CodexHome);
                if (previousFiles is not null && files.SequenceEqual(previousFiles) && now - lastCapture < QuietHistoryInterval)
                    continue;

                // This read can take time on a large history. Never hold the
                // account transition lock during App Tools calls.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(35));
                var stamp = Stamp(process, files);
                var snapshot = await sessions.CollectAsync(timeout.Token);
                token.ThrowIfCancellationRequested();
                using var transition = TryLockCapturePublication(layout);
                if (transition is null || WindowsCodexDesktopProbe.FindOpenProcess() != process ||
                    !IsEnabled(database) || LoginPending(layout) ||
                    !Path.TrimEndingDirectorySeparator(Path.GetFullPath(database.GetSelectedCodexHome() ?? layout.CodexHome))
                        .Equals(layout.CodexHome, StringComparison.OrdinalIgnoreCase))
                    continue;

                // A chat may have changed during the scan. Keep the cold-start
                // snapshot, but only reuse it for a live transition when the
                // desktop and observed files still match the scan's inputs.
                sessions.SaveMonitoredSnapshot(snapshot with { MonitorStamp = stamp });
                lastCapture = snapshot.CapturedAt;
                previousFiles = files;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is (IOException or SqliteException or UnauthorizedAccessException or JsonException or
                    InvalidOperationException or CryptographicException or OperationCanceledException))
            {
                retryAfter = DateTimeOffset.UtcNow + ContinuouslyFailingInterval;
            }
        } while (await timer.WaitForNextTickAsync(token));
    }

    private static FileStream? TryLockCapturePublication(CodexHomeLayout layout)
    {
        Directory.CreateDirectory(layout.ProfilesDirectory);
        try
        {
            return new FileStream(Path.Combine(layout.ProfilesDirectory, "switch.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private static bool LoginPending(CodexHomeLayout layout) =>
        File.Exists(Path.Combine(layout.ProfilesDirectory, "login.pending.dpapi"));

    private static FileStamp[] ReadFileStamps(string home) => ObservedFiles.Select(name =>
    {
        var file = new FileInfo(Path.Combine(home, name));
        return file.Exists ? new FileStamp(file.LastWriteTimeUtc, file.Length) : default;
    }).ToArray();

    internal static bool CanReuseForTransition(ChatSessionSnapshot snapshot, ChatMonitorStamp stamp, DateTimeOffset now) =>
        snapshot.MonitorStamp == stamp && now - snapshot.CapturedAt is { Ticks: >= 0 } age &&
        age <= MaximumTransitionSnapshotAge;

    private static ChatMonitorStamp ReadCaptureStamp(string home, CodexDesktopInstance process) =>
        Stamp(process, ReadFileStamps(home));

    private static ChatMonitorStamp Stamp(CodexDesktopInstance process, FileStamp[] files) =>
        new(process.ProcessId, process.StartedUtc.Ticks,
            string.Join(";", files.Select(file => FormattableString.Invariant($"{file.LastWriteTime.Ticks}:{file.Length}"))));

    private readonly record struct FileStamp(DateTime LastWriteTime, long Length);
}
