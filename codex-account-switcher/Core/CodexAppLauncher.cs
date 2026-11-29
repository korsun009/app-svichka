using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodexAccountSwitcher.Core;

public interface IAppActivator
{
    void Activate(string aumid);
}

public interface ICodexAppLauncher
{
    Task LaunchAsync(CancellationToken cancellationToken);
}

public static class CodexAppIdentity
{
    public const string StorePackageFamilyName = "OpenAI.Codex_2p2nqsd0c76g0";
    internal const string DesktopApplicationId = "App";
    public const string StoreAumid = StorePackageFamilyName + "!" + DesktopApplicationId;
}

public sealed class WindowsCodexAppLauncher : ICodexAppLauncher
{
    private readonly IAppActivator _appActivator;

    public WindowsCodexAppLauncher(IAppActivator? appActivator = null)
    {
        _appActivator = appActivator ?? new WindowsStoreAppActivator();
    }

    public Task LaunchAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _appActivator.Activate(CodexAppIdentity.StoreAumid);
        return Task.CompletedTask;
    }
}

internal sealed class RegisteredCodexExecutableLauncher : ICodexAppLauncher
{
    public Task LaunchAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executable = WindowsCodexPackageProbe.GetDesktopExecutable()
            ?? throw new FileNotFoundException("The registered Codex desktop executable is unavailable.");
        cancellationToken.ThrowIfCancellationRequested();

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = true
        });
        return Task.CompletedTask;
    }
}

internal sealed class WindowsStoreAppActivator : IAppActivator
{
    public void Activate(string aumid)
    {
        // Activate the registered package directly. Start menu inventory can
        // be stale or unavailable in 32-bit Windows PowerShell.
        var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), throwOnError: true)!;
        var manager = (IApplicationActivationManager)Activator.CreateInstance(type)!;
        try
        {
            const uint noErrorUi = 2;
            var result = manager.ActivateApplication(aumid, null, noErrorUi, out _);
            if (result < 0)
                throw new InvalidOperationException($"Windows could not activate Codex ({aumid}, HRESULT 0x{result:X8}).");
        }
        finally
        {
            Marshal.ReleaseComObject(manager);
        }
    }

    [ComImport]
    [Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options, out uint processId);
    }
}

internal sealed class ExplorerStoreAppActivator : IAppActivator
{
    public void Activate(string aumid)
    {
        if (aumid != CodexAppIdentity.StoreAumid) throw new ArgumentException("Unexpected Codex package.", nameof(aumid));
        using var shell = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
            Arguments = $@"shell:AppsFolder\{aumid}",
            UseShellExecute = true
        });
    }
}
