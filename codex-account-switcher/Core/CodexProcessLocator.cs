namespace CodexAccountSwitcher.Core;

public static class CodexProcessLocator
{
    private const string WindowsAppsDirectoryName = "WindowsApps";
    private const string StorePackageDirectoryPrefix = "OpenAI.Codex_";
    private const string StorePublisherSuffix = "__2p2nqsd0c76g0";

    public static bool IsStoreCodexExecutablePath(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        var segments = executablePath
            .Replace('/', '\\')
            .Split('\\', StringSplitOptions.RemoveEmptyEntries);

        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (segments[index].Equals(WindowsAppsDirectoryName, StringComparison.OrdinalIgnoreCase)
                && segments[index + 1].StartsWith(StorePackageDirectoryPrefix, StringComparison.OrdinalIgnoreCase)
                && segments[index + 1].EndsWith(StorePublisherSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<ProcessInventoryEntry> FindStoreCodexProcesses(
        IReadOnlyCollection<ProcessInventoryEntry> processes)
    {
        var storeProcessIds = processes
            .Where(process => IsStoreCodexExecutablePath(process.ExecutablePath)
                && !string.Equals(Path.GetFileName(process.ExecutablePath), "node.exe", StringComparison.OrdinalIgnoreCase))
            .Select(process => process.ProcessId)
            .ToHashSet();

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var process in processes)
            {
                if (storeProcessIds.Contains(process.ParentProcessId)
                    && storeProcessIds.Add(process.ProcessId))
                {
                    changed = true;
                }
            }
        }

        return processes
            .Where(process => storeProcessIds.Contains(process.ProcessId))
            .OrderBy(process => process.ProcessId)
            .ToArray();
    }

    public static IReadOnlyList<ProcessInventoryEntry> FindStoreCodexRoots(
        IReadOnlyCollection<ProcessInventoryEntry> processes)
    {
        return FindTopLevelStoreCodexProcesses(processes)
            .Where(IsDesktopProcess)
            .ToArray();
    }

    public static IReadOnlyList<ProcessInventoryEntry> FindTopLevelStoreCodexProcesses(
        IReadOnlyCollection<ProcessInventoryEntry> processes)
    {
        var storeProcesses = FindStoreCodexProcesses(processes);
        var storeProcessIds = storeProcesses.Select(process => process.ProcessId).ToHashSet();

        return storeProcesses
            .Where(process => !storeProcessIds.Contains(process.ParentProcessId))
            .OrderBy(process => process.ProcessId)
            .ToArray();
    }

    internal static bool IsDesktopProcess(ProcessInventoryEntry process)
    {
        if (!IsStoreCodexExecutablePath(process.ExecutablePath)) return false;
        var executable = process.ExecutablePath!.Replace('/', '\\');
        return executable.EndsWith(@"\app\ChatGPT.exe", StringComparison.OrdinalIgnoreCase) ||
            executable.EndsWith(@"\app\Codex.exe", StringComparison.OrdinalIgnoreCase);
    }
}
