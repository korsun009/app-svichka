using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodexAccountSwitcher.Core;

public interface ICodexProcessService
{
    IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses();
    Task StopCodexAsync(TimeSpan timeout, CancellationToken cancellationToken);
    Task LaunchCodexAsync(CancellationToken cancellationToken);
    Task LaunchFreshCodexAsync(CancellationToken cancellationToken) => LaunchCodexAsync(cancellationToken);
    Task ConfirmFailedLaunchStoppedAsync(TimeSpan timeout, CancellationToken token) => StopCodexAsync(timeout, token);
}

internal sealed class CodexUnverifiedWindowException() : InvalidOperationException(
    "Обнаружен другой экземпляр Codex. Его окно сохранено. Автоматический запуск подтвердить не удалось.");

internal enum CodexLaunchRoute { Alias, Activation, Retry }
internal enum CodexLaunchStatus { Ready, Unavailable, Rejected, Suspended, Pending, Missing, SeparateWindow }

public sealed class WindowsCodexProcessService : ICodexProcessService
{
    private static readonly TimeSpan StartupRecoveryTimeout = TimeSpan.FromSeconds(6);
    private readonly IProcessInventory _inventory;
    private readonly IProcessController _controller;
    private readonly (CodexLaunchRoute Route, ICodexAppLauncher Launcher)[] _launchers;
    private readonly SqliteAppDatabase? _logDatabase;
    private readonly TimeSpan _gracefulCloseDelay;
    private readonly TimeSpan _pollDelay;
    private readonly TimeSpan _attemptTimeout;
    private readonly TimeSpan _windowStableFor;
    private readonly TimeSpan _suspendedFor;
    private readonly TimeSpan _exitQuietPeriod;

    public WindowsCodexProcessService(SqliteAppDatabase? logDatabase = null)
        : this(
            new WindowsProcessInventory(),
            new WindowsProcessController(),
            new WindowsCodexAppLauncher(),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromMilliseconds(250),
            directLauncher: new RegisteredCodexAliasLauncher())
    {
        _logDatabase = logDatabase;
    }

    public WindowsCodexProcessService(
        IProcessInventory inventory,
        IProcessController controller,
        ICodexAppLauncher launcher,
        TimeSpan gracefulCloseDelay,
        TimeSpan pollDelay,
        ICodexAppLauncher? shellLauncher = null,
        TimeSpan? attemptTimeout = null,
        TimeSpan? windowStableFor = null,
        TimeSpan? suspendedFor = null,
        TimeSpan? exitQuietPeriod = null,
        ICodexAppLauncher? directLauncher = null)
    {
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        ArgumentNullException.ThrowIfNull(launcher);
        shellLauncher ??= launcher;
        _launchers = directLauncher is null
            ? [(CodexLaunchRoute.Activation, launcher), (CodexLaunchRoute.Retry, shellLauncher)]
            : [(CodexLaunchRoute.Alias, directLauncher), (CodexLaunchRoute.Activation, launcher), (CodexLaunchRoute.Retry, shellLauncher)];
        _gracefulCloseDelay = gracefulCloseDelay;
        _pollDelay = pollDelay;
        _attemptTimeout = attemptTimeout ?? TimeSpan.FromSeconds(25);
        _windowStableFor = windowStableFor ?? TimeSpan.FromMilliseconds(750);
        _suspendedFor = suspendedFor ?? TimeSpan.FromSeconds(3);
        _exitQuietPeriod = exitQuietPeriod ?? TimeSpan.FromMilliseconds(750);
    }

    public IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses()
    {
        var snapshot = _inventory.Capture();
        return CodexProcessLocator.FindStoreCodexProcesses(snapshot)
            .Select(process => new CodexProcessInfo(process.ProcessName, process.ProcessId, process.ExecutablePath)
            {
                HasOpenWindow = _controller.FindDesktopWindow(process, requireResponsive: true, restoreMinimized: false) != 0
            })
            .ToArray();
    }

    public async Task StopCodexAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var timer = Stopwatch.StartNew();
        var initial = _inventory.Capture();
        var requestedClose = false;
        foreach (var root in CodexProcessLocator.FindStoreCodexRoots(initial))
            requestedClose |= _controller.TryCloseMainWindow(root);

        if (requestedClose && _gracefulCloseDelay > TimeSpan.Zero)
            await Task.Delay(_gracefulCloseDelay < timeout ? _gracefulCloseDelay : timeout, cancellationToken);

        var attempted = new HashSet<ProcessInventoryEntry>();
        TimeSpan? emptySince = null;
        while (timer.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var roots = CodexProcessLocator.FindTopLevelStoreCodexProcesses(_inventory.Capture());
            if (roots.Count == 0)
            {
                emptySince ??= timer.Elapsed;
                // Parent/child exits are separate. Wait for the whole package to
                // stay gone before editing the shared files or asking Windows to launch it.
                if (timer.Elapsed - emptySince.Value >= _exitQuietPeriod) return;
            }
            else
            {
                emptySince = null;
                foreach (var root in roots)
                {
                    if (!attempted.Add(root)) continue;
                    try { _controller.KillProcessTree(root); }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    {
                        attempted.Remove(root);
                    }
                }
            }
            await DelayPollAsync(cancellationToken);
        }

        throw new TimeoutException("Codex package did not exit before the switch timeout.");
    }

    public async Task ConfirmFailedLaunchStoppedAsync(TimeSpan timeout, CancellationToken token)
    {
        // The switch transaction may roll back only after the package has stayed gone.
        // A manual launch or an active headless chat can race the final observation.
        var watch = Stopwatch.StartNew();
        TimeSpan? emptySince = null;
        do
        {
            token.ThrowIfCancellationRequested();
            if (CodexProcessLocator.FindStoreCodexProcesses(_inventory.Capture()).Count == 0)
            {
                emptySince ??= watch.Elapsed;
                if (watch.Elapsed - emptySince >= _exitQuietPeriod) return;
            }
            else emptySince = null;
            await DelayPollAsync(token);
        } while (watch.Elapsed < timeout);
        throw new InvalidOperationException("Экземпляр Codex всё ещё работает.");
    }

    public Task LaunchCodexAsync(CancellationToken cancellationToken) => LaunchAsync(false, cancellationToken);

    public Task LaunchFreshCodexAsync(CancellationToken cancellationToken) => LaunchAsync(true, cancellationToken);

    private async Task LaunchAsync(bool requireFresh, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var initial = _inventory.Capture();
        var priorWindows = initial.Where(HasWindow).ToArray();
        if (requireFresh && priorWindows.Length > 0) throw new CodexUnverifiedWindowException();
        var known = new HashSet<ProcessInventoryEntry>();
        if (!requireFresh) known.UnionWith(priorWindows);

        foreach (var (route, launcher) in _launchers)
        {
            token.ThrowIfCancellationRequested();
            var before = _inventory.Capture();
            AssertNoSeparateWindow(before, known);
            var suspendedBefore = CodexProcessLocator.FindTopLevelStoreCodexProcesses(before)
                .Where(p => (CodexProcessLocator.IsDesktopProcess(p) || IsAppServer(p)) &&
                    !HasWindow(p) && _controller.IsSuspended(p)).ToHashSet();
            // PIDs from previous attempts are retained with their creation time.
            // An unrelated window that appears during a retry cannot confirm a launch.
            var watch = Stopwatch.StartNew();
            int startedPid;
            try { startedPid = await launcher.LaunchAsync(token); }
            catch (FileNotFoundException)
            {
                Log(route, CodexLaunchStatus.Unavailable, watch);
                continue;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or COMException)
            {
                Log(route, CodexLaunchStatus.Rejected, watch);
                if (suspendedBefore.Count > 0)
                {
                    await Task.Delay(_suspendedFor, token);
                    await RecoverHeadlessAsync(known, suspendedBefore, token);
                }
                continue;
            }

            var status = await WaitForWindowAsync(startedPid, known, token);
            if (status is CodexLaunchStatus.Pending or CodexLaunchStatus.Missing &&
                _inventory.Capture().Any(p => known.Contains(p) && HasWindow(p)))
            {
                // A late first window gets one bounded chance to settle before cleanup.
                status = await WaitForWindowAsync(startedPid, known, token,
                    _windowStableFor + _pollDelay * 2 + TimeSpan.FromSeconds(1));
            }
            Log(route, status, watch);
            if (status == CodexLaunchStatus.Ready) return;
            if (status == CodexLaunchStatus.SeparateWindow) throw new CodexUnverifiedWindowException();
            await RecoverHeadlessAsync(known, suspendedBefore, token);
        }

        AssertNoSeparateWindow(_inventory.Capture(), known);
        throw new TimeoutException("Windows не открыла отвечающее окно Codex с идентификатором приложения из Microsoft Store.");
    }

    private async Task<CodexLaunchStatus> WaitForWindowAsync(int startedPid,
        HashSet<ProcessInventoryEntry> known, CancellationToken token, TimeSpan? timeout = null)
    {
        var timer = Stopwatch.StartNew();
        (int ProcessId, nint Handle) previous = default;
        TimeSpan? windowSince = null;
        TimeSpan? suspendedSince = null;
        bool foundProcess = false;
        bool recordedPid = false;
        do
        {
            token.ThrowIfCancellationRequested();
            var snapshot = _inventory.Capture();
            var processes = CodexProcessLocator.FindStoreCodexProcesses(snapshot);
            if (!recordedPid && processes.FirstOrDefault(p => p.ProcessId == startedPid) is { } launched)
            {
                known.Add(launched);
                recordedPid = true;
            }
            var roots = processes.Where(CodexProcessLocator.IsDesktopProcess);
            (int ProcessId, nint Handle) current = default;
            foreach (var root in roots)
            {
                if (!known.Contains(root))
                {
                    if (HasWindow(root)) return CodexLaunchStatus.SeparateWindow;
                    continue;
                }
                var hwnd = _controller.FindDesktopWindow(root, requireResponsive: true, restoreMinimized: true);
                if (hwnd != 0) current = (root.ProcessId, hwnd);
            }
            if (current != default)
            {
                if (current != previous) windowSince = timer.Elapsed;
                if (timer.Elapsed - windowSince!.Value >= _windowStableFor) return CodexLaunchStatus.Ready;
                suspendedSince = null;
            }
            else
            {
                windowSince = null;
                var candidates = processes.Where(p => known.Contains(p) &&
                    (CodexProcessLocator.IsDesktopProcess(p) || IsAppServer(p))).ToList();
                foundProcess = candidates.Count > 0;
                if (foundProcess && candidates.All(_controller.IsSuspended))
                {
                    suspendedSince ??= timer.Elapsed;
                    if (timer.Elapsed - suspendedSince >= _suspendedFor) return CodexLaunchStatus.Suspended;
                }
                else suspendedSince = null;
            }
            previous = current;
            await DelayPollAsync(token);
        } while (timer.Elapsed < (timeout ?? _attemptTimeout));

        return foundProcess ? CodexLaunchStatus.Pending : CodexLaunchStatus.Missing;
    }

    private bool HasWindow(ProcessInventoryEntry process) =>
        CodexProcessLocator.IsDesktopProcess(process) &&
        _controller.FindDesktopWindow(process, requireResponsive: false, restoreMinimized: false) != 0;

    private void AssertNoSeparateWindow(IReadOnlyList<ProcessInventoryEntry> snapshot, HashSet<ProcessInventoryEntry> known)
    {
        if (snapshot.Any(p => !known.Contains(p) && HasWindow(p)))
            throw new CodexUnverifiedWindowException();
    }

    private async Task RecoverHeadlessAsync(HashSet<ProcessInventoryEntry> known,
        HashSet<ProcessInventoryEntry> suspendedBefore, CancellationToken token)
    {
        var snapshot = _inventory.Capture();
        AssertNoSeparateWindow(snapshot, known);
        var pending = new HashSet<ProcessInventoryEntry>();
        foreach (var root in CodexProcessLocator.FindTopLevelStoreCodexProcesses(snapshot))
        {
            if (!CodexProcessLocator.IsDesktopProcess(root) && !IsAppServer(root)) continue;
            bool suspended = _controller.IsSuspended(root);
            if (!known.Contains(root) && !(suspended && suspendedBefore.Contains(root))) continue;
            // A headless app server may be executing a chat. Only a suspended server
            // or one of our own desktop processes can be reclaimed.
            if (IsAppServer(root) && !suspended || HasWindow(root)) continue;
            var tree = DescendantsIncludingRoot(root, snapshot);
            if (tree.Any(p => HasWindow(p) || IsAppServer(p) && !_controller.IsSuspended(p))) continue;
            foreach (var process in tree.Where(p => CodexProcessLocator.IsStoreCodexExecutablePath(p.ExecutablePath)))
                pending.Add(process);
        }

        if (pending.Count == 0) return;
        // Recheck the same identities, never sweep all package processes after the deadline.
        var timer = Stopwatch.StartNew();
        do
        {
            token.ThrowIfCancellationRequested();
            var current = _inventory.Capture();
            AssertNoSeparateWindow(current, known);
            pending.IntersectWith(current);
            if (pending.Count == 0) return;
            if (pending.Any(HasWindow) || current.Any(p => IsAppServer(p) && !_controller.IsSuspended(p) &&
                pending.Any(owner => owner.ProcessId == p.ParentProcessId))) return;
            foreach (var process in pending)
            {
                if (IsAppServer(process) && !_controller.IsSuspended(process)) continue;
                try { _controller.KillHeadlessProcess(process); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            }
            await DelayPollAsync(token);
        } while (timer.Elapsed < StartupRecoveryTimeout);
    }

    private static IReadOnlyList<ProcessInventoryEntry> DescendantsIncludingRoot(ProcessInventoryEntry root,
        IReadOnlyList<ProcessInventoryEntry> snapshot)
    {
        var children = snapshot.ToLookup(p => p.ParentProcessId);
        var seen = new HashSet<int> { root.ProcessId };
        var tree = new List<ProcessInventoryEntry> { root };
        for (var i = 0; i < tree.Count; i++)
            foreach (var child in children[tree[i].ProcessId])
                if (seen.Add(child.ProcessId)) tree.Add(child);
        return tree;
    }

    private static bool IsAppServer(ProcessInventoryEntry process) =>
        CodexProcessLocator.IsStoreCodexExecutablePath(process.ExecutablePath) &&
        process.ExecutablePath!.EndsWith(@"\resources\codex.exe", StringComparison.OrdinalIgnoreCase);

    private void Log(CodexLaunchRoute route, CodexLaunchStatus status, Stopwatch watch)
    {
        try { _logDatabase?.RecordLaunchAttempt(route, status, watch.ElapsedMilliseconds); }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
    }

    private async Task DelayPollAsync(CancellationToken cancellationToken)
    {
        if (_pollDelay > TimeSpan.Zero) await Task.Delay(_pollDelay, cancellationToken);
        else await Task.Yield();
    }
}
