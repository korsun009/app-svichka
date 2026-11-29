using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

public sealed class CodexProcessServiceTests
{
    private const string StoreRoot =
        @"C:\Program Files\WindowsApps\OpenAI.Codex_26.730.8199.0_x64__2p2nqsd0c76g0\app";

    [Fact]
    public void LocatorFindsCurrentStoreTopologyAndRoot()
    {
        var processes = CurrentTopology();

        var storeProcesses = CodexProcessLocator.FindStoreCodexProcesses(processes);
        var roots = CodexProcessLocator.FindStoreCodexRoots(processes);

        Assert.Equal([100, 101, 102, 103], storeProcesses.Select(process => process.ProcessId));
        Assert.Equal([100], roots.Select(process => process.ProcessId));
    }

    [Fact]
    public void LocatorExcludesChatGptClassicPackage()
    {
        var processes = new[]
        {
            Process(200, 20, "ChatGPT", @"C:\Program Files\WindowsApps\OpenAI.ChatGPT-Desktop_1.0.0.0_x64__2p2nqsd0c76g0\app\ChatGPT.exe"),
            Process(201, 200, "ChatGPT", @"C:\Program Files\WindowsApps\OpenAI.ChatGPT-Desktop_1.0.0.0_x64__2p2nqsd0c76g0\app\ChatGPT.exe")
        };

        Assert.Empty(CodexProcessLocator.FindStoreCodexProcesses(processes));
        Assert.Empty(CodexProcessLocator.FindStoreCodexRoots(processes));
    }

    [Fact]
    public void LocatorExcludesArbitraryAndVsCodeCodexExecutables()
    {
        var processes = new[]
        {
            Process(300, 30, "codex", @"C:\Tools\codex.exe"),
            Process(301, 31, "codex", @"C:\Users\test\.vscode\extensions\openai.chatgpt-1.2.3\bin\windows-x86_64\codex.exe")
        };

        Assert.Empty(CodexProcessLocator.FindStoreCodexProcesses(processes));
    }

    [Fact]
    public async Task LauncherActivatesOnlyExactStoreAumid()
    {
        var activator = new RecordingAppActivator();
        var launcher = new WindowsCodexAppLauncher(activator);
        await launcher.LaunchAsync(default);
        Assert.Equal([CodexAppIdentity.StoreAumid], activator.ActivatedAumids);
    }

    [Fact]
    public async Task StopClosesStoreRootThenKillsOnlyRemainingStoreTree()
    {
        var inventory = new MutableProcessInventory(CurrentTopology());
        var controller = new RecordingProcessController(inventory);
        var launcher = new RecordingCodexAppLauncher();
        var service = new WindowsCodexProcessService(
            inventory,
            controller,
            launcher,
            gracefulCloseDelay: TimeSpan.Zero,
            pollDelay: TimeSpan.Zero);

        await service.StopCodexAsync(TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(["close:100", "kill:100"], controller.Operations);
        Assert.DoesNotContain(controller.Operations, operation => operation.Contains(":200", StringComparison.Ordinal));
        Assert.DoesNotContain(controller.Operations, operation => operation.Contains(":300", StringComparison.Ordinal));
        Assert.DoesNotContain(controller.Operations, operation => operation.Contains(":301", StringComparison.Ordinal));
        Assert.Equal([200, 201, 300, 301, 302], inventory.Capture().Select(process => process.ProcessId));
    }

    [Fact]
    public async Task AcceptedActivationWithoutWindowDoesNotReportSuccess()
    {
        var inventory = new MutableProcessInventory([]);
        var service = new WindowsCodexProcessService(inventory, new RecordingProcessController(inventory),
            new RecordingCodexAppLauncher(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.LaunchCodexAsync(cancellation.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaunchRecyclesSuspendedAttemptThenWaitsForRespondingWindow(bool helperOnly)
    {
        var inventory = new MutableProcessInventory([]);
        var controller = new RecordingProcessController(inventory);
        var primary = new RecordingCodexAppLauncher(() =>
        {
            inventory.Add(helperOnly
                ? Process(100, 10, "codex", Path.Combine(StoreRoot, "resources", "codex.exe"))
                : Process(100, 10, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe")));
            controller.Suspended.Add(100);
        });
        var shell = new RecordingCodexAppLauncher(() =>
        {
            Assert.DoesNotContain(inventory.Capture(), process => process.ProcessId == 100);
            inventory.Add(Process(110, 10, "Codex", Path.Combine(StoreRoot, "Codex.exe")));
            controller.Windows[110] = 1234;
        });
        var service = new WindowsCodexProcessService(inventory, controller, primary,
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), shellLauncher: shell,
            attemptTimeout: TimeSpan.FromSeconds(1), windowStableFor: TimeSpan.FromMilliseconds(10),
            suspendedFor: TimeSpan.FromMilliseconds(10), exitQuietPeriod: TimeSpan.FromMilliseconds(10));

        await service.LaunchCodexAsync(default);

        Assert.Equal(1, primary.Activations);
        Assert.Equal(1, shell.Activations);
        Assert.Contains("kill:100", controller.Operations);
        Assert.DoesNotContain("kill:110", controller.Operations);
        Assert.True(Assert.Single(service.FindRunningCodexProcesses()).HasOpenWindow);
    }

    [Fact]
    public void ExecutableLaunchUsesTheSameWindowsIdentityAsTheStoreShortcut()
    {
        const string executable = @"C:\Program Files\WindowsApps\Publisher's app\ChatGPT.exe";
        var start = RegisteredCodexExecutableLauncher.CreateStartInfo(executable);

        Assert.False(start.UseShellExecute);
        Assert.True(start.CreateNoWindow);
        Assert.EndsWith(@"\WindowsPowerShell\v1.0\powershell.exe", start.FileName);
        Assert.Contains("-NoProfile", start.ArgumentList);
        Assert.Contains("-NonInteractive", start.ArgumentList);
        var command = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(start.ArgumentList[^1]));
        Assert.Contains("Invoke-CommandInDesktopPackage", command);
        Assert.Contains($"-PackageFamilyName '{CodexAppIdentity.StorePackageFamilyName}' -AppId 'App'", command);
        Assert.Contains(@"-Command 'C:\Program Files\WindowsApps\Publisher''s app\ChatGPT.exe'", command);
    }

    [Fact]
    public async Task LaunchTriesRegisteredExecutableBeforeStoreActivation()
    {
        var inventory = new MutableProcessInventory([]);
        var controller = new RecordingProcessController(inventory);
        var direct = new RecordingCodexAppLauncher(() =>
        {
            inventory.Add(Process(110, 10, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe")));
            controller.Windows[110] = 1234;
        });
        var activation = new RecordingCodexAppLauncher();
        var shell = new RecordingCodexAppLauncher();
        var service = new WindowsCodexProcessService(inventory, controller, activation,
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), shellLauncher: shell,
            attemptTimeout: TimeSpan.FromMilliseconds(300), windowStableFor: TimeSpan.Zero,
            directLauncher: direct);

        await service.LaunchCodexAsync(default);

        Assert.Equal(1, direct.Activations);
        Assert.Equal(0, activation.Activations);
        Assert.Equal(0, shell.Activations);
        Assert.True(Assert.Single(service.FindRunningCodexProcesses()).HasOpenWindow);
    }

    [Fact]
    public async Task MissingRegisteredExecutableFallsThroughToStoreActivationImmediately()
    {
        var inventory = new MutableProcessInventory([]);
        var controller = new RecordingProcessController(inventory);
        var direct = new RecordingCodexAppLauncher(() => throw new FileNotFoundException());
        var activation = new RecordingCodexAppLauncher(() =>
        {
            inventory.Add(Process(110, 10, "Codex", Path.Combine(StoreRoot, "Codex.exe")));
            controller.Windows[110] = 1234;
        });
        var service = new WindowsCodexProcessService(inventory, controller, activation,
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), attemptTimeout: TimeSpan.FromSeconds(15),
            windowStableFor: TimeSpan.Zero, directLauncher: direct);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        await service.LaunchCodexAsync(cancellation.Token);

        Assert.Equal(1, direct.Activations);
        Assert.Equal(1, activation.Activations);
        Assert.Empty(controller.Operations);
    }

    [Theory]
    [InlineData("app/ChatGPT.exe", "app/ChatGPT.exe")]
    [InlineData("app/chatgpt.EXE", "app/chatgpt.EXE")]
    [InlineData(@"app\Codex.exe", "app/Codex.exe")]
    [InlineData("../ChatGPT.exe", null)]
    [InlineData("app/resources/extension-host.exe", null)]
    public void OnlyTheRegisteredDesktopEntryCanBeStartedDirectly(string executable, string? expected)
    {
        var manifest = System.Xml.Linq.XDocument.Parse($"""
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Applications>
                <Application Id="CodexChromeNativeHost" Executable="app/resources/extension-host.exe" />
                <Application Id="App" Executable="{executable}" />
              </Applications>
            </Package>
            """);

        Assert.Equal(expected, WindowsCodexPackageProbe.FindDesktopEntry(manifest));
    }

    [Fact]
    public async Task OpenDoesNotKillAnExistingAppServerWithoutAWindow()
    {
        var server = Process(102, 100, "codex", Path.Combine(StoreRoot, "resources", "codex.exe"));
        var inventory = new MutableProcessInventory([server]);
        var controller = new RecordingProcessController(inventory);
        var launcher = new RecordingCodexAppLauncher();
        var service = new WindowsCodexProcessService(inventory, controller, launcher,
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), attemptTimeout: TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAsync<TimeoutException>(() => service.LaunchCodexAsync(default));

        Assert.Equal(3, launcher.Activations);
        Assert.Empty(controller.Operations);
        Assert.False(Assert.Single(service.FindRunningCodexProcesses()).HasOpenWindow);
    }

    [Fact]
    public async Task StopWaitsThroughBriefEmptySnapshotWhenAnOrphanIsStillStarting()
    {
        var desktop = Process(100, 10, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var orphan = Process(102, 100, "codex", Path.Combine(StoreRoot, "resources", "codex.exe"));
        var inventory = new MutableProcessInventory([desktop]);
        inventory.OnCapture = count => { if (count == 4) inventory.Add(orphan); };
        var controller = new RecordingProcessController(inventory);
        var service = new WindowsCodexProcessService(inventory, controller, new RecordingCodexAppLauncher(),
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), exitQuietPeriod: TimeSpan.FromMilliseconds(30));

        await service.StopCodexAsync(TimeSpan.FromSeconds(2), default);

        Assert.Contains("kill:102", controller.Operations);
        Assert.Empty(inventory.Capture());
    }

    private static IReadOnlyList<ProcessInventoryEntry> CurrentTopology()
    {
        return
        [
            Process(100, 10, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe")),
            Process(101, 100, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe")),
            Process(102, 100, "codex", Path.Combine(StoreRoot, "resources", "codex.exe")),
            Process(103, 102, "codex-code-mode-host", Path.Combine(StoreRoot, "resources", "codex-code-mode-host.exe")),
            Process(200, 20, "ChatGPT", @"C:\Program Files\WindowsApps\OpenAI.ChatGPT-Desktop_1.0.0.0_x64__2p2nqsd0c76g0\app\ChatGPT.exe"),
            Process(201, 200, "ChatGPT", @"C:\Program Files\WindowsApps\OpenAI.ChatGPT-Desktop_1.0.0.0_x64__2p2nqsd0c76g0\app\ChatGPT.exe"),
            Process(300, 30, "codex", @"C:\Tools\codex.exe"),
            Process(301, 31, "codex", @"C:\Users\test\.vscode\extensions\openai.chatgpt-1.2.3\bin\windows-x86_64\codex.exe"),
            Process(302, 32, "node", Path.Combine(StoreRoot, "resources", "cua_node", "bin", "node.exe"))
        ];
    }

    [Fact]
    public async Task StopCompletesWhenStoreHelperSurvivesBesideMainTree()
    {
        var helper = Process(104, 999, "codex", Path.Combine(StoreRoot, "resources", "codex.exe"));
        var inventory = new MutableProcessInventory(CurrentTopology().Append(helper));
        var controller = new RecordingProcessController(inventory);
        var service = new WindowsCodexProcessService(inventory, controller, new RecordingCodexAppLauncher(),
            TimeSpan.Zero, TimeSpan.FromMilliseconds(5));
        await service.StopCodexAsync(TimeSpan.FromSeconds(1), default);
        Assert.Contains("kill:104", controller.Operations);
        Assert.Contains(inventory.Capture(), p => p.ProcessId == 302);
    }

    private static ProcessInventoryEntry Process(int processId, int parentProcessId, string name, string path)
    {
        return new ProcessInventoryEntry(processId, parentProcessId, name, path);
    }

    private sealed class MutableProcessInventory : IProcessInventory
    {
        private readonly List<ProcessInventoryEntry> _processes;

        public MutableProcessInventory(IEnumerable<ProcessInventoryEntry> processes)
        {
            _processes = processes.ToList();
        }

        private int _captures;
        public Action<int>? OnCapture { get; set; }
        public void Add(ProcessInventoryEntry process) => _processes.Add(process);

        public IReadOnlyList<ProcessInventoryEntry> Capture()
        {
            OnCapture?.Invoke(++_captures);
            return _processes.OrderBy(process => process.ProcessId).ToArray();
        }

        public void RemoveTree(int rootProcessId)
        {
            var ids = new HashSet<int> { rootProcessId };
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var process in _processes)
                {
                    if (ids.Contains(process.ParentProcessId) && ids.Add(process.ProcessId))
                    {
                        changed = true;
                    }
                }
            }

            _processes.RemoveAll(process => ids.Contains(process.ProcessId));
        }
    }

    private sealed class RecordingProcessController : IProcessController
    {
        private readonly MutableProcessInventory _inventory;

        public RecordingProcessController(MutableProcessInventory inventory)
        {
            _inventory = inventory;
        }

        public List<string> Operations { get; } = [];
        public Dictionary<int, nint> Windows { get; } = [];
        public HashSet<int> Suspended { get; } = [];

        public nint FindDesktopWindow(ProcessInventoryEntry process, bool requireResponsive, bool restoreMinimized) =>
            requireResponsive && IsSuspended(process) ? 0 : Windows.GetValueOrDefault(process.ProcessId);
        public bool IsSuspended(ProcessInventoryEntry process) => Suspended.Contains(process.ProcessId);

        public bool TryCloseMainWindow(ProcessInventoryEntry process)
        {
            Operations.Add($"close:{process.ProcessId}");
            return true;
        }

        public void KillProcessTree(ProcessInventoryEntry process)
        {
            Operations.Add($"kill:{process.ProcessId}");
            _inventory.RemoveTree(process.ProcessId);
        }
    }

    private sealed class RecordingAppActivator : IAppActivator
    {
        public List<string> ActivatedAumids { get; } = [];

        public void Activate(string aumid)
        {
            ActivatedAumids.Add(aumid);
        }
    }

    private sealed class RecordingCodexAppLauncher(Action? onLaunch = null) : ICodexAppLauncher
    {
        public int Activations { get; private set; }

        public Task LaunchAsync(CancellationToken cancellationToken)
        {
            Activations++;
            onLaunch?.Invoke();
            return Task.CompletedTask;
        }
    }
}
