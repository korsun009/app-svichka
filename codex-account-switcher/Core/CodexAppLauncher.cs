using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodexAccountSwitcher.Core;

public interface IAppActivator
{
    int Activate(string aumid);
}

public interface ICodexAppLauncher
{
    Task<int> LaunchAsync(CancellationToken cancellationToken);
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

    public Task<int> LaunchAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_appActivator.Activate(CodexAppIdentity.StoreAumid));
    }
}

internal sealed class RegisteredCodexAliasLauncher : ICodexAppLauncher
{
    public Task<int> LaunchAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var alias = WindowsCodexPackageProbe.GetDesktopAlias()
            ?? throw new FileNotFoundException("Codex has no registered desktop execution alias.");
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = alias,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("Windows did not start the registered Codex alias.");
        return Task.FromResult(process.Id);
    }

    internal static bool IsAppExecutionAlias(string path)
    {
        // AppExecLink is a Windows-managed reparse point. Never execute a plain file,
        // a symbolic link, or the ambiguous global alias from PATH.
        using var file = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, 0,
            FileMode.Open, 0x00200000 /* FILE_FLAG_OPEN_REPARSE_POINT */, 0);
        return !file.IsInvalid && GetFileInformationByHandleEx(file, 9 /* FileAttributeTagInfo */,
            out var info, 8) && info.ReparseTag == 0x8000001B /* IO_REPARSE_TAG_APPEXECLINK */;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo { public uint Attributes; public uint ReparseTag; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind,
        out FileAttributeTagInfo result, uint size);
}

internal sealed class WindowsStoreAppActivator : IAppActivator
{
    public int Activate(string aumid)
    {
        // Activate the registered package directly. Start menu inventory can
        // be stale or unavailable in 32-bit Windows PowerShell.
        var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), throwOnError: true)!;
        var manager = (IApplicationActivationManager)Activator.CreateInstance(type)!;
        try
        {
            const uint noErrorUi = 2;
            var result = manager.ActivateApplication(aumid, null, noErrorUi, out var processId);
            if (result < 0)
                throw new InvalidOperationException($"Windows could not activate Codex ({aumid}, HRESULT 0x{result:X8}).");
            return checked((int)processId);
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
