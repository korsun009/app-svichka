using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

public sealed record CodexRuntimeStatus(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("verified")] bool Verified,
    [property: JsonPropertyName("observedAt")] DateTimeOffset ObservedAt);

public static class CodexRuntimeWorker
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DeploymentLookback = TimeSpan.FromMinutes(3);

    public static CodexRuntimeStatus ReadStatus(SqliteAppDatabase database)
    {
        var now = DateTimeOffset.UtcNow;
        var saved = database.ReadCodexRuntime();
        if (saved is not null && now - saved.ObservedAt is { Ticks: >= 0 } age && age <= HeartbeatInterval * 2)
            return saved;

        var version = WindowsCodexPackageProbe.GetInstalledVersion();
        var state = WindowsCodexDesktopProbe.FindOpenProcess() is not null ? "running" : "closed";
        return new CodexRuntimeStatus(state, version, version is not null && database.IsVerifiedCodexVersion(version), now);
    }

    public static async Task RunAsync(SqliteAppDatabase database, CancellationToken token)
    {
        var lastWritten = database.ReadCodexRuntime();
        var stableVersion = lastWritten?.Version;
        var deployments = new List<CodexDeploymentEvent>();
        var deploymentCursor = 0L;
        var lastFullEventScan = DateTimeOffset.MinValue;
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value;
        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                var version = WindowsCodexPackageProbe.GetInstalledVersion();
                if (now - lastFullEventScan >= DeploymentLookback)
                {
                    // Recover even if an administrator cleared the Windows event log.
                    deployments.Clear();
                    deploymentCursor = 0;
                    lastFullEventScan = now;
                }
                var batch = WindowsCodexPackageProbe.ReadRecentDeployments(sid, deploymentCursor);
                deploymentCursor = batch.NewestRecord;
                deployments.RemoveAll(item => now - item.ObservedAt > DeploymentLookback);
                deployments.AddRange(batch.Events);
                var updating = WindowsCodexPackageProbe.HasActiveDeployment(deployments, stableVersion ?? version);
                if (!updating) stableVersion = version;

                var state = updating ? "updating"
                    : WindowsCodexDesktopProbe.FindOpenProcess() is not null ? "running" : "closed";
                if (lastWritten is not null && lastWritten.State == state && lastWritten.Version == version &&
                    now - lastWritten.ObservedAt < HeartbeatInterval) continue;
                database.SaveCodexRuntime(state, version, now);
                if (lastWritten?.State != state || lastWritten.Version != version)
                    DiagnosticLogWorker.Record(database, state switch
                    {
                        "running" => OperationEvent.CodexRunning,
                        "updating" => OperationEvent.CodexUpdating,
                        _ => OperationEvent.CodexClosed
                    }, OperationResult.Success);
                lastWritten = new CodexRuntimeStatus(state, version, false, now);
            }
            catch (SqliteException)
            {
                // The next observation can be published after a transient database error.
            }
        } while (await timer.WaitForNextTickAsync(token));
    }
}

internal sealed record CodexDesktopInstance(int ProcessId, DateTime StartedUtc);

internal static class WindowsCodexDesktopProbe
{
    private static readonly WindowsProcessController Controller = new();
    private static readonly int DesktopSession = ReadDesktopSession();

    internal static CodexDesktopInstance? FindOpenProcess(bool requireResponsive = true, bool requireUnique = false)
    {
        CodexDesktopInstance? found = null;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (found is not null && !requireUnique ||
                        !process.ProcessName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) &&
                        !process.ProcessName.Equals("Codex", StringComparison.OrdinalIgnoreCase) ||
                        process.SessionId != DesktopSession ||
                        process.MainWindowHandle == 0) continue;
                    var started = process.StartTime.ToUniversalTime();
                    var path = WindowsProcessInventory.TryGetExecutablePath(process.Id);
                    var candidate = new ProcessInventoryEntry(process.Id, 0, process.ProcessName, path, started);
                    if (requireUnique && !WindowsCodexPackageProbe.IsRegisteredDesktopPath(candidate)) continue;
                    if (Controller.FindDesktopWindow(candidate, requireResponsive, restoreMinimized: false) != 0 &&
                        !Controller.IsSuspended(candidate))
                    {
                        if (found is not null) return null;
                        found = new CodexDesktopInstance(candidate.ProcessId, started);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // Processes may exit between observing their window and inspecting the package.
                }
            }
        }
        return found;
    }

    private static int ReadDesktopSession()
    {
        using var process = Process.GetCurrentProcess();
        return process.SessionId;
    }
}

internal sealed record CodexDeploymentEvent(Guid ActivityId, int EventId, DateTimeOffset ObservedAt,
    int Operation, string Version);

internal static class WindowsCodexPackageProbe
{
    private const int ErrorInsufficientBuffer = 122;
    private const int DeploymentBegin = 607;
    private const int DeploymentSuccess = 400;
    private const int DeploymentFailure = 401;
    private const string DeploymentLog = "Microsoft-Windows-AppXDeploymentServer/Operational";

    internal static string? GetInstalledVersion() => FindInstalledPackage()?.Version.ToString();

    internal static string? GetDesktopAlias()
    {
        if (FindInstalledPackage() is not { } package) return null;
        if (ReadRegisteredPackagePath(package.Name) is not { } directory) return null;
        try
        {
            var manifest = XDocument.Load(Path.Combine(directory, "AppxManifest.xml"));
            if (FindDesktopAlias(manifest) is not { } alias) return null;
            var aliasPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", CodexAppIdentity.StorePackageFamilyName, alias);
            return RegisteredCodexAliasLauncher.IsAppExecutionAlias(aliasPath) ? aliasPath : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            // The Store can replace the package between these reads. Activation can resolve it again.
            return null;
        }
    }

    internal static bool IsRegisteredDesktopPath(ProcessInventoryEntry process)
    {
        if (!CodexProcessLocator.IsDesktopProcess(process)) return false;
        var root = Path.GetDirectoryName(Path.GetDirectoryName(process.ExecutablePath));
        var package = Path.GetFileName(root);
        return ParsePackageVersion(package) is not null &&
            string.Equals(root, ReadRegisteredPackagePath(package!), StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadRegisteredPackagePath(string packageFullName)
    {
        var length = 0u;
        if (GetPackagePathByFullName(packageFullName, ref length, null) != ErrorInsufficientBuffer || length == 0)
            return null;
        var path = new StringBuilder(checked((int)length));
        return GetPackagePathByFullName(packageFullName, ref length, path) == 0 ? path.ToString() : null;
    }

    internal static string? FindDesktopEntry(XDocument manifest)
    {
        if (manifest.Root is not { } root) return null;
        var ns = root.Name.Namespace;
        var entry = root.Element(ns + "Applications")?.Elements(ns + "Application")
            .FirstOrDefault(app => (string?)app.Attribute("Id") == CodexAppIdentity.DesktopApplicationId);
        var executable = ((string?)entry?.Attribute("Executable"))?.Replace('\\', '/');
        return string.Equals(executable, "app/ChatGPT.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(executable, "app/Codex.exe", StringComparison.OrdinalIgnoreCase) ? executable : null;
    }

    internal static string? FindDesktopAlias(XDocument manifest)
    {
        if (FindDesktopEntry(manifest) is not { } desktop) return null;
        var ns = manifest.Root!.Name.Namespace;
        var application = manifest.Root.Element(ns + "Applications")!.Elements(ns + "Application")
            .Single(app => (string?)app.Attribute("Id") == CodexAppIdentity.DesktopApplicationId);
        foreach (var extension in application.Element(ns + "Extensions")?.Elements() ?? [])
        {
            if ((string?)extension.Attribute("Category") != "windows.appExecutionAlias") continue;
            var target = (string?)extension.Attribute("Executable");
            if (target is not null && !desktop.Equals(target.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var entry in extension.Descendants().Where(element => element.Name.LocalName == "ExecutionAlias"))
            {
                var alias = (string?)entry.Attribute("Alias");
                if (alias is not null && alias.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    alias.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                    return alias;
            }
        }
        return null;
    }

    private static (string Name, Version Version)? FindInstalledPackage()
    {
        var count = 0u;
        var length = 0u;
        var family = CodexAppIdentity.StorePackageFamilyName;
        if (GetPackagesByPackageFamily(family, ref count, 0, ref length, 0) != ErrorInsufficientBuffer ||
            count == 0 || length == 0) return null;

        var names = Marshal.AllocHGlobal(checked((int)count * IntPtr.Size));
        var buffer = Marshal.AllocHGlobal(checked((int)length * sizeof(char)));
        try
        {
            if (GetPackagesByPackageFamily(family, ref count, names, ref length, buffer) != 0) return null;
            (string Name, Version Version)? newest = null;
            for (var index = 0; index < count; index++)
            {
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(names, index * IntPtr.Size));
                if (name is not null && ParsePackageVersion(name) is { } version &&
                    (newest is null || version > newest.Value.Version)) newest = (name, version);
            }
            return newest;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(names);
        }
    }

    internal static Version? ParsePackageVersion(string? name)
    {
        var parts = name?.Split('_');
        if (parts is not [var package, var version, var architecture, "", var publisher] ||
            !package.Equals("OpenAI.Codex", StringComparison.OrdinalIgnoreCase) ||
            !publisher.Equals("2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase) ||
            architecture is not ("x64" or "x86" or "arm64" or "neutral") ||
            !CodexCompatibilityCatalog.TryParsePackageVersion(version, out var parsed))
            return null;
        return parsed;
    }

    internal static bool HasActiveDeployment(IEnumerable<CodexDeploymentEvent> events, string? installedVersion) =>
        events.GroupBy(item => item.ActivityId)
            .Select(group => group.OrderByDescending(item => item.ObservedAt).ThenBy(item => item.EventId).First())
            .Any(item => item.EventId == DeploymentBegin &&
                item.Operation is 1 or 3 or 4 or 5 or 6 or 27 &&
                item.Version != installedVersion);

    internal static (IReadOnlyList<CodexDeploymentEvent> Events, long NewestRecord) ReadRecentDeployments(string? sid,
        long afterRecord)
    {
        if (sid is null) return ([], afterRecord);
        // Operational events contain an exact identity, a user, and a shared
        // activity ID. Store downloads and unrelated packages give no signal here.
        var query = $"*[System[(EventID=400 or EventID=401 or EventID=607) and " +
            $"TimeCreated[timediff(@SystemTime) <= 180000] and EventRecordID > {afterRecord.ToString(CultureInfo.InvariantCulture)}]]";
        var result = new List<CodexDeploymentEvent>();
        var newest = afterRecord;
        try
        {
            using var reader = new EventLogReader(new EventLogQuery(DeploymentLog, PathType.LogName, query)
            {
                ReverseDirection = true
            });
            while (reader.ReadEvent() is { } entry)
            {
                using (entry)
                {
                    if (entry.RecordId is long recordId && recordId > newest) newest = recordId;
                    if (entry.ActivityId is not Guid activityId || activityId == Guid.Empty ||
                        entry.TimeCreated is not DateTime observedAt) continue;
                    var data = entry.Properties;
                    // These event schemas start with DeploymentOperation and
                    // PackageFullName; event 607 follows with UserSid.
                    if (data.Count < 2 || data[0].Value is not uint operation ||
                        entry.Id == DeploymentBegin && (data.Count < 3 || data[2].Value as string != sid) ||
                        ParsePackageVersion(data[1].Value as string) is not { } version) continue;
                    result.Add(new CodexDeploymentEvent(activityId, entry.Id, observedAt, (int)operation, version.ToString()));
                }
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            // Restricted or disabled Windows logs leave running/closed and version available.
            return ([], afterRecord);
        }
        return (result, newest);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string packageFamilyName, ref uint count,
        nint packageFullNames, ref uint bufferLength, nint buffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string packageFullName, ref uint pathLength, StringBuilder? path);
}
