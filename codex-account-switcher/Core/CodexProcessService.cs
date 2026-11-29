using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodexAccountSwitcher.Core;

public interface ICodexProcessService
{
    IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses();
    Task StopCodexAsync(TimeSpan timeout, CancellationToken cancellationToken);
    Task LaunchCodexAsync(CancellationToken cancellationToken);
}

public sealed class WindowsCodexProcessService : ICodexProcessService
{
    private static readonly TimeSpan StartupRecoveryTimeout = TimeSpan.FromSeconds(6);
    private readonly IProcessInventory _inventory;
    private readonly IProcessController _controller;
    private readonly IReadOnlyList<ICodexAppLauncher> _launchers;
    private readonly TimeSpan _gracefulCloseDelay;
    private readonly TimeSpan _pollDelay;
    private readonly TimeSpan _attemptTimeout;
    private readonly TimeSpan _windowStableFor;
    private readonly TimeSpan _suspendedFor;
    private readonly TimeSpan _exitQuietPeriod;

    public WindowsCodexProcessService()
        : this(
            new WindowsProcessInventory(),
            new WindowsProcessController(),
            new WindowsCodexAppLauncher(),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromMilliseconds(250),
            shellLauncher: new WindowsCodexAppLauncher(new ExplorerStoreAppActivator()),
            directLauncher: new RegisteredCodexExecutableLauncher())
    {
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
        _launchers = directLauncher is null ? [launcher, shellLauncher, shellLauncher] : [directLauncher, launcher, shellLauncher];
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

    public async Task LaunchCodexAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var initial = CodexProcessLocator.FindStoreCodexProcesses(_inventory.Capture());
        // The standalone Open command can target an already running desktop.
        // Preserve an existing window (including a cloaked/minimized one) or
        // an existing app server that might still be running chats.
        var protectExisting = initial.Any(process =>
            _controller.FindDesktopWindow(process, requireResponsive: false, restoreMinimized: false) != 0 ||
            (IsAppServer(process) && !_controller.IsSuspended(process)));
        var sawSuspended = false;
        Exception? activationFailure = null;
        foreach (var launcher in _launchers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await launcher.LaunchAsync(cancellationToken);
            }
            catch (FileNotFoundException ex)
            {
                // Resolving the registered executable failed before a process was started.
                activationFailure = ex;
                continue;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or COMException)
            {
                activationFailure = ex;
            }
            var readiness = await WaitForWindowAsync(cancellationToken);
            if (readiness == WindowReadiness.Ready) return;
            sawSuspended |= readiness == WindowReadiness.Suspended;

            if (!protectExisting)
            {
                // Recheck once before recycling the attempt: a slow cold start
                // can create a responding window just past the last poll.
                var current = _inventory.Capture();
                var settle = _windowStableFor + _pollDelay * 2 + TimeSpan.FromSeconds(1);
                if (FindWindow(current) != 0 && await WaitForWindowAsync(cancellationToken, settle) == WindowReadiness.Ready)
                    return;
                await StopCodexAsync(StartupRecoveryTimeout, cancellationToken);
            }
        }

        var detail = sawSuspended ? " Windows оставляла процесс в приостановленном состоянии." : "";
        throw new TimeoutException($"Codex не открыл отвечающее окно после всех попыток запуска.{detail}", activationFailure);
    }

    private enum WindowReadiness { Ready, Suspended, TimedOut }

    private async Task<WindowReadiness> WaitForWindowAsync(CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var timer = Stopwatch.StartNew();
        nint previousWindow = 0;
        TimeSpan? windowSince = null;
        TimeSpan? suspendedSince = null;
        while (timer.Elapsed < (timeout ?? _attemptTimeout))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var processes = _inventory.Capture();
            var window = FindWindow(processes);
            if (window != 0)
            {
                if (window != previousWindow) windowSince = timer.Elapsed;
                if (timer.Elapsed - windowSince!.Value >= _windowStableFor) return WindowReadiness.Ready;
                suspendedSince = null;
            }
            else
            {
                windowSince = null;
                var desktop = CodexProcessLocator.FindStoreCodexRoots(processes);
                var candidates = desktop.Count > 0 ? desktop :
                    CodexProcessLocator.FindStoreCodexProcesses(processes).Where(IsAppServer).ToArray();
                if (candidates.Count > 0 && candidates.All(_controller.IsSuspended))
                {
                    suspendedSince ??= timer.Elapsed;
                    if (timer.Elapsed - suspendedSince.Value >= _suspendedFor) return WindowReadiness.Suspended;
                }
                else suspendedSince = null;
            }
            previousWindow = window;
            await DelayPollAsync(cancellationToken);
        }
        return WindowReadiness.TimedOut;
    }

    private nint FindWindow(IReadOnlyList<ProcessInventoryEntry> processes)
    {
        foreach (var root in CodexProcessLocator.FindStoreCodexRoots(processes))
        {
            var window = _controller.FindDesktopWindow(root, requireResponsive: true, restoreMinimized: true);
            if (window != 0) return window;
        }
        return 0;
    }

    private static bool IsAppServer(ProcessInventoryEntry process) =>
        !CodexProcessLocator.IsDesktopProcess(process) &&
        string.Equals(Path.GetFileName(process.ExecutablePath), "codex.exe", StringComparison.OrdinalIgnoreCase);

    private async Task DelayPollAsync(CancellationToken cancellationToken)
    {
        if (_pollDelay > TimeSpan.Zero) await Task.Delay(_pollDelay, cancellationToken);
        else await Task.Yield();
    }
}
