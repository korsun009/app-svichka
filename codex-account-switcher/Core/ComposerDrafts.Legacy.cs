using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodexAccountSwitcher.Core;

internal sealed partial class ComposerDrafts
{
    // Older Codex versions persist many unrelated settings in one JSON file. When the renderer
    // is already running, a read followed by a normal replace could undo its concurrent save.
    // Use an atomic NTFS transaction only for this legacy repair, and leave the file alone if
    // the filesystem cannot provide the guarantee. The current SQLite format uses its own transaction.
    private static bool TryReplaceLiveJson(string path, byte[] expected, byte[] updated)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var tx = CreateTransaction(0, 0, 0, 0, 0, 3000, null);
        if (tx.IsInvalid) return false;
        using (var handle = CreateFileTransactedW(path, 0xC0000000, FileShare.Read, 0,
            FileMode.Open, 0x80, 0, tx, 0, 0))
        {
            if (handle.IsInvalid) return false;
            using var file = new FileStream(handle, FileAccess.ReadWrite);
            if (file.Length != expected.Length) return false;
            var latest = new byte[expected.Length];
            file.ReadExactly(latest);
            if (!latest.AsSpan().SequenceEqual(expected)) return false;
            file.Position = 0;
            file.Write(updated);
            file.SetLength(updated.Length);
            file.Flush(flushToDisk: true);
        }
        return CommitTransaction(tx);
    }

    [DllImport("KtmW32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateTransaction(nint attributes, nint unitOfWork, uint options,
        uint isolationLevel, uint isolationFlags, uint timeout, string? description);

    [DllImport("Kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileTransactedW(string fileName, uint access, FileShare share,
        nint attributes, FileMode disposition, uint flags, nint template, SafeFileHandle transaction,
        nint miniversion, nint extendedParameter);

    [DllImport("KtmW32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CommitTransaction(SafeFileHandle transaction);
}

