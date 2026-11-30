using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexAccountSwitcher.Core;

public sealed record ProcessInventoryEntry(
    int ProcessId,
    int ParentProcessId,
    string ProcessName,
    string? ExecutablePath,
    DateTime? StartedUtc = null);

public interface IProcessInventory
{
    IReadOnlyList<ProcessInventoryEntry> Capture();
}

public interface IProcessController
{
    bool TryCloseMainWindow(ProcessInventoryEntry process);
    void KillProcess(ProcessInventoryEntry process);
    nint FindDesktopWindow(ProcessInventoryEntry process, bool requireResponsive, bool restoreMinimized);
    bool IsSuspended(ProcessInventoryEntry process);
    bool HasStoreTaskbarIdentity(ProcessInventoryEntry process, nint window);
    void KillHeadlessProcess(ProcessInventoryEntry process, bool requireSuspended);
    bool IsElectronHelper(ProcessInventoryEntry process) => false;
    IDisposable? HoldProcessIdentity(ProcessInventoryEntry process) => null;
}

public sealed class WindowsProcessInventory : IProcessInventory
{
    private static readonly int SessionId = GetCurrentSessionId();

    private static int GetCurrentSessionId()
    {
        using var current = Process.GetCurrentProcess();
        return current.SessionId;
    }

    public IReadOnlyList<ProcessInventoryEntry> Capture()
    {
        var parentProcessIds = NativeProcessSnapshot.CaptureParentProcessIds();
        var result = new List<ProcessInventoryEntry>();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.SessionId != SessionId) continue;
                    var processId = process.Id;
                    parentProcessIds.TryGetValue(processId, out var parentProcessId);
                    var executablePath = TryGetExecutablePath(processId);
                    var started = CodexProcessLocator.IsStoreCodexExecutablePath(executablePath)
                        ? process.StartTime.ToUniversalTime() : (DateTime?)null;
                    result.Add(new ProcessInventoryEntry(
                        processId,
                        parentProcessId,
                        process.ProcessName,
                        executablePath, started));
                }
                catch
                {
                    // Processes can exit or become inaccessible while the snapshot is assembled.
                }
            }
        }

        return result.OrderBy(process => process.ProcessId).ToArray();
    }

    internal static string? TryGetExecutablePath(int processId)
    {
        const uint processQueryLimitedInformation = 0x1000;
        var processHandle = OpenProcess(processQueryLimitedInformation, inheritHandle: false, processId);
        if (processHandle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var path = new StringBuilder(32768);
            var pathLength = (uint)path.Capacity;
            return QueryFullProcessImageName(processHandle, 0, path, ref pathLength)
                ? path.ToString()
                : null;
        }
        finally
        {
            CloseHandle(processHandle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(
        IntPtr processHandle,
        uint flags,
        StringBuilder executablePath,
        ref uint executablePathLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static class NativeProcessSnapshot
    {
        private const uint SnapshotProcesses = 0x00000002;
        private static readonly IntPtr InvalidHandleValue = new(-1);

        public static IReadOnlyDictionary<int, int> CaptureParentProcessIds()
        {
            var result = new Dictionary<int, int>();
            var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
            if (snapshot == InvalidHandleValue)
            {
                return result;
            }

            try
            {
                var entry = new ProcessEntry32
                {
                    Size = (uint)Marshal.SizeOf<ProcessEntry32>()
                };

                if (!Process32First(snapshot, ref entry))
                {
                    return result;
                }

                do
                {
                    result[(int)entry.ProcessId] = (int)entry.ParentProcessId;
                }
                while (Process32Next(snapshot, ref entry));

                return result;
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct ProcessEntry32
        {
            public uint Size;
            public uint UsageCount;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint ThreadCount;
            public uint ParentProcessId;
            public int BasePriority;
            public uint Flags;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ExecutableFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}

public sealed class WindowsProcessController : IProcessController
{
    private static readonly Regex ElectronHelperFlag = new(
        @"^\s*(?:""[^""]+""|\S+)\s+--type=(?:renderer|utility|gpu-process|crashpad-handler)(?:\s|$)",
        RegexOptions.CultureInvariant);

    public IDisposable? HoldProcessIdentity(ProcessInventoryEntry process) =>
        GetValidatedStoreProcess(process, holdHandle: true);

    public bool TryCloseMainWindow(ProcessInventoryEntry process)
    {
        using var runningProcess = GetValidatedStoreProcess(process, holdHandle: true);
        return runningProcess?.CloseMainWindow() ?? false;
    }

    public void KillProcess(ProcessInventoryEntry process)
    {
        using var runningProcess = GetValidatedStoreProcess(process, holdHandle: true);
        if (runningProcess is not null && !runningProcess.HasExited)
        {
            runningProcess.Kill();
        }
    }

    public void KillHeadlessProcess(ProcessInventoryEntry expected, bool requireSuspended)
    {
        using var process = GetValidatedStoreProcess(expected, holdHandle: true);
        if (process is null || process.HasExited || FindDesktopWindow(expected, false, false) != 0 ||
            requireSuspended && !IsSuspended(expected)) return;
        // Recovery owns only this observed process. Other descendants can include user tools.
        process.Kill();
    }

    public bool IsElectronHelper(ProcessInventoryEntry expected)
    {
        if (!CodexProcessLocator.IsDesktopProcess(expected) || expected.StartedUtc is null) return false;
        try
        {
            using var process = GetValidatedStoreProcess(expected, holdHandle: true);
            if (process is null) return false;
            var query = FormattableString.Invariant(
                $"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {expected.ProcessId} AND ParentProcessId = {expected.ParentProcessId}");
            using var searcher = new ManagementObjectSearcher(@"root\cimv2", query,
                new System.Management.EnumerationOptions { Timeout = TimeSpan.FromMilliseconds(750), Rewindable = false });
            using var records = searcher.Get();
            foreach (ManagementObject record in records)
            {
                using var inspected = record;
                if (record["CommandLine"] is string commandLine && ElectronHelperFlag.IsMatch(commandLine)) return true;
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException) { }
        return false;
    }

    public nint FindDesktopWindow(ProcessInventoryEntry process, bool requireResponsive, bool restoreMinimized)
    {
        if (!CodexProcessLocator.IsDesktopProcess(process)) return 0;
        using var runningProcess = GetValidatedStoreProcess(process);
        if (runningProcess is null) return 0;

        nint window;
        try { window = runningProcess.MainWindowHandle; }
        catch (InvalidOperationException) { return 0; }
        if (window == 0 || !IsWindowVisible(window) ||
            GetWindowThreadProcessId(window, out var windowProcessId) == 0 ||
            windowProcessId != process.ProcessId) return 0;

        const uint cloaked = 14;
        // A cloaked window on another desktop must still protect an existing
        // instance from cleanup, but it cannot confirm a successful launch.
        if (!requireResponsive) return window;
        if (DwmGetWindowAttribute(window, cloaked, out var cloakState, sizeof(int)) == 0 && cloakState != 0)
            return 0;

        const uint abortIfHungOrExited = 0x0002 | 0x0020;
        if (SendMessageTimeoutW(window, 0, 0, 0, abortIfHungOrExited, 150, out _) == 0) return 0;

        if (restoreMinimized && IsIconic(window))
        {
            ShowWindowAsync(window, 9); // SW_RESTORE
            return 0;
        }
        return window;
    }

    public bool HasStoreTaskbarIdentity(ProcessInventoryEntry process, nint window) =>
        window != 0 && GetWindowThreadProcessId(window, out var owner) != 0 &&
        owner == process.ProcessId && WindowsTaskbarIdentity.MatchesDesktop(process.ProcessId, window);

    public bool IsSuspended(ProcessInventoryEntry process)
    {
        using var runningProcess = GetValidatedStoreProcess(process);
        if (runningProcess is null) return false;
        try
        {
            var threads = runningProcess.Threads;
            var suspended = threads.Count > 0;
            foreach (ProcessThread thread in threads)
            {
                using var inspected = thread;
                if (thread.ThreadState != System.Diagnostics.ThreadState.Wait ||
                    thread.WaitReason != ThreadWaitReason.Suspended) suspended = false;
            }
            return suspended;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, uint attribute, out int value, int valueSize);

    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nuint wParam, nint lParam,
        uint flags, uint timeout, out nuint result);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(nint window, int command);

    private static Process? GetValidatedStoreProcess(ProcessInventoryEntry expected, bool holdHandle = false)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(expected.ProcessId);
            if (holdHandle) _ = process.SafeHandle;
            if (process.HasExited)
            {
                process.Dispose();
                return null;
            }

            var currentPath = WindowsProcessInventory.TryGetExecutablePath(process.Id);
            if (!CodexProcessLocator.IsStoreCodexExecutablePath(currentPath)
                || !string.Equals(currentPath, expected.ExecutablePath, StringComparison.OrdinalIgnoreCase)
                || (expected.StartedUtc is { } started && process.StartTime.ToUniversalTime() != started))
            {
                process.Dispose();
                return null;
            }

            return process;
        }
        catch
        {
            process?.Dispose();
            return null;
        }
    }
}
