using System.Runtime.InteropServices;

namespace ClaudeTaskbar;

/// <summary>
/// Which processes have a file open, by the Windows Restart Manager (documented:
/// RmStartSession, RmRegisterResources, RmGetList in rstrtmgr.dll). Unlike probing the file
/// by opening it with a restrictive share mode, this opens nothing on the file, so it can't
/// make the real holder's own open fail in the instant the probe runs. Used for Codex's
/// thread-writer locks, which belong to Codex.
/// </summary>
public static class FileHolders
{
    private const int ErrorMoreData = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public uint ProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TsSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, System.Text.StringBuilder sessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[] fileNames,
        uint apps, IntPtr applications, uint services, string[]? serviceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count,
        [In, Out] RmProcessInfo[]? info, out uint rebootReasons);

    /// <summary>The ids of the processes that have <paramref name="path"/> open, empty when
    /// none, or null when the question couldn't be answered (never taken for "free").</summary>
    public static IReadOnlyList<uint>? Of(string path)
    {
        var key = new System.Text.StringBuilder(33);
        if (RmStartSession(out var session, 0, key) != 0) return null;
        try
        {
            if (RmRegisterResources(session, 1, new[] { path }, 0, IntPtr.Zero, 0, null) != 0) return null;
            uint count = 0;
            var rc = RmGetList(session, out var needed, ref count, null, out _);
            if (rc == 0) return Array.Empty<uint>();
            if (rc != ErrorMoreData) return null;
            var info = new RmProcessInfo[needed];
            count = needed;
            if (RmGetList(session, out _, ref count, info, out _) != 0) return null;
            return info.Take((int)count).Select(i => i.Process.ProcessId).ToList();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            return null;
        }
        finally
        {
            RmEndSession(session);
        }
    }
}
