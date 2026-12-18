using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

[Collection(nameof(WindowsTimingCollection))]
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
        // Issue #1: Windows can show this registration under ChatGPT in Start.
        Assert.Equal(["OpenAI.Codex_2p2nqsd0c76g0!App"], activator.ActivatedAumids);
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
            pollDelay: TimeSpan.FromMilliseconds(2), exitQuietPeriod: TimeSpan.FromMilliseconds(10));

        await service.StopCodexAsync(TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(["close:100", "kill:100", "kill:101", "kill:102", "kill:103"], controller.Operations);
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
        }, pid: 100);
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
        Assert.Contains("reclaim:100", controller.Operations);
        Assert.DoesNotContain("kill:110", controller.Operations);
        Assert.True(Assert.Single(service.FindRunningCodexProcesses()).HasOpenWindow);
    }

    [Theory]
    [InlineData("chatgpt-desktop.exe", "chatgpt-desktop.exe")]
    [InlineData("codex-desktop.exe", "codex-desktop.exe")]
    [InlineData("../chatgpt.exe", null)]
    [InlineData("sub\\\\codex.exe", null)]
    public void LaunchReadsAliasOnlyFromTheMainRegisteredDesktop(string alias, string? expected)
    {
        var manifest = System.Xml.Linq.XDocument.Parse($"""
            <Package><Applications>
              <Application Id="CodexChromeNativeHost" Executable="app/resources/native-host.exe">
                <Extensions><Extension Category="windows.appExecutionAlias"><ExecutionAlias Alias="wrong.exe"/></Extension></Extensions>
              </Application>
              <Application Id="App" Executable="app/ChatGPT.exe"><Extensions>
                <Extension Category="windows.appExecutionAlias" Executable="app/resources/other.exe">
                  <ExecutionAlias Alias="wrong.exe"/>
                </Extension>
                <Extension Category="windows.appExecutionAlias"><AppExecutionAlias>
                  <ExecutionAlias Alias="{alias}"/>
                </AppExecutionAlias></Extension>
              </Extensions></Application>
            </Applications></Package>
            """);
        Assert.Equal(expected, WindowsCodexPackageProbe.FindDesktopAlias(manifest));
    }

    [Fact]
    public async Task ManualWindowFromAnotherPidCannotSatisfyActivationOrBeKilled()
    {
        var inventory = new MutableProcessInventory([]);
        var controller = new RecordingProcessController(inventory);
        var launcher = new RecordingCodexAppLauncher(() =>
        {
            inventory.Add(Process(120, 10, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe")));
            controller.Windows[120] = 8888;
        }, pid: 110);
        var service = new WindowsCodexProcessService(inventory, controller, launcher,
            TimeSpan.Zero, TimeSpan.FromMilliseconds(1), windowStableFor: TimeSpan.Zero);

        await Assert.ThrowsAsync<CodexUnverifiedWindowException>(() => service.LaunchFreshCodexAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConfirmFailedLaunchStoppedAsync(TimeSpan.FromMilliseconds(20), default));
        Assert.Empty(controller.Operations);
        Assert.Equal(1, launcher.Activations);
    }

    [Fact]
    public async Task AWindowFromAReusedActivationPidCannotConfirmTheLaunch()
    {
        var starting = Process(110, 1, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe")) with
        {
            StartedUtc = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc)
        };
        var replacement = starting with { StartedUtc = starting.StartedUtc!.Value.AddSeconds(1) };
        var inventory = new MutableProcessInventory([]);
        var controller = new RecordingProcessController(inventory);
        var launcher = new RecordingCodexAppLauncher(() => inventory.Add(starting));
        inventory.OnCapture = count =>
        {
            // The first post-activation capture identifies the generation without a window.
            if (count != 4) return;
            inventory.Remove(starting.ProcessId);
            inventory.Add(replacement);
            controller.Windows[starting.ProcessId] = 123;
        };
        var service = new WindowsCodexProcessService(inventory, controller, launcher,
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), attemptTimeout: TimeSpan.FromSeconds(2),
            windowStableFor: TimeSpan.Zero);

        await Assert.ThrowsAsync<CodexUnverifiedWindowException>(() => service.LaunchFreshCodexAsync(default));

        Assert.Equal(1, launcher.Activations);
        Assert.Equal(replacement, Assert.Single(inventory.Capture()));
        Assert.Empty(controller.Operations);
    }

    [Fact]
    public async Task FreshLaunchRejectsExistingWindowBeforeCallingWindows()
    {
        var inventory = new MutableProcessInventory(CurrentTopology());
        var controller = new RecordingProcessController(inventory);
        controller.Windows[100] = 5555;
        var launcher = new RecordingCodexAppLauncher();
        var service = new WindowsCodexProcessService(inventory, controller, launcher,
            TimeSpan.Zero, TimeSpan.Zero);
        await Assert.ThrowsAsync<CodexUnverifiedWindowException>(() => service.LaunchFreshCodexAsync(default));
        Assert.Equal(0, launcher.Activations);
        Assert.Empty(controller.Operations);
    }

    [Fact]
    public async Task ManuallyLaunchedDesktopIsOpenForMonitoringButCannotConfirmAStoreLaunch()
    {
        var desktop = Process(110, 1, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var inventory = new MutableProcessInventory([desktop]);
        var controller = new RecordingProcessController(inventory);
        controller.Windows[110] = 1234;
        controller.WrongTaskbarIdentity.Add(110);
        var service = new WindowsCodexProcessService(inventory, controller, new RecordingCodexAppLauncher(),
            TimeSpan.Zero, TimeSpan.FromMilliseconds(1), windowStableFor: TimeSpan.Zero);

        Assert.True(Assert.Single(service.FindRunningCodexProcesses()).HasOpenWindow);
        await Assert.ThrowsAsync<CodexUnverifiedWindowException>(() => service.LaunchCodexAsync(default));
        Assert.Empty(controller.Operations);
    }

    [Fact]
    public async Task AlreadyOpenDesktopThatHidesDuringActivationCannotBeReclaimed()
    {
        var desktop = Process(110, 1, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var inventory = new MutableProcessInventory([desktop]);
        var controller = new RecordingProcessController(inventory);
        controller.Windows[110] = 99;
        var launcher = new RecordingCodexAppLauncher(() => controller.Windows.Clear(), pid: 110);
        var service = new WindowsCodexProcessService(inventory, controller, launcher,
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), attemptTimeout: TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAsync<TimeoutException>(() => service.LaunchCodexAsync(default));
        Assert.Empty(controller.Operations);
        Assert.Equal(desktop, Assert.Single(inventory.Capture()));
    }

    [Fact]
    public async Task SuspendedOrphanThatWakesBeforeTerminationIsPreserved()
    {
        var desktop = Process(100, 1, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var inventory = new MutableProcessInventory([desktop]);
        var controller = new RecordingProcessController(inventory);
        controller.Suspended.Add(100);
        controller.BeforeReclaim = () => controller.Suspended.Clear();
        var rejected = new RecordingCodexAppLauncher(() => throw new InvalidOperationException());
        var service = new WindowsCodexProcessService(inventory, controller, rejected,
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), suspendedFor: TimeSpan.FromMilliseconds(3));
        await Assert.ThrowsAsync<TimeoutException>(() => service.LaunchCodexAsync(default));
        Assert.Empty(controller.Operations);
        Assert.Equal(desktop, Assert.Single(inventory.Capture()));
    }

    [Fact]
    public async Task HeadlessAttemptReclaimedWithAnIndependentHealthyChatServerPresent()
    {
        var server = Process(120, 1, "codex", Path.Combine(StoreRoot, "resources", "codex.exe"));
        var inventory = new MutableProcessInventory([server]);
        var controller = new RecordingProcessController(inventory);
        var primary = new RecordingCodexAppLauncher(() =>
        {
            inventory.Add(Process(100, 1, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe")));
            inventory.Add(Process(135, 100, "editor", @"C:\Tools\editor.exe"));
        }, pid: 100);
        var next = new RecordingCodexAppLauncher(() =>
        {
            inventory.Add(Process(110, 1, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe")));
            controller.Windows[110] = 42;
        });
        var service = new WindowsCodexProcessService(inventory, controller, primary, TimeSpan.Zero,
            TimeSpan.FromMilliseconds(1), shellLauncher: next, attemptTimeout: TimeSpan.FromMilliseconds(30),
            windowStableFor: TimeSpan.Zero);
        await service.LaunchFreshCodexAsync(default);
        Assert.Equal(["reclaim:100"], controller.Operations);
        Assert.Contains(inventory.Capture(), p => p == server);
        Assert.Contains(inventory.Capture(), p => p.ProcessId == 135);
    }

    [Fact]
    public async Task LaunchTriesRegisteredAliasBeforeStoreActivation()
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
    public async Task MissingRegisteredAliasFallsThroughToStoreActivationImmediately()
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

        Assert.Equal(2, launcher.Activations);
        Assert.Empty(controller.Operations);
        Assert.False(Assert.Single(service.FindRunningCodexProcesses()).HasOpenWindow);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopPreservesNewDesktopDuringExitQuietPeriod(bool hasWindow)
    {
        var original = Process(100, 1, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var newer = Process(110, 1, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var inventory = new MutableProcessInventory([original]);
        var controller = new RecordingProcessController(inventory);
        inventory.OnCapture = count =>
        {
            if (count != 4) return;
            inventory.Add(newer);
            if (hasWindow) controller.Windows[110] = 5432;
        };
        var service = new WindowsCodexProcessService(inventory, controller, new RecordingCodexAppLauncher(),
            TimeSpan.Zero, TimeSpan.FromMilliseconds(1), exitQuietPeriod: TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAsync<CodexUnverifiedWindowException>(() => service.StopCodexAsync(TimeSpan.FromSeconds(3), default));

        Assert.Equal(["close:100", "kill:100"], controller.Operations);
        Assert.Equal(newer, Assert.Single(inventory.Capture()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopOnlyReapsLateDesktopChildrenWithVerifiedElectronRole(bool helper)
    {
        var desktop = Process(100, 10, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var child = Process(103, 100, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var inventory = new MutableProcessInventory([desktop]);
        inventory.OnCapture = count => { if (count == 2) inventory.Add(child); };
        var controller = new RecordingProcessController(inventory);
        if (helper) controller.ElectronHelpers.Add(child.ProcessId);
        var launcher = new RecordingCodexAppLauncher();
        var service = new WindowsCodexProcessService(inventory, controller, launcher,
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), exitQuietPeriod: TimeSpan.FromMilliseconds(20));

        if (!helper)
        {
            await Assert.ThrowsAsync<CodexUnverifiedWindowException>(() => service.StopCodexAsync(TimeSpan.FromSeconds(2), default));
            Assert.Equal(["close:100"], controller.Operations);
            Assert.Contains(child, inventory.Capture());
            return;
        }
        await service.StopCodexAsync(TimeSpan.FromSeconds(2), default);

        Assert.Contains("reclaim:103", controller.Operations);
        Assert.Empty(inventory.Capture());
    }

    [Fact]
    public async Task StopIgnoresALateElectronChildThatExitsWhileItsRoleIsChecked()
    {
        var path = Path.Combine(StoreRoot, "ChatGPT.exe");
        var desktop = Process(100, 10, "ChatGPT", path);
        var child = Process(103, 100, "ChatGPT", path);
        var inventory = new MutableProcessInventory([desktop]);
        inventory.OnCapture = count => { if (count == 2) inventory.Add(child); };
        var controller = new RecordingProcessController(inventory) { OnCheckElectronRole = inventory.Remove };
        var service = new WindowsCodexProcessService(inventory, controller, new RecordingCodexAppLauncher(),
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), exitQuietPeriod: TimeSpan.FromMilliseconds(20));

        await service.StopCodexAsync(TimeSpan.FromSeconds(2), default);

        Assert.Equal(["close:100", "kill:100"], controller.Operations);
        Assert.Empty(inventory.Capture());
    }

    [Fact]
    public async Task StopLeavesAReportedElectronHelperWhenItAcquiresAWindowBeforeReclaim()
    {
        var path = Path.Combine(StoreRoot, "ChatGPT.exe");
        var desktop = Process(100, 10, "ChatGPT", path);
        var child = Process(103, 100, "ChatGPT", path);
        var inventory = new MutableProcessInventory([desktop]);
        inventory.OnCapture = count => { if (count == 2) inventory.Add(child); };
        var controller = new RecordingProcessController(inventory);
        controller.ElectronHelpers.Add(child.ProcessId);
        controller.BeforeReclaim = () => controller.Windows[child.ProcessId] = 123;
        var service = new WindowsCodexProcessService(inventory, controller, new RecordingCodexAppLauncher(),
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2));

        await Assert.ThrowsAsync<CodexUnverifiedWindowException>(() => service.StopCodexAsync(TimeSpan.FromSeconds(2), default));

        Assert.Equal(["close:100", "kill:100"], controller.Operations);
        Assert.Equal(child, Assert.Single(inventory.Capture()));
    }

    [Fact]
    public async Task FailedLaunchConfirmationWaitsThroughAnEmptySnapshotAndPreservesTheNewProcess()
    {
        var desktop = Process(101, 1, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var inventory = new MutableProcessInventory([]);
        inventory.OnCapture = count => { if (count == 2) inventory.Add(desktop); };
        var controller = new RecordingProcessController(inventory);
        var service = new WindowsCodexProcessService(inventory, controller, new RecordingCodexAppLauncher(),
            TimeSpan.Zero, TimeSpan.FromMilliseconds(1), exitQuietPeriod: TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConfirmFailedLaunchStoppedAsync(TimeSpan.FromMilliseconds(200), default));

        Assert.Equal(desktop, Assert.Single(inventory.Capture()));
        Assert.Empty(controller.Operations);
    }

    [Fact]
    public async Task ReopenAcceptsTheExistingDesktopWhenActivationRestoresItsWindow()
    {
        var desktop = Process(110, 1, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var inventory = new MutableProcessInventory([desktop]);
        var controller = new RecordingProcessController(inventory);
        var launcher = new RecordingCodexAppLauncher(() => controller.Windows[110] = 123);
        var alias = new RecordingCodexAppLauncher(() => controller.Windows[110] = 123, pid: 120);
        var service = new WindowsCodexProcessService(inventory, controller, launcher,
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), attemptTimeout: TimeSpan.FromMilliseconds(250),
            windowStableFor: TimeSpan.Zero, directLauncher: alias);

        await service.ReopenCodexAsync(default);

        Assert.Single(inventory.Capture());
        Assert.Equal(1, launcher.Activations);
        Assert.Equal(0, alias.Activations);
        Assert.Empty(controller.Operations);
    }

    [Fact]
    public async Task ReopenDoesNotReclaimExistingSuspendedDesktopWithoutAWindow()
    {
        var desktop = Process(110, 1, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var inventory = new MutableProcessInventory([desktop]);
        var controller = new RecordingProcessController(inventory);
        controller.Suspended.Add(110);
        var service = new WindowsCodexProcessService(inventory, controller, new RecordingCodexAppLauncher(),
            TimeSpan.Zero, TimeSpan.FromMilliseconds(2), attemptTimeout: TimeSpan.FromMilliseconds(120),
            suspendedFor: TimeSpan.Zero);

        await Assert.ThrowsAsync<TimeoutException>(() => service.ReopenCodexAsync(default));

        Assert.Single(inventory.Capture());
        Assert.Empty(controller.Operations);
    }

    [Fact]
    public async Task StopRetriesWhenAnOwnedProcessRemainsAfterTheFirstTerminationRequest()
    {
        var desktop = Process(100, 10, "ChatGPT", Path.Combine(StoreRoot, "ChatGPT.exe"));
        var inventory = new MutableProcessInventory([desktop]);
        var controller = new RecordingProcessController(inventory) { KeepAfterFirstKill = [100] };
        var service = new WindowsCodexProcessService(inventory, controller, new RecordingCodexAppLauncher(),
            TimeSpan.Zero, TimeSpan.FromMilliseconds(5), exitQuietPeriod: TimeSpan.FromMilliseconds(20));

        await service.StopCodexAsync(TimeSpan.FromSeconds(2), default);

        Assert.Equal(["close:100", "kill:100", "kill:100"], controller.Operations);
        Assert.Empty(inventory.Capture());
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
            TimeSpan.Zero, TimeSpan.Zero, exitQuietPeriod: TimeSpan.Zero);
        await service.StopCodexAsync(TimeSpan.FromSeconds(10), default);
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
        public void Remove(int pid) => _processes.RemoveAll(p => p.ProcessId == pid);
        public void Add(ProcessInventoryEntry process) => _processes.Add(process);

        public IReadOnlyList<ProcessInventoryEntry> Capture()
        {
            OnCapture?.Invoke(++_captures);
            return _processes.OrderBy(process => process.ProcessId).ToArray();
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
        public Action? BeforeReclaim { get; set; }
        public HashSet<int> KeepAfterFirstKill { get; set; } = [];
        public HashSet<int> ElectronHelpers { get; } = [];
        public Action<int>? OnCheckElectronRole { get; init; }
        public bool IsElectronHelper(ProcessInventoryEntry process)
        {
            OnCheckElectronRole?.Invoke(process.ProcessId);
            return ElectronHelpers.Contains(process.ProcessId);
        }
        public IDisposable HoldProcessIdentity(ProcessInventoryEntry process) => new MemoryStream();
        public HashSet<int> WrongTaskbarIdentity { get; } = [];
        public bool HasStoreTaskbarIdentity(ProcessInventoryEntry process, nint window) =>
            !WrongTaskbarIdentity.Contains(process.ProcessId);

        public nint FindDesktopWindow(ProcessInventoryEntry process, bool requireResponsive, bool restoreMinimized) =>
            requireResponsive && IsSuspended(process) ? 0 : Windows.GetValueOrDefault(process.ProcessId);
        public bool IsSuspended(ProcessInventoryEntry process) => Suspended.Contains(process.ProcessId);

        public bool TryCloseMainWindow(ProcessInventoryEntry process)
        {
            Operations.Add($"close:{process.ProcessId}");
            return true;
        }

        public void KillHeadlessProcess(ProcessInventoryEntry process, bool requireSuspended)
        {
            BeforeReclaim?.Invoke();
            if (FindDesktopWindow(process, false, false) != 0 || requireSuspended && !IsSuspended(process)) return;
            Operations.Add($"reclaim:{process.ProcessId}");
            _inventory.Remove(process.ProcessId);
        }

        public void KillProcess(ProcessInventoryEntry process)
        {
            Operations.Add($"kill:{process.ProcessId}");
            if (KeepAfterFirstKill.Remove(process.ProcessId)) return;
            _inventory.Remove(process.ProcessId);
        }
    }

    private sealed class RecordingAppActivator : IAppActivator
    {
        public List<string> ActivatedAumids { get; } = [];

        public int Activate(string aumid)
        {
            ActivatedAumids.Add(aumid);
            return 110;
        }
    }

    private sealed class RecordingCodexAppLauncher(Action? onLaunch = null, int pid = 110) : ICodexAppLauncher
    {
        public int Activations { get; private set; }

        public Task<int> LaunchAsync(CancellationToken cancellationToken)
        {
            Activations++;
            onLaunch?.Invoke();
            return Task.FromResult(pid);
        }
    }
}
