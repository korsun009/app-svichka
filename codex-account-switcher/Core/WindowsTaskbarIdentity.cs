using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodexAccountSwitcher.Core;

internal static class WindowsTaskbarIdentity
{
    internal static bool MatchesDesktop(int processId, nint window)
    {
        // A manually started EXE can have the same package install path. Check the
        // process token and the optional per-window override used by the taskbar.
        using var process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, processId);
        if (process.IsInvalid) return false;
        var id = new StringBuilder(256);
        uint size = (uint)id.Capacity;
        if (GetApplicationUserModelId(process, ref size, id) != 0 ||
            !string.Equals(id.ToString(), CodexAppIdentity.StoreAumid, StringComparison.OrdinalIgnoreCase))
            return false;

        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(window, ref iid, out var store) < 0 || store is null) return false;
        try
        {
            var key = new PropertyKey { Format = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
            if (store.GetValue(ref key, out var value) < 0) return false;
            try
            {
                return value.Type == 0 || value.Type == 31 &&
                    string.Equals(Marshal.PtrToStringUni(value.Pointer), CodexAppIdentity.StoreAumid,
                        StringComparison.OrdinalIgnoreCase);
            }
            finally { PropVariantClear(ref value); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Id; }

    // PROPVARIANT is 16 bytes on x86 and 24 on x64; the extra caller-owned
    // storage is harmless on x86. The value union starts at offset 8 on both.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Pointer;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint size, StringBuilder id);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(nint window, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
