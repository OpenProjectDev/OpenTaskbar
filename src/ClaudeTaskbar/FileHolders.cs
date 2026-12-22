using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ClaudeTaskbar;

/// <summary>
/// Which processes have a file open, asked of the file system itself: NtQueryInformationFile
/// with FileProcessIdsUsingFileInformation (listed in Microsoft's FILE_INFORMATION_CLASS
/// reference). The handle asks for FILE_READ_ATTRIBUTES only, which takes no part in sharing
/// checks, so unlike probing the file with a restrictive share mode it can't make the real
/// holder's own open fail in the instant it runs. Used for Codex's thread-writer locks, which
/// belong to Codex, and for background commands' output files.
///
/// It replaced the Restart Manager (rstrtmgr.dll) on 2026-12-22: that answered the same
/// question at about 188 ms of CPU per held file, every couple of seconds.
/// </summary>
public static class FileHolders
{
    private const uint FileReadAttributes = 0x80;
    private const uint ShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const int FileProcessIdsUsingFileInformation = 47;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(SafeFileHandle file, out IoStatusBlock status,
        IntPtr buffer, uint length, int informationClass);

    /// <summary>The ids of the processes that have <paramref name="path"/> open, empty when
    /// none, or null when the question couldn't be answered (never taken for "free"). This
    /// process is left out: the handle that asks is its own.</summary>
    public static IReadOnlyList<uint>? Of(string path)
    {
        using var file = CreateFileW(path, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (file.IsInvalid)
        {
            DiagLog.Write($"holders: can't open {path}: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return null;
        }
        for (var size = 1024; size <= 1 << 20; size *= 4)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                // FILE_PROCESS_IDS_USING_FILE_INFORMATION: a ULONG count, then that many
                // ULONG_PTR process ids, aligned to their own size.
                var rc = NtQueryInformationFile(file, out _, buffer, (uint)size, FileProcessIdsUsingFileInformation);
                if (rc == StatusInfoLengthMismatch) continue;
                if (rc != 0)
                {
                    DiagLog.Write($"holders: query failed for {path}: 0x{rc:X8}");
                    return null;
                }
                var count = Marshal.ReadInt32(buffer);
                var ids = new List<uint>(count);
                for (var i = 0; i < count; i++)
                {
                    var pid = (uint)Marshal.ReadIntPtr(buffer, IntPtr.Size * (i + 1)).ToInt64();
                    if (pid != Environment.ProcessId) ids.Add(pid);
                }
                return ids;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return null;
    }
}
