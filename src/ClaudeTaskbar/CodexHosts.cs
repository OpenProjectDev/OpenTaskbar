using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ClaudeTaskbar;

/// <summary>
/// Which VS Code window a Codex process belongs to, as that window's workspace storage folder
/// name (the hash VsCodeWorkspaces maps to a folder).
///
/// Verified on this machine, 2026-12-27 (VS Code's own logs, an internal format): each window
/// runs one extension host, which starts its own `codex.exe app-server`, so the codex
/// process's parent is the extension host. The host's log,
/// `%APPDATA%\Code\logs\&lt;session&gt;\window&lt;N&gt;\exthost\exthost.log`, says "Extension host
/// with pid &lt;pid&gt; started" and right after names its `workspaceStorage\&lt;hash&gt;` folder. A
/// window that changes folder starts a new host, logged further down the same file.
/// </summary>
public static class CodexHosts
{
    private static readonly string LogsRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Code", "logs");

    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    // Keyed with the start time, so a reused process id is not taken for the old process.
    private static readonly Dictionary<(uint Pid, DateTime Started), (string? Hash, DateTime At)> Cache = new();

    /// <summary>The workspace storage folder name of the window running this codex process,
    /// or null when it can't be told.</summary>
    public static string? WorkspaceHashOf(uint codexPid)
    {
        try
        {
            DateTime started;
            using (var p = Process.GetProcessById((int)codexPid)) started = p.StartTime;
            var key = (codexPid, started);
            if (Cache.TryGetValue(key, out var c) && (c.Hash != null || DateTime.UtcNow - c.At < RetryAfter)) return c.Hash;
            var host = ParentOf(codexPid);
            var hash = host == null ? null : FindInLogs(host.Value);
            if (hash == null) DiagLog.Write($"codex: no VS Code window found for process {codexPid} (extension host {host})");
            Cache[key] = (hash, DateTime.UtcNow);
            return hash;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception
                                       or IOException or UnauthorizedAccessException)
        {
            return null; // gone since, or not readable
        }
    }

    private static string? FindInLogs(uint hostPid)
    {
        if (!Directory.Exists(LogsRoot)) return null;
        // Newest VS Code run first: process ids repeat over time. A few are enough, since each
        // run of Code.exe that only passes a link on makes a folder too, without windows.
        foreach (var session in Directory.EnumerateDirectories(LogsRoot).OrderByDescending(Directory.GetCreationTimeUtc)
                     .Where(d => Directory.EnumerateDirectories(d, "window*").Any()).Take(3))
        {
            foreach (var window in Directory.EnumerateDirectories(session, "window*"))
            {
                var log = Path.Combine(window, "exthost", "exthost.log");
                if (!File.Exists(log)) continue;
                using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                if (HashIn(reader, hostPid) is { } hash) return hash;
            }
        }
        return null;
    }

    private static readonly Regex Started = new(@"Extension host with pid (\d+) started", RegexOptions.Compiled);
    private static readonly Regex Storage = new(@"workspaceStorage[\\/]+([0-9a-f]{32})", RegexOptions.Compiled);

    /// <summary>The first storage folder named after the last "started" line of this host and
    /// before another host's.</summary>
    public static string? HashIn(TextReader log, uint hostPid)
    {
        string? found = null;
        var ours = false;
        while (log.ReadLine() is { } line)
        {
            var s = Started.Match(line);
            if (s.Success)
            {
                ours = s.Groups[1].Value == hostPid.ToString();
                if (ours) found = null;
                continue;
            }
            if (!ours || found != null) continue;
            var m = Storage.Match(line);
            if (m.Success) found = m.Groups[1].Value;
        }
        return found;
    }

    // ---- Parent process (documented: Tool Help, CreateToolhelp32Snapshot).

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size, Usage, ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static uint? ParentOf(uint pid)
    {
        const uint snapProcess = 2;
        var snapshot = CreateToolhelp32Snapshot(snapProcess, 0);
        if (snapshot == new IntPtr(-1)) return null;
        try
        {
            var e = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            for (var ok = Process32FirstW(snapshot, ref e); ok; ok = Process32NextW(snapshot, ref e))
                if (e.ProcessId == pid) return e.ParentProcessId;
            return null;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }
}
